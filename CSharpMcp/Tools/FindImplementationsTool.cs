using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace CSharpMcp.Tools;

[McpServerToolType]
public static class FindImplementationsTool
{
    [McpServerTool(Name = "find_implementations")]
    [Description("查找C#接口或抽象类的实现/继承。输入接口/类名称，返回直接实现该接口/继承该类的类型及其位置。支持 IProxy.Call 格式查找方法的实现/重写。")]
    public static string FindImplementations(
        [Description("接口或抽象类名称，如 IAction、LogisticsBase。支持 IProxy.Call 格式查找方法实现")] string symbol,
        [Description("最大返回数量，默认50")] int limit = 50,
        [Description("调用方文件的相对路径，如 S3.Order\\Save\\OrderSaveService.cs。提供后可利用 caller 的命名空间和 using（含分部类）对同名接口/类的结果排序，提高准确性")] string? caller = null)
    {
        try
        {
            // 解析 Interface.Method 格式
            var (typeName, methodName) = ParseInterfaceMethod(symbol);

            // 精确查找类型符号
            var typeNameEsc = typeName.Replace("'", "''");
            var symbols = SymbolDbHelper.Query(
                $@"SELECT gs.id, gs.symbol, gs.display_name, gs.documentation
                   FROM global_symbols gs
                   JOIN global_symbols_fts fts ON gs.id = fts.rowid
                   WHERE fts.symbol MATCH '""{typeNameEsc}""'
                     AND gs.symbol LIKE '%/{typeNameEsc}#'
                   ORDER BY LENGTH(gs.symbol) ASC
                   LIMIT 10;");

            if (symbols.Count == 0)
                return $"未找到符号: {typeName}";

            // 有 caller 时，用 namespace/using 对同名接口/类排序，取最相关的
            if (!string.IsNullOrEmpty(caller) && symbols.Count > 1)
                symbols = SortByCallerContext(symbols, caller);

            var sym = symbols[0];
            var sb = new StringBuilder();
            sb.AppendLine(SymbolResolver.FormatSymbol(sym));

            var baseId = SymbolDbHelper.GetLong(sym, "id");

            if (methodName != null)
            {
                // 查方法/属性的实现：先找到基类型中该方法的符号 ID
                var methodEsc = methodName.Replace("'", "''");
                var methodSymbols = SymbolDbHelper.Query(
                    $@"SELECT gs.id, gs.symbol, gs.display_name
                       FROM global_symbols gs
                       JOIN global_symbols_fts fts ON gs.id = fts.rowid
                       WHERE fts.symbol MATCH '""{methodEsc}""'
                         AND gs.symbol LIKE '%/{typeNameEsc}#{methodEsc}%'
                       ORDER BY LENGTH(gs.symbol) ASC
                       LIMIT 10;");

                if (methodSymbols.Count == 0)
                    return sb.AppendLine($"未找到方法: {typeName}.{methodName}").ToString().TrimEnd();

                // 对每个匹配的方法符号查 inheritance_chains
                var seen = new HashSet<long>();
                var allImpls = new List<Dictionary<string, JsonElement>>();
                foreach (var ms in methodSymbols)
                {
                    var msId = SymbolDbHelper.GetLong(ms, "id");
                    var impls = QueryInheritanceImpls(msId, limit);
                    foreach (var impl in impls)
                    {
                        var id = SymbolDbHelper.GetLong(impl, "id");
                        if (seen.Add(id)) allImpls.Add(impl);
                    }
                }

                if (allImpls.Count == 0)
                {
                    sb.AppendLine($"未找到 {methodName} 的实现/重写");
                }
                else
                {
                    sb.AppendLine($"{methodName} 的实现/重写 ({allImpls.Count}个):");
                    foreach (var impl in allImpls)
                        AppendImplInfo(sb, impl);
                }
            }
            else
            {
                // 查类型的直接实现/继承
                var impls = QueryInheritanceImpls(baseId, limit);

                if (impls.Count == 0)
                {
                    sb.AppendLine("未找到直接实现");
                }
                else
                {
                    sb.AppendLine($"直接实现 ({impls.Count}个):");
                    foreach (var impl in impls)
                        AppendImplInfo(sb, impl);
                }
            }

            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"查询失败: {ex.Message}";
        }
    }

    /// <summary>
    /// 通过 inheritance_chains 表查直接实现（depth=1），带定义位置
    /// </summary>
    static List<Dictionary<string, JsonElement>> QueryInheritanceImpls(long baseSymbolId, int limit)
    {
        return SymbolDbHelper.Query(
            $@"SELECT gs.id, gs.symbol, gs.display_name,
                    d.relative_path, der.start_line, der.start_char, der.end_line, der.end_char
             FROM inheritance_chains ic
             JOIN global_symbols gs ON ic.symbol_id = gs.id
             LEFT JOIN defn_enclosing_ranges der ON der.symbol_id = gs.id
             LEFT JOIN documents d ON d.id = der.document_id
             WHERE ic.base_symbol_id = {baseSymbolId} AND ic.depth = 1
             GROUP BY gs.id
             ORDER BY gs.symbol ASC
             LIMIT {limit};");
    }

    /// <summary>
    /// 通过 inheritance_chains 反向查父类/接口（用于 find_definition 溯源）
    /// </summary>
    public static List<Dictionary<string, JsonElement>> QueryInheritanceBases(long symbolId)
    {
        return SymbolDbHelper.Query(
            $@"SELECT gs.id, gs.symbol, gs.display_name,
                    d.relative_path, der.start_line, der.start_char, der.end_line, der.end_char
             FROM inheritance_chains ic
             JOIN global_symbols gs ON ic.base_symbol_id = gs.id
             LEFT JOIN defn_enclosing_ranges der ON der.symbol_id = gs.id
             LEFT JOIN documents d ON d.id = der.document_id
             WHERE ic.symbol_id = {symbolId} AND ic.depth = 1
             GROUP BY gs.id
             ORDER BY gs.symbol ASC
             LIMIT 20;");
    }

    /// <summary>
    /// 根据 caller 文件的 namespace/using 对结果排序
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

    static (string TypeName, string? MethodName) ParseInterfaceMethod(string symbol)
    {
        var dotIdx = symbol.LastIndexOf('.');
        if (dotIdx > 0 && dotIdx < symbol.Length - 1)
        {
            var left = symbol[..dotIdx];
            var right = symbol[(dotIdx + 1)..];
            if (left.Length > 0 && char.IsUpper(left[0]))
                return (left, right);
        }
        return (symbol, null);
    }

    static void AppendImplInfo(StringBuilder sb, Dictionary<string, JsonElement> impl)
    {
        var name = SymbolDbHelper.GetString(impl, "display_name");
        if (string.IsNullOrEmpty(name)) name = SymbolDbHelper.GetString(impl, "symbol");
        var path = SymbolDbHelper.GetString(impl, "relative_path");
        var sl = SymbolDbHelper.GetLong(impl, "start_line") + 1;
        var sc = SymbolDbHelper.GetLong(impl, "start_char") + 1;
        var el = SymbolDbHelper.GetLong(impl, "end_line") + 1;
        var ec = SymbolDbHelper.GetLong(impl, "end_char") + 1;
        sb.AppendLine($"  {name}");
        if (!string.IsNullOrEmpty(path))
            sb.AppendLine($"    位置: {path} [{sl}:{sc} - {el}:{ec}]");
    }
}
