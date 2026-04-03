using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text;

namespace CSharpMcp;

/// <summary>
/// caller 文件的上下文信息（namespace + using 列表）
/// </summary>
public record CallerContext(string? Namespace, HashSet<string> Usings)
{
    /// <summary>
    /// 计算 SCIP symbol 路径的优先级分数（越小越优先）
    /// </summary>
    public int ScoreSymbol(string scipSymbol)
    {
        // SCIP symbol 格式: scip-dotnet nuget S3.Order 1.0.0.0 ``/S3/Order/ClassName#Method
        // 提取命名空间部分：``/ 后面到最后一个 / 之前
        var nsFromSymbol = ExtractNamespaceFromScip(scipSymbol);
        if (nsFromSymbol == null) return 100;

        // 同 namespace → 最高优先
        if (Namespace != null && nsFromSymbol.Equals(Namespace, StringComparison.OrdinalIgnoreCase))
            return 0;

        // 在 using 列表中 → 次优先
        if (Usings.Contains(nsFromSymbol))
            return 1;

        // 检查 using 的前缀匹配（如 using S3.CRM 能匹配 S3.CRM.Sub）
        foreach (var u in Usings)
        {
            if (nsFromSymbol.StartsWith(u + ".", StringComparison.OrdinalIgnoreCase))
                return 2;
        }

        return 100;
    }

    static string? ExtractNamespaceFromScip(string scipSymbol)
    {
        // 格式: "scip-dotnet nuget AssemblyName Version ``/Ns1/Ns2/ClassName#..."
        // 或 symbol 字段直接是 ``/Ns1/Ns2/ClassName#Method
        var tickIdx = scipSymbol.IndexOf("``/");
        if (tickIdx < 0) return null;

        var path = scipSymbol[(tickIdx + 3)..]; // "Ns1/Ns2/ClassName#Method"
        // 去掉 # 及之后的部分
        var hashIdx = path.IndexOf('#');
        if (hashIdx > 0) path = path[..hashIdx]; // "Ns1/Ns2/ClassName"

        // 去掉最后一段（类名），剩下的是命名空间
        var lastSlash = path.LastIndexOf('/');
        if (lastSlash <= 0) return null;

        return path[..lastSlash].Replace('/', '.'); // "Ns1.Ns2"
    }
}

/// <summary>
/// 从 caller 文件中解析变量/字段/属性的类型名称，用于辅助 find_definition 精确查找
/// </summary>
public static class CallerTypeResolver
{
    static readonly string CSharpRoot = Environment.GetEnvironmentVariable("CSHARP_ROOT_PATH") ?? "";

    /// <summary>
    /// 从 caller 文件中解析变量名对应的类型名
    /// </summary>
    /// <param name="variableName">变量/字段/属性名，如 CurrentInventoryService, _db, base</param>
    /// <param name="callerPath">caller 文件相对路径</param>
    /// <returns>类型名（如 InventoryService），null 表示未找到</returns>
    public static string? ResolveVariableType(string variableName, string callerPath)
    {
        if (string.IsNullOrEmpty(CSharpRoot)) return null;

        // 处理 base 关键字 → 返回基类名
        if (variableName == "base")
            return ResolveBaseClassName(callerPath);

        // 处理 this 关键字 → 返回当前类名
        if (variableName == "this")
            return ResolveCurrentClassName(callerPath);

        var fullPath = ResolveFilePath(callerPath);
        if (fullPath == null) return null;

        try
        {
            var code = File.ReadAllText(fullPath, Encoding.UTF8);
            var tree = CSharpSyntaxTree.ParseText(code);
            var root = tree.GetCompilationUnitRoot();

            // 在所有类型声明中查找匹配的字段/属性
            foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                var result = FindMemberType(typeDecl, variableName);
                if (result != null) return NormalizeTypeName(result);
            }
        }
        catch { /* ignore parse errors */ }

        // 当前文件找不到，沿基类链通过 SCIP 查找继承的属性/字段
        var baseType = ResolveVariableTypeViaBaseChain(variableName, callerPath);
        if (baseType != null) return baseType;

