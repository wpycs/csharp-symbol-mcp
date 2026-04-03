using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace CSharpMcp.Tools;

[McpServerToolType]
public static class FindReferencesTool
{
    [McpServerTool(Name = "find_references")]
    [Description("查找C#符号的所有引用位置。支持 ClassName.MethodName 格式精确匹配；强烈建议提供 caller 参数，可利用命名空间和 using（含分部类）对结果排序，大幅提高准确性。")]
    public static string FindReferences(
        [Description("符号名称，推荐带上类名前缀以提高精确度，如 OrderSaveService.LoadSkus、CurrentInventoryService.AddLoadOrderLocks、base.CheckMergeQuestionAble、_db.SaveAsync。也可只传符号名（如 Execute），但可能匹配到多个同名符号")] string symbol,
        [Description("是否模糊搜索，默认false")] bool fuzzy = false,
        [Description("最大返回引用数量，默认50")] int limit = 50,
        [Description("调用方文件的相对路径，如 S3.Order\\Save\\OrderSaveService.cs。强烈建议提供：1) 提取 namespace 和 using（含 partial class 分部文件）对符号匹配排序 2) 辅助 Roslyn 解析变量类型以精确匹配")] string? caller = null)
    {
        try
        {
            return DoFindReferences(symbol, fuzzy, limit, caller);
        }
        catch (Exception ex)
        {
            return $"查询失败: {ex.Message}";
        }
    }

    static string DoFindReferences(string symbol, bool fuzzy, int limit, string? caller)
    {
        // 解析 "." 前缀
        var dotIdx = symbol.LastIndexOf('.');
        string? prefix = null;
        string memberName = symbol;

        if (dotIdx > 0 && dotIdx < symbol.Length - 1)
        {
            prefix = symbol[..dotIdx];
            memberName = symbol[(dotIdx + 1)..];
        }

        List<Dictionary<string, JsonElement>>? resolvedSymbols = null;
        bool prefixIsNamespaceQualified = prefix != null && SymbolResolver.IsNamespaceQualified(prefix);

        // 策略 1: 有前缀，先当 ClassName.MethodName 查
        if (prefix != null)
        {
            var combined = $"{prefix}.{memberName}";
            resolvedSymbols = SymbolResolver.ResolveSymbols(combined, fuzzy, 10);

            // 前缀自带命名空间时，用命名空间路径过滤
            if (resolvedSymbols.Count > 0 && prefixIsNamespaceQualified)
                resolvedSymbols = SymbolResolver.FilterByNamespacePath(resolvedSymbols, prefix);

            // 策略 2: 前缀不是类名，用 Roslyn 解析变量类型
            if (resolvedSymbols.Count == 0 && !string.IsNullOrEmpty(caller))
            {
                var resolvedType = CallerTypeResolver.ResolveVariableType(prefix, caller);
                if (resolvedType != null)
                {
                    combined = $"{resolvedType}.{memberName}";
                    resolvedSymbols = SymbolResolver.ResolveSymbols(combined, fuzzy, 10);
                    if (resolvedSymbols.Count > 0)
                    {
                        resolvedSymbols = SortByCallerContext(resolvedSymbols, caller);
                        return $"[类型推断] {prefix} → {resolvedType}\n\n{FormatReferences(resolvedSymbols, limit)}";
                    }
                }
            }

            // 策略 3: 回退到纯方法名
            if (resolvedSymbols.Count == 0)
                resolvedSymbols = SymbolResolver.ResolveSymbols(memberName, fuzzy, 10);
        }

        // 策略 4: 无前缀，直接查
        resolvedSymbols ??= SymbolResolver.ResolveSymbols(symbol, fuzzy, 10);

        if (resolvedSymbols.Count == 0)
            return $"未找到符号: {symbol}";

        // 前缀不带命名空间时，才用 caller 的 namespace/using 排序
        if (!prefixIsNamespaceQualified && !string.IsNullOrEmpty(caller))
            resolvedSymbols = SortByCallerContext(resolvedSymbols, caller);

        return FormatReferences(resolvedSymbols, limit);
    }

    static List<Dictionary<string, JsonElement>> SortByCallerContext(
        List<Dictionary<string, JsonElement>> symbols, string callerPath)
    {
        var ctx = CallerTypeResolver.GetCallerContext(callerPath);
        if (ctx == null) return symbols;

        return symbols
            .OrderBy(s => ctx.ScoreSymbol(SymbolDbHelper.GetString(s, "symbol")))
            .ToList();
    }

    static string FormatReferences(List<Dictionary<string, JsonElement>> symbols, int limit)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < symbols.Count; i++)
        {
            if (i > 0) sb.AppendLine("\n---\n");
            var sym = symbols[i];
            sb.AppendLine(SymbolResolver.FormatSymbol(sym));

            var id = SymbolDbHelper.GetLong(sym, "id");
            var refs = SymbolDbHelper.Query(
                $@"SELECT DISTINCT d.relative_path, c.start_line, c.end_line
                   FROM mentions m JOIN chunks c ON m.chunk_id = c.id
                   JOIN documents d ON c.document_id = d.id
                   WHERE m.symbol_id = {id} AND m.role = 0
                   LIMIT {limit};");

            if (refs.Count > 0)
            {
                sb.AppendLine($"引用 ({refs.Count}处):");
                foreach (var r in refs)
                {
                    var path = SymbolDbHelper.GetString(r, "relative_path");
                    var sl = SymbolDbHelper.GetLong(r, "start_line") + 1;
                    var el = SymbolDbHelper.GetLong(r, "end_line") + 1;
                    sb.AppendLine($"  {path} [行 {sl}-{el}]");
                }
            }
            else
            {
                sb.AppendLine("无引用");
            }
        }
        return sb.ToString().TrimEnd();
    }
}
