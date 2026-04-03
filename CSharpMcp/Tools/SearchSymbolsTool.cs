using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text;

namespace CSharpMcp.Tools;

[McpServerToolType]
public static class SearchSymbolsTool
{
    [McpServerTool(Name = "search_symbols")]
    [Description("多关键词搜索C#符号定义。输入空格分隔的多个关键词，返回同时匹配所有关键词的符号及其定义位置。例如：'TouTiaoFXG ApplyWaybill' 会查找同时包含这两个词的符号。")]
    public static string SearchSymbols(
        [Description("空格分隔的多个关键词，如 'TouTiaoFXG ApplyWaybill'")] string keywords,
        [Description("最大返回数量，默认20")] int limit = 20)
    {
        try
        {
            var parts = keywords.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                return "请输入至少一个关键词";

            var ftsExpr = string.Join(" AND ",
                parts.Select(p => $"\"{p.Replace("\"", "\"\"").Replace("'", "''")}\""));

            var symbols = SymbolDbHelper.Query(
                $@"SELECT gs.id, gs.symbol, gs.display_name, gs.documentation,
                          LENGTH(gs.symbol) as symbol_length
                   FROM global_symbols gs
                   JOIN global_symbols_fts fts ON gs.id = fts.rowid
                   WHERE fts.symbol MATCH '{ftsExpr}'
                   ORDER BY symbol_length ASC, gs.symbol ASC
                   LIMIT {limit};");

            if (symbols.Count == 0)
                return $"未找到同时匹配 [{string.Join(", ", parts)}] 的符号";

            var sb = new StringBuilder();
            for (int i = 0; i < symbols.Count; i++)
            {
                if (i > 0) sb.AppendLine("\n---\n");
                var sym = symbols[i];
                sb.AppendLine(SymbolResolver.FormatSymbol(sym));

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
                        sb.AppendLine($"定义位置: {path} [{sl}:{sc} - {el}:{ec}]");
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
                        sb.AppendLine("(无定义信息)");
                    }
                }
            }
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"查询失败: {ex.Message}";
        }
    }
}
