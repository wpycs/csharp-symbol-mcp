using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;

namespace CSharpMcp.Tools;

[McpServerToolType]
public static class FileOutlineTool
{
    static readonly string CSharpRoot = Environment.GetEnvironmentVariable("CSHARP_ROOT_PATH") ?? "";

    [McpServerTool(Name = "get_file_outline")]
    [Description("读取C#源文件并使用Roslyn提取文档大纲（命名空间、类、字段、属性、方法签名等）")]
    public static string GetFileOutline(
        [Description("C#文件的相对路径，如 S3.Order\\Save\\OrderSaveService.cs")] string path,
        [Description("是否包含 using 语句，默认 false")] bool includeUsings = false)
    {
        if (string.IsNullOrEmpty(CSharpRoot))
            return "错误: 未配置 CSHARP_ROOT_PATH 环境变量";

        var fullPath = ResolveFilePath(path);
        if (fullPath == null || !File.Exists(fullPath))
            return $"未找到文件: {path}\n根目录: {CSharpRoot}";

        try
        {
            var result = CSharpOutlineParser.ParseFile(fullPath);
            if (!includeUsings)
            {
                var lines = result.Split('\n').Where(l => !l.TrimStart().StartsWith("引用:")).ToArray();
                result = string.Join('\n', lines);
            }

            // 检测 partial class，通过 SCIP 查找其他分部文件
            var partialInfo = GetPartialClassInfo(fullPath, path);
            if (!string.IsNullOrEmpty(partialInfo))
                result = result + "\n" + partialInfo;

            return result;
        }
        catch (Exception ex)
        {
            return $"解析失败: {ex.Message}";
        }
    }

    /// <summary>
    /// 检测文件中的 partial 类，通过 SCIP 数据库查找所有分部定义位置
    /// </summary>
    static string GetPartialClassInfo(string fullPath, string relativePath)
    {
        // 用 Roslyn 快速解析，提取 partial 类名
        var code = File.ReadAllText(fullPath, Encoding.UTF8);
        var tree = CSharpSyntaxTree.ParseText(code);
        var root = tree.GetCompilationUnitRoot();

        // 提取 partial 类及其所在命名空间
        var partialTypes = root.DescendantNodes()
            .OfType<TypeDeclarationSyntax>()
            .Where(t => t.Modifiers.Any(m => m.Text == "partial"))
            .Select(t => (Name: t.Identifier.Text, Namespace: GetNamespace(t)))
            .Distinct()
            .ToList();

        if (partialTypes.Count == 0) return "";

        var sb = new StringBuilder();
        var normalizedCurrent = relativePath.Replace('/', '\\');

        foreach (var (className, ns) in partialTypes)
        {
            // 用 SCIP 查类定义的所有位置
            var symbols = SymbolResolver.ResolveSymbols(className, fuzzy: true, limit: 10);

            // 构建命名空间在 SCIP 符号中的路径格式，如 S3.Order → S3/Order/
            var nsPath = string.IsNullOrEmpty(ns) ? "" : ns.Replace('.', '/') + "/";

            // 筛选：symbol 以 ClassName# 结尾，且命名空间路径匹配
            var classSymbols = symbols.Where(s =>
            {
                var sym = SymbolDbHelper.GetString(s, "symbol");
                if (!sym.EndsWith($"/{className}#")) return false;
                // 有命名空间时要求符号包含对应路径
                if (!string.IsNullOrEmpty(nsPath))
                    return sym.Contains(nsPath);
                return true;
            }).ToList();

            if (classSymbols.Count == 0) continue;

            var otherFiles = new List<string>();
            foreach (var sym in classSymbols)
            {
                var id = SymbolDbHelper.GetLong(sym, "id");
                var ranges = SymbolDbHelper.Query(
                    $@"SELECT d.relative_path, der.start_line, der.end_line
                       FROM defn_enclosing_ranges der
                       JOIN documents d ON der.document_id = d.id
                       WHERE der.symbol_id = {id};");

                if (ranges.Count > 0)
                {
                    foreach (var r in ranges)
                    {
                        var p = SymbolDbHelper.GetString(r, "relative_path");
                        var sl = SymbolDbHelper.GetLong(r, "start_line") + 1;
                        var el = SymbolDbHelper.GetLong(r, "end_line") + 1;
                        if (!p.Replace('/', '\\').Equals(normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                            otherFiles.Add($"  {p} [行 {sl}-{el}]");
                    }
                }
                else
                {
                    // 回退到 mentions 查询
                    var defs = SymbolDbHelper.Query(
                        $@"SELECT d.relative_path, c.start_line, c.end_line
                           FROM mentions m JOIN chunks c ON m.chunk_id = c.id
                           JOIN documents d ON c.document_id = d.id
                           WHERE m.symbol_id = {id} AND m.role = 1;");
                    foreach (var d in defs)
                    {
                        var p = SymbolDbHelper.GetString(d, "relative_path");
                        var sl = SymbolDbHelper.GetLong(d, "start_line") + 1;
                        var el = SymbolDbHelper.GetLong(d, "end_line") + 1;
                        if (!p.Replace('/', '\\').Equals(normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                            otherFiles.Add($"  {p} [行 {sl}-{el}]");
                    }
                }
            }

            if (otherFiles.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"// 分部类 {className} 的其他定义文件:");
                foreach (var f in otherFiles.Distinct())
                    sb.AppendLine(f);
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 从类型声明向上查找所在的命名空间
    /// </summary>
    static string GetNamespace(TypeDeclarationSyntax type)
    {
        var parent = type.Parent;
        while (parent != null)
        {
            if (parent is NamespaceDeclarationSyntax ns)
                return ns.Name.ToString();
            if (parent is FileScopedNamespaceDeclarationSyntax fns)
                return fns.Name.ToString();
            parent = parent.Parent;
        }
        return "";
    }

    static string? ResolveFilePath(string relativePath)
    {
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var fullPath = Path.Combine(CSharpRoot, normalized);
        if (File.Exists(fullPath)) return fullPath;

        // 尝试在根目录下搜索匹配的文件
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
                var normalizedFile = file.Replace('/', '\\');
                var normalizedSuffix = relativeSuffix.Replace('/', '\\');
                if (normalizedFile.EndsWith(normalizedSuffix, StringComparison.OrdinalIgnoreCase))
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
        catch { /* ignore permission errors */ }
        return null;
    }
}
