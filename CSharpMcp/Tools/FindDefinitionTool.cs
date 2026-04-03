using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace CSharpMcp.Tools;

record TypeRef(long Id, string Name, string Symbol);

[McpServerToolType]
public static class FindDefinitionTool
{
    [McpServerTool(Name = "find_definition")]
    [Description("查找C#符号的定义位置。输入符号名称（如类名、方法名），返回定义所在的文件和行号。支持 ClassName.MethodName 格式精确匹配以减少同名干扰；强烈建议提供 caller 参数，可自动沿引用链查找父类方法，并利用 caller 的命名空间和 using（含分部类）对结果排序，大幅提高准确性。")]
    public static string FindDefinition(
        [Description("符号名称，推荐带上调用前缀以提高精确度，如 OrderSaveService.LoadSkus、CurrentInventoryService.AddLoadOrderLocks、base.CheckMergeQuestionAble、_db.SaveAsync。也可只传类名（如 OrderSaveService）或方法名（如 Execute），但可能返回多个同名结果")] string symbol,
        [Description("是否模糊搜索，默认false")] bool fuzzy = false,
        [Description("调用方文件的相对路径，如 S3.Order\\Save\\OrderSaveService.cs。强烈建议提供此参数：1) 用于沿引用链查找父类/基类方法定义 2) 提取 namespace 和 using（含 partial class 所有分部文件的 using）对结果按相关性排序 3) 辅助 Roslyn 解析变量类型以精确匹配")] string? caller = null)
    {
        try
        {
            return DoFindDefinition(symbol, fuzzy, caller);
        }
        catch (Exception ex)
        {
            return $"查询失败: {ex.Message}";
        }
    }

    static string DoFindDefinition(string symbol, bool fuzzy, string? caller)
    {
        // 去掉泛型参数：ExecuteValue<int> → ExecuteValue, Dictionary<string,int> → Dictionary
        symbol = StripGenericArgs(symbol);

        // 解析 symbol 中的 "." 前缀
        var dotIdx = symbol.LastIndexOf('.');
        string? prefix = null;
        string memberName = symbol;

        if (dotIdx > 0 && dotIdx < symbol.Length - 1)
        {
            prefix = symbol[..dotIdx];
            memberName = symbol[(dotIdx + 1)..];
        }

        // ========== 策略 1: 有前缀，先当 ClassName.MethodName 查 SCIP ==========
        if (prefix != null)
        {
            bool prefixIsNsQualified = SymbolResolver.IsNamespaceQualified(prefix);
            var result = TryClassNameQuery(prefix, memberName, fuzzy, prefixIsNsQualified ? null : caller);

            // 前缀自带命名空间时，用命名空间路径过滤而非 caller 排序
            if (result != null) return result;

            // ========== 策略 2: 前缀不是类名，结合 caller 用 Roslyn 解析变量类型 ==========
            if (!prefixIsNsQualified && !string.IsNullOrEmpty(caller))
            {
                var resolvedType = CallerTypeResolver.ResolveVariableType(prefix, caller);
                if (resolvedType != null)
                {
                    result = TryClassNameQuery(resolvedType, memberName, fuzzy, caller);
                    if (result != null)
                        return $"[类型推断] {prefix} → {resolvedType}\n\n{result}";
                }
            }

            // 策略 2b: 前缀查不到，用纯方法名 + caller 引用链查找
            if (!string.IsNullOrEmpty(caller))
            {
                var callerResult = FindDefinitionByCaller(memberName, caller);
                if (!callerResult.StartsWith("在引用链中未找到") && !callerResult.StartsWith("未找到文件") && !callerResult.StartsWith("文件中未找到"))
                    return callerResult;
            }

            // 策略 2c: 回退到纯方法名 SCIP 查询
            var fallback = SymbolResolver.ResolveSymbols(memberName, fuzzy, 20);
            if (fallback.Count > 0)
            {
                if (!string.IsNullOrEmpty(caller))
                    fallback = SortByCallerContext(fallback, caller);
                return FormatDefinitionResults(fallback);
            }
        }

        // ========== 策略 3: SCIP 直接查（有 caller 时按 namespace/using 排序）==========
        var symbols = SymbolResolver.ResolveSymbols(symbol, fuzzy, 20);
        if (symbols.Count > 0)
        {
            if (!string.IsNullOrEmpty(caller))
                symbols = SortByCallerContext(symbols, caller);
            return FormatDefinitionResults(symbols);
        }

        // ========== 策略 4: 无前缀 + 有 caller → 引用链查找（SCIP 查不到时的回退）==========
        if (prefix == null && !string.IsNullOrEmpty(caller))
        {
            var callerResult = FindDefinitionByCaller(memberName, caller);
            if (!callerResult.StartsWith("在引用链中未找到") && !callerResult.StartsWith("未找到文件") && !callerResult.StartsWith("文件中未找到"))
                return callerResult;
        }

        // ========== 策略 5: 全部没结果 + 有 caller → Roslyn 回退 ==========
        if (!string.IsNullOrEmpty(caller))
        {
            var roslynResult = TryRoslynFallback(memberName, caller);
            if (roslynResult != null) return roslynResult;
        }

        return $"未找到符号: {symbol}";
    }