        return null;
    }

    /// <summary>
    /// 通过 SCIP 直接查找变量名的所有定义，用 caller context 排序取最相关的类型。
    /// 适用于继承链很深的场景，避免逐层遍历基类。
    /// </summary>
    static string? ResolveVariableTypeViaBaseChain(string variableName, string callerPath)
    {
        // 直接用 SCIP 查 variableName 的所有定义
        var symbols = SymbolResolver.ResolveSymbols(variableName, fuzzy: true, limit: 10);
        if (symbols.Count == 0) return null;

        // 用 caller context 排序
        var ctx = GetCallerContext(callerPath);
        if (ctx != null)
            symbols = symbols
                .OrderBy(s => ctx.ScoreSymbol(SymbolDbHelper.GetString(s, "symbol")))
                .ToList();

        // 从排序后的结果中提取类型信息
        foreach (var sym in symbols)
        {
            var typeInfo = SymbolResolver.ExtractTypeInfo(sym);
            if (!string.IsNullOrEmpty(typeInfo))
                return NormalizeTypeName(typeInfo);
        }

        return null;
    }

    /// <summary>
    /// 在类型声明中查找字段/属性/局部变量的类型
    /// </summary>
    static string? FindMemberType(TypeDeclarationSyntax typeDecl, string name)
    {
        foreach (var member in typeDecl.Members)
        {
            // 字段
            if (member is FieldDeclarationSyntax field)
            {
                foreach (var v in field.Declaration.Variables)
                {
                    if (v.Identifier.Text == name)
                        return field.Declaration.Type.ToString();
                }
            }

            // 属性
            if (member is PropertyDeclarationSyntax prop)
            {
                if (prop.Identifier.Text == name)
                    return prop.Type.ToString();
            }
        }
        return null;
    }

    /// <summary>
    /// 解析 caller 文件中第一个类的基类名
    /// </summary>
    static string? ResolveBaseClassName(string callerPath)
    {
        var fullPath = ResolveFilePath(callerPath);
        if (fullPath == null) return null;

        try
        {
            var code = File.ReadAllText(fullPath, Encoding.UTF8);
            var tree = CSharpSyntaxTree.ParseText(code);
            var root = tree.GetCompilationUnitRoot();

            var firstClass = root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault();
            if (firstClass?.BaseList == null) return null;

            // 基类通常是第一个（接口以 I 开头）
            foreach (var baseType in firstClass.BaseList.Types)
            {
                var name = baseType.Type.ToString();
                // 跳过接口（以 I 开头且第二个字母大写）
                if (name.StartsWith('I') && name.Length > 1 && char.IsUpper(name[1]))
                    continue;
                return NormalizeTypeName(name);
            }

            // 如果全是接口，返回第一个
            return NormalizeTypeName(firstClass.BaseList.Types.First().Type.ToString());
        }
        catch { return null; }
    }

    /// <summary>
    /// 解析 caller 文件中第一个类名
    /// </summary>
    static string? ResolveCurrentClassName(string callerPath)
    {
        var fullPath = ResolveFilePath(callerPath);
        if (fullPath == null) return null;

        try
        {
            var code = File.ReadAllText(fullPath, Encoding.UTF8);
            var tree = CSharpSyntaxTree.ParseText(code);
            var root = tree.GetCompilationUnitRoot();

            var firstClass = root.DescendantNodes().OfType<TypeDeclarationSyntax>().FirstOrDefault();
            return firstClass?.Identifier.Text;
        }
        catch { return null; }
    }

    /// <summary>
    /// 规范化类型名：去掉泛型参数、去掉命名空间前缀、去掉 ? 后缀
    /// "S3.WMS.Inventory.InventoryService" → "InventoryService"
    /// "List&lt;Order&gt;" → "List"
    /// "IDbContext?" → "IDbContext"
    /// </summary>
    static string NormalizeTypeName(string typeName)
    {
        // 去掉 nullable ?
        typeName = typeName.TrimEnd('?');

        // 去掉泛型参数
        var angleBracket = typeName.IndexOf('<');
        if (angleBracket > 0)
            typeName = typeName[..angleBracket];

        // 去掉数组 []
        var bracket = typeName.IndexOf('[');
        if (bracket > 0)
            typeName = typeName[..bracket];

        // 取最后一段（去掉命名空间）
        var lastDot = typeName.LastIndexOf('.');
        if (lastDot >= 0)
            typeName = typeName[(lastDot + 1)..];

        return typeName.Trim();
    }

    /// <summary>
    /// 从 caller 文件中提取 namespace 和 using 列表，用于 SCIP 结果排序。
    /// 如果 caller 包含 partial class，会通过 SCIP 查找所有分部文件并合并 using。
    /// </summary>
    public static CallerContext? GetCallerContext(string callerPath)
    {
        var fullPath = ResolveFilePath(callerPath);
        if (fullPath == null) return null;

        try
        {
            var (ns, usings, partialClassName) = ExtractFileContext(fullPath);

            // 如果是 partial class，查找其他分部文件并合并 using
            if (partialClassName != null && ns != null)
            {
                var otherFiles = FindPartialClassFiles(partialClassName, ns, callerPath);
                foreach (var otherFile in otherFiles)
                {
                    var otherFullPath = ResolveFilePath(otherFile);
                    if (otherFullPath == null) continue;
                    try
                    {
                        var (_, otherUsings, _) = ExtractFileContext(otherFullPath);
                        foreach (var u in otherUsings)
                            usings.Add(u);
                    }
                    catch { /* ignore */ }
                }
            }

            return new CallerContext(ns, usings);
        }
        catch { return null; }
    }

    /// <summary>
    /// 从单个文件提取 namespace、using 列表、以及 partial 类名（如果有）
    /// </summary>
    static (string? Namespace, HashSet<string> Usings, string? PartialClassName) ExtractFileContext(string fullPath)
    {
        var code = File.ReadAllText(fullPath, Encoding.UTF8);
        var tree = CSharpSyntaxTree.ParseText(code);
        var root = tree.GetCompilationUnitRoot();

        var usings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var u in root.Usings)
        {
            var ns = u.Name?.ToString();
            if (!string.IsNullOrEmpty(ns))
                usings.Add(ns);
        }

        string? fileNs = null;
        var nsDecl = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
        if (nsDecl != null)
            fileNs = nsDecl.Name.ToString();

        // 检测是否有 partial class
        string? partialClassName = root.DescendantNodes()
            .OfType<TypeDeclarationSyntax>()
            .FirstOrDefault(t => t.Modifiers.Any(m => m.Text == "partial"))
            ?.Identifier.Text;

        return (fileNs, usings, partialClassName);
    }

    /// <summary>
    /// 通过 SCIP 查找 partial class 的其他分部文件路径（排除当前文件）
    /// </summary>
    static List<string> FindPartialClassFiles(string className, string ns, string currentPath)
    {
        var result = new List<string>();
        var normalizedCurrent = currentPath.Replace('/', '\\');
        var nsPath = ns.Replace('.', '/') + "/";

        try
        {
            var symbols = SymbolResolver.ResolveSymbols(className, fuzzy: true, limit: 10);
            var classSymbols = symbols.Where(s =>
            {
                var sym = SymbolDbHelper.GetString(s, "symbol");
                return sym.EndsWith($"/{className}#") && sym.Contains(nsPath);
            });

            foreach (var sym in classSymbols)
            {
                var id = SymbolDbHelper.GetLong(sym, "id");
                var ranges = SymbolDbHelper.Query(
                    $@"SELECT d.relative_path
                       FROM defn_enclosing_ranges der
                       JOIN documents d ON der.document_id = d.id
                       WHERE der.symbol_id = {id};");

                foreach (var r in ranges)
                {
                    var p = SymbolDbHelper.GetString(r, "relative_path");
                    if (!p.Replace('/', '\\').Equals(normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                        result.Add(p);
                }
            }
        }
        catch { /* ignore */ }

        return result.Distinct().ToList();
    }

    public static string? ResolveFilePath(string relativePath)
    {
        if (string.IsNullOrEmpty(CSharpRoot)) return null;
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var fullPath = Path.Combine(CSharpRoot, normalized);
        if (File.Exists(fullPath)) return fullPath;

        var fileName = Path.GetFileName(normalized);
        return FindFileRecursive(CSharpRoot, fileName, normalized, 0);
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
}