    /// <summary>
    /// 尝试用 ClassName.MethodName 格式查 SCIP
    /// </summary>
    static string? TryClassNameQuery(string className, string methodName, bool fuzzy, string? caller = null)
    {
        var combined = $"{className}.{methodName}";
        var symbols = SymbolResolver.ResolveSymbols(combined, fuzzy, 20);
        if (symbols.Count > 0)
        {
            // 前缀自带命名空间时，用命名空间路径过滤
            if (SymbolResolver.IsNamespaceQualified(className))
                symbols = SymbolResolver.FilterByNamespacePath(symbols, className);
            else if (!string.IsNullOrEmpty(caller))
                symbols = SortByCallerContext(symbols, caller);
            return FormatDefinitionResults(symbols);
        }
        return null;
    }

    /// <summary>
    /// 根据 caller 文件的 namespace/using 对 SCIP 结果排序
    /// </summary>
    static List<Dictionary<string, JsonElement>> SortByCallerContext(
        List<Dictionary<string, JsonElement>> symbols, string callerPath)
    {
        var ctx = CallerTypeResolver.GetCallerContext(callerPath);
        if (ctx == null) return symbols;

        return symbols
            .OrderBy(s => ctx.ScoreSymbol(SymbolDbHelper.GetString(s, "symbol")))
            .ToList();
    }

    /// <summary>
    /// Roslyn 回退：在 caller 文件的大纲中搜索方法定义
    /// </summary>
    static string? TryRoslynFallback(string memberName, string callerPath)
    {
        var csharpRoot = Environment.GetEnvironmentVariable("CSHARP_ROOT_PATH") ?? "";
        if (string.IsNullOrEmpty(csharpRoot)) return null;

        var fullPath = ResolveFilePath(csharpRoot, callerPath);
        if (fullPath == null) return null;

        try
        {
            var outline = CSharpOutlineParser.ParseFile(fullPath);
            // 在大纲中搜索方法名
            var lines = outline.Split('\n');
            var matches = lines.Where(l =>
            {
                var trimmed = l.Trim();
                // 匹配方法名：" ReturnType MethodName(" 或 " Type PropertyName {"
                return trimmed.Contains($" {memberName}(") || trimmed.Contains($" {memberName} {{");
            }).ToList();

            if (matches.Count > 0)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"[Roslyn回退] 在 caller 文件大纲中找到:");
                foreach (var m in matches)
                    sb.AppendLine(m.Trim());
                return sb.ToString().TrimEnd();
            }
        }
        catch { }

        return null;
    }

    static string? ResolveFilePath(string root, string relativePath)
    {
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var fullPath = Path.Combine(root, normalized);
        if (File.Exists(fullPath)) return fullPath;

        var fileName = Path.GetFileName(normalized);
        return FindFileRecursive(root, fileName, normalized, 0);
    }

    static string? FindFileRecursive(string dir, string fileName, string relativeSuffix, int depth)
    {
        if (depth > 8) return null;
        try
        {
            foreach (var file in Directory.GetFiles(dir, fileName))
            {
                if (file.Replace('/', '\\').EndsWith(relativeSuffix.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))
                    return file;
            }
            foreach (var subDir in Directory.GetDirectories(dir))
            {
                var dirName = Path.GetFileName(subDir);
                if (dirName.StartsWith('.') || dirName is "node_modules" or "bin" or "obj" or "packages")
                    continue;
                var found = FindFileRecursive(subDir, fileName, relativeSuffix, depth + 1);
                if (found != null) return found;
            }
        }
        catch { }
        return null;
    }

    static string FindDefinitionByCaller(string methodName, string callerPath)
    {
        var escaped = methodName.Replace("'", "''");
        var pathNorm = callerPath.Replace("/", "\\").Replace("'", "''");

        // 1. 找到 caller 文件
        var docs = SymbolDbHelper.Query(
            $"SELECT id, relative_path FROM documents WHERE relative_path LIKE '%{pathNorm}%' LIMIT 5;");
        if (docs.Count == 0)
            return $"未找到文件: {callerPath}";

        // 2. 找到文件中的类型符号
        var docIds = string.Join(",", docs.Select(d => SymbolDbHelper.GetLong(d, "id")));
        var callerTypes = SymbolDbHelper.Query(
            $@"SELECT DISTINCT gs.id, gs.symbol
               FROM mentions m JOIN chunks c ON m.chunk_id = c.id
               JOIN global_symbols gs ON m.symbol_id = gs.id
               WHERE c.document_id IN ({docIds}) AND m.role = 1
                 AND gs.symbol LIKE '%#' AND gs.symbol NOT LIKE '%#%#'
               ORDER BY LENGTH(gs.symbol) ASC;");

        if (callerTypes.Count == 0)
            return $"文件中未找到类型定义: {callerPath}";

        var typeNames = callerTypes.Select(t =>
        {
            var sym = SymbolDbHelper.GetString(t, "symbol");
            var name = sym.TrimEnd('#').Split('/').Last();
            return new TypeRef(SymbolDbHelper.GetLong(t, "id"), name, sym);
        }).ToList();

        // 3. 在 caller 类型中搜索方法
        foreach (var t in typeNames)
        {
            var nameEsc = t.Name.Replace("'", "''");
            var symbols = SymbolDbHelper.Query(
                $@"SELECT gs.id, gs.symbol, gs.display_name, gs.documentation
                   FROM global_symbols gs
                   JOIN global_symbols_fts fts ON gs.id = fts.rowid
                   WHERE fts.symbol MATCH '""{escaped}""'
                     AND gs.symbol LIKE '%/{nameEsc}#{escaped}%'
                   ORDER BY LENGTH(gs.symbol) ASC LIMIT 5;");
            if (symbols.Count > 0)
                return $"[caller查找] 在 {t.Name} 中找到定义\n\n{FormatDefinitionResults(symbols)}";
        }

        // 4. 通过 inheritance_chains 溯源父类/接口查找方法定义
        foreach (var t in typeNames)
        {
            var bases = FindImplementationsTool.QueryInheritanceBases(t.Id);
            foreach (var b in bases)
            {
                var baseId = SymbolDbHelper.GetLong(b, "id");
                var baseSym = SymbolDbHelper.GetString(b, "symbol");
                var baseName = baseSym.TrimEnd('#').Split('/').Last();
                if (string.IsNullOrEmpty(baseName)) continue;

                var baseNameEsc = baseName.Replace("'", "''");
                var symbols = SymbolDbHelper.Query(
                    $@"SELECT gs.id, gs.symbol, gs.display_name, gs.documentation
                       FROM global_symbols gs
                       JOIN global_symbols_fts fts ON gs.id = fts.rowid
                       WHERE fts.symbol MATCH '""{escaped}""'
                         AND gs.symbol LIKE '%/{baseNameEsc}#{escaped}%'
                       ORDER BY LENGTH(gs.symbol) ASC LIMIT 5;");
                if (symbols.Count > 0)
                    return $"[继承链溯源] 在 {baseName} 中找到定义 (父类/接口 of {t.Name})\n\n{FormatDefinitionResults(symbols)}";

                // 递归向上：查父类的父类
                var grandBases = FindImplementationsTool.QueryInheritanceBases(baseId);
                foreach (var gb in grandBases)
                {
                    var gbSym = SymbolDbHelper.GetString(gb, "symbol");
                    var gbName = gbSym.TrimEnd('#').Split('/').Last();
                    if (string.IsNullOrEmpty(gbName)) continue;

                    var gbNameEsc = gbName.Replace("'", "''");
                    var gbSymbols = SymbolDbHelper.Query(
                        $@"SELECT gs.id, gs.symbol, gs.display_name, gs.documentation
                           FROM global_symbols gs
                           JOIN global_symbols_fts fts ON gs.id = fts.rowid
                           WHERE fts.symbol MATCH '""{escaped}""'
                             AND gs.symbol LIKE '%/{gbNameEsc}#{escaped}%'
                           ORDER BY LENGTH(gs.symbol) ASC LIMIT 5;");
                    if (gbSymbols.Count > 0)
                        return $"[继承链溯源] 在 {gbName} 中找到定义 ({t.Name} → {baseName} → {gbName})\n\n{FormatDefinitionResults(gbSymbols)}";
                }
            }
        }

        // 5. fallback: 沿 mentions 引用链向上查找（兼容 inheritance_chains 未覆盖的场景）
        var visited = new HashSet<long>(typeNames.Select(t => t.Id));
        var currentTypes = typeNames.ToList();

        for (int depth = 0; depth < 10; depth++)
        {
            var nextTypes = new List<TypeRef>();
            foreach (var t in currentTypes)
            {
                var refs = SymbolDbHelper.Query(
                    $@"SELECT DISTINCT gs2.id, gs2.symbol
                       FROM mentions m_def JOIN chunks c ON m_def.chunk_id = c.id
                       JOIN mentions m_ref ON m_ref.chunk_id = c.id AND m_ref.role = 0
                       JOIN global_symbols gs2 ON m_ref.symbol_id = gs2.id
                       WHERE m_def.symbol_id = {t.Id} AND m_def.role = 1
                         AND gs2.symbol LIKE '%#' AND gs2.symbol NOT LIKE '%#%#'
                         AND gs2.id != {t.Id}
                       LIMIT 20;");
                foreach (var r in refs)
                {
                    var id = SymbolDbHelper.GetLong(r, "id");
                    if (visited.Contains(id)) continue;
                    visited.Add(id);
                    var sym = SymbolDbHelper.GetString(r, "symbol");
                    var name = sym.TrimEnd('#').Split('/').Last();
                    if (string.IsNullOrEmpty(name)) continue;
                    nextTypes.Add(new TypeRef(id, name, sym));
                }
            }

            if (nextTypes.Count == 0) break;

            foreach (var t in nextTypes)
            {
                var nameEsc = t.Name.Replace("'", "''");
                var symbols = SymbolDbHelper.Query(
                    $@"SELECT gs.id, gs.symbol, gs.display_name, gs.documentation
                       FROM global_symbols gs
                       JOIN global_symbols_fts fts ON gs.id = fts.rowid
                       WHERE fts.symbol MATCH '""{escaped}""'
                         AND gs.symbol LIKE '%/{nameEsc}#{escaped}%'
                       ORDER BY LENGTH(gs.symbol) ASC LIMIT 5;");
                if (symbols.Count > 0)
                    return $"[caller查找] 在 {t.Name} 中找到定义 (引用链深度: {depth + 1})\n\n{FormatDefinitionResults(symbols)}";
            }

            currentTypes = nextTypes;
        }

        var typeNameList = string.Join(", ", typeNames.Select(t => t.Name));
        return $"在引用链中未找到方法: {methodName}\n调用方文件中的类型: {typeNameList}";
    }

    static string FormatDefinitionResults(List<Dictionary<string, JsonElement>> symbols)
    {
        var csharpRoot = Environment.GetEnvironmentVariable("CSHARP_ROOT_PATH") ?? "";

        // 收集所有方法符号的前缀，用于过滤参数（不管有没有 display_name）
        var methodPrefixes = new HashSet<string>();
        foreach (var sym in symbols)
        {
            var scipSym = SymbolDbHelper.GetString(sym, "symbol");
            // 方法符号格式: ...#MethodName(). 或 ...#MethodName(+N).
            if (System.Text.RegularExpressions.Regex.IsMatch(scipSym, @"#[^#]+\(\+?\d*\)\.$"))
                methodPrefixes.Add(scipSym.TrimEnd('.'));
        }

        var sb = new StringBuilder();
        bool first = true;
        for (int i = 0; i < symbols.Count; i++)
        {
            var sym = symbols[i];
            var scipSym = SymbolDbHelper.GetString(sym, "symbol");

            // 跳过参数符号（其所属方法已在结果中）
            var paramMatch = System.Text.RegularExpressions.Regex.Match(scipSym, @"(#[^#]+\(\+?\d*\))\.\([^)]+\)$");
            if (paramMatch.Success)
            {
                var methodPart = scipSym[..paramMatch.Groups[1].Index] + paramMatch.Groups[1].Value;
                if (methodPrefixes.Contains(methodPart))
                    continue;
            }

            if (!first) sb.AppendLine("\n---\n");
            first = false;

            var displayName = SymbolDbHelper.GetString(sym, "display_name");
            var symbol = SymbolDbHelper.GetString(sym, "symbol");
            var doc = SymbolDbHelper.GetString(sym, "documentation");

            // 从 display_name 提取代码签名
            var sigFromDisplay = ExtractCodeFromDisplayName(displayName);

            // 格式化输出：优先用签名，其次用 symbol
            if (!string.IsNullOrEmpty(sigFromDisplay))
                sb.AppendLine($"签名: {sigFromDisplay}");
            if (!string.IsNullOrEmpty(symbol))
                sb.AppendLine($"Symbol: {symbol}");
            if (!string.IsNullOrEmpty(doc))
                sb.AppendLine($"Doc: {doc}");

            var id = SymbolDbHelper.GetLong(sym, "id");
            var ranges = SymbolDbHelper.Query(
                $@"SELECT d.relative_path, der.start_line, der.start_char, der.end_line, der.end_char
                   FROM defn_enclosing_ranges der
                   JOIN documents d ON der.document_id = d.id
                   WHERE der.symbol_id = {id};");

            if (ranges.Count > 0)
            {
                foreach (var r in ranges)
                {
                    var path = SymbolDbHelper.GetString(r, "relative_path");
                    var sl = SymbolDbHelper.GetLong(r, "start_line") + 1;
                    var sc = SymbolDbHelper.GetLong(r, "start_char") + 1;
                    var el = SymbolDbHelper.GetLong(r, "end_line") + 1;
                    var ec = SymbolDbHelper.GetLong(r, "end_char") + 1;

                    // 当 display_name 为空时，从源文件提取签名
                    string extraInfo = "";
                    if (string.IsNullOrEmpty(sigFromDisplay))
                    {
                        var sig = TryExtractMethodSignature(csharpRoot, path, (int)sl);
                        if (sig != null)
                            extraInfo = $"\n签名: {sig}";
                    }

                    sb.AppendLine($"定义位置: {path} [{sl}:{sc} - {el}:{ec}]{extraInfo}");
                }
            }
            else
            {
                var defs = SymbolDbHelper.Query(
                    $@"SELECT d.relative_path, c.start_line, c.end_line
                       FROM mentions m JOIN chunks c ON m.chunk_id = c.id
                       JOIN documents d ON c.document_id = d.id
                       WHERE m.symbol_id = {id} AND m.role = 1;");
                if (defs.Count > 0)
                {
                    foreach (var d in defs)
                    {
                        var path = SymbolDbHelper.GetString(d, "relative_path");
                        var sl = SymbolDbHelper.GetLong(d, "start_line") + 1;
                        var el = SymbolDbHelper.GetLong(d, "end_line") + 1;
                        sb.AppendLine($"定义位置: {path} [行 {sl}-{el}]");
                    }
                }
                else
                {
                    sb.AppendLine($"(无定义信息)");
                }
            }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 从 display_name 中提取 ```cs ... ``` 代码块内容
    /// </summary>
    static string? ExtractCodeFromDisplayName(string? displayName)
    {
        if (string.IsNullOrEmpty(displayName)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(displayName, @"```cs\s*\n([\s\S]*?)\n```");
        if (!match.Success) return null;
        return match.Groups[1].Value.Trim();
    }

    /// <summary>
    /// 从源文件中提取方法签名（返回值类型 + 方法名 + 参数列表）
    /// </summary>
    static string? TryExtractMethodSignature(string csharpRoot, string relativePath, int startLine)
    {
        if (string.IsNullOrEmpty(csharpRoot)) return null;

        var fullPath = ResolveFilePath(csharpRoot, relativePath);
        if (fullPath == null) return null;

        try
        {
            var lines = File.ReadAllLines(fullPath, System.Text.Encoding.UTF8);
            if (startLine < 1 || startLine > lines.Length) return null;

            // 从起始行开始，拼接到找到 '{' 或 '=>' 为止（方法/属性签名可能跨多行）
            var sigBuilder = new StringBuilder();
            for (int i = startLine - 1; i < Math.Min(startLine + 9, lines.Length); i++)
            {
                var line = lines[i].Trim();
                sigBuilder.Append(line).Append(' ');
                if (line.Contains('{') || line.Contains("=>"))
                    break;
            }

            var raw = sigBuilder.ToString().Trim();
            // 去掉 { 及之后的部分
            var braceIdx = raw.IndexOf('{');
            if (braceIdx > 0) raw = raw[..braceIdx].Trim();
            var arrowIdx = raw.IndexOf("=>");
            if (arrowIdx > 0) raw = raw[..arrowIdx].Trim();

            if (raw.Length > 5)
                return raw;
        }
        catch { /* ignore */ }

        return null;
    }

    /// <summary>
    /// 去掉符号中的泛型参数：ExecuteValue&lt;int&gt; → ExecuteValue
    /// 支持嵌套泛型如 Dictionary&lt;string, List&lt;int&gt;&gt; → Dictionary
    /// </summary>
    static string StripGenericArgs(string symbol)
    {
        var idx = symbol.IndexOf('<');
        if (idx < 0) return symbol;

        // 找到匹配的 >，处理嵌套
        int depth = 0;
        int end = -1;
        for (int i = idx; i < symbol.Length; i++)
        {
            if (symbol[i] == '<') depth++;
            else if (symbol[i] == '>')
            {
                depth--;
                if (depth == 0) { end = i; break; }
            }
        }

        if (end < 0) return symbol[..idx]; // 没找到匹配的 >，直接截断
        // 去掉 <...> 部分，保留后面的内容（如果有）
        return symbol[..idx] + symbol[(end + 1)..];
    }
}
