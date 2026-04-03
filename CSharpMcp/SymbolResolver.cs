using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CSharpMcp;

public static class SymbolResolver
{
    /// <summary>
    /// 解析 symbol 参数，支持 ClassName.MethodName 格式
    /// </summary>
    public static (string? ClassName, string MethodName) ParseSymbolInput(string symbol)
    {
        var dotIdx = symbol.LastIndexOf('.');
        if (dotIdx > 0 && dotIdx < symbol.Length - 1)
            return (symbol[..dotIdx], symbol[(dotIdx + 1)..]);
        return (null, symbol);
    }

    /// <summary>
    /// 符号解析（使用 FTS5 trigram 索引加速）
    /// </summary>
    public static List<Dictionary<string, JsonElement>> ResolveSymbols(string symbolName, bool fuzzy = true, int limit = 20)
    {
        var (className, methodName) = ParseSymbolInput(symbolName);
        var escaped = methodName.Replace("'", "''");

        string sql;
        if (className != null)
        {
            var classEsc = className.Replace("'", "''");
            // 将命名空间前缀中的 . 转为 / 以匹配 SCIP 符号路径格式
            // 如 S3.API.Helper.Logistics → S3/API/Helper/Logistics
            var classPathEsc = classEsc.Replace('.', '/');

            sql = $@"SELECT gs.id, gs.symbol, gs.display_name, gs.documentation,
                    CASE 
                      WHEN gs.symbol LIKE '%/{classPathEsc}#{escaped}()%' THEN 0
                      WHEN gs.symbol LIKE '%/{classPathEsc}#{escaped}(+%' THEN 1
                      WHEN gs.symbol LIKE '%/{classPathEsc}#{escaped}%' THEN 2
                      WHEN gs.symbol LIKE '%{classPathEsc}%{escaped}%' THEN 3
                      WHEN gs.symbol LIKE '%/{classEsc}#{escaped}()%' THEN 4
                      WHEN gs.symbol LIKE '%/{classEsc}#{escaped}%' THEN 5
                      WHEN gs.symbol LIKE '%{classEsc}%{escaped}%' THEN 6
                      ELSE 7
                    END as match_priority,
                    LENGTH(gs.symbol) as symbol_length
             FROM global_symbols gs
             JOIN global_symbols_fts fts ON gs.id = fts.rowid
             WHERE fts.symbol MATCH '""{escaped}""'
               AND (gs.symbol LIKE '%{classPathEsc}%{escaped}%' OR gs.symbol LIKE '%{classEsc}%{escaped}%')
             ORDER BY match_priority ASC, symbol_length ASC, gs.symbol ASC
             LIMIT {limit};";
        }
        else
        {
            sql = $@"SELECT gs.id, gs.symbol, gs.display_name, gs.documentation,
                    CASE 
                      WHEN gs.symbol = '{escaped}' THEN 0
                      WHEN gs.symbol = '{escaped}#' THEN 1
                      WHEN gs.symbol LIKE '%#{escaped}()%' THEN 2
                      WHEN gs.symbol LIKE '%#{escaped}(+%' THEN 3
                      WHEN gs.symbol LIKE '%/{escaped}#' THEN 4
                      WHEN gs.symbol LIKE '%/{escaped}()%' THEN 5
                      WHEN gs.symbol LIKE '%/{escaped}' THEN 6
                      WHEN gs.symbol LIKE '%/{escaped}/%' THEN 7
                      ELSE 8
                    END as match_priority,
                    LENGTH(gs.symbol) as symbol_length
             FROM global_symbols gs
             JOIN global_symbols_fts fts ON gs.id = fts.rowid
             WHERE fts.symbol MATCH '""{escaped}""'
             ORDER BY match_priority ASC, symbol_length ASC, gs.symbol ASC
             LIMIT {limit};";
        }
        return SymbolDbHelper.Query(sql);
    }

    public static string FormatSymbol(Dictionary<string, JsonElement> sym)
    {
        var parts = new List<string>();
        var displayName = SymbolDbHelper.GetString(sym, "display_name");
        var symbol = SymbolDbHelper.GetString(sym, "symbol");
        var doc = SymbolDbHelper.GetString(sym, "documentation");

        if (!string.IsNullOrEmpty(displayName)) parts.Add(displayName);
        if (!string.IsNullOrEmpty(symbol)) parts.Add($"Symbol: {symbol}");
        if (!string.IsNullOrEmpty(doc)) parts.Add($"Doc: {doc}");
        return string.Join("\n", parts);
    }

    /// <summary>
    /// 从 SCIP 符号的 display_name 中提取类型信息
    /// </summary>
    public static string? ExtractTypeInfo(Dictionary<string, JsonElement> sym)
    {
        var raw = SymbolDbHelper.GetString(sym, "display_name");
        if (string.IsNullOrEmpty(raw)) return null;

        var codeMatch = Regex.Match(raw, @"```cs\s*\n([\s\S]*?)\n```");
        if (!codeMatch.Success) return null;

        var code = codeMatch.Groups[1].Value.Trim();

        // 跳过 class/interface/struct/enum/namespace 声明
        if (Regex.IsMatch(code, @"^(class|interface|struct|enum|namespace)\s", RegexOptions.IgnoreCase))
            return null;

        // 处理参数带默认值的方括号
        if (code.StartsWith('[') && code.EndsWith(']'))
        {
            code = code[1..^1];
            code = Regex.Replace(code, @"\s*=\s*[^,\]]*$", "").Trim();
        }

        // 去掉修饰符
        code = Regex.Replace(code,
            @"^(?:(?:public|private|protected|internal|readonly|static|virtual|override|abstract|async|new|sealed|volatile|extern)\s+)+",
            "");

        // 去掉方法签名
        code = Regex.Replace(code, @"\([\s\S]*\)\s*$", "").Trim();

        // 提取类型（最后一个空格前的部分）
        var typeNameMatch = Regex.Match(code, @"^(.+?)\s+([\w.]+(?:\[\])?)$");
        if (typeNameMatch.Success)
            return typeNameMatch.Groups[1].Value.Trim();

        return null;
    }

    /// <summary>
    /// 判断前缀是否自带命名空间（包含 "."，如 S3.API.Helper.Logistics）
    /// </summary>
    public static bool IsNamespaceQualified(string prefix)
    {
        return prefix.Contains('.');
    }

    /// <summary>
    /// 用前缀自身的命名空间路径过滤 SCIP 结果，只保留路径匹配的符号
    /// </summary>
    public static List<Dictionary<string, JsonElement>> FilterByNamespacePath(
        List<Dictionary<string, JsonElement>> symbols, string nsQualifiedPrefix)
    {
        // S3.API.Helper.Logistics → S3/API/Helper/Logistics
        var nsPath = nsQualifiedPrefix.Replace('.', '/');
        var filtered = symbols.Where(s =>
        {
            var sym = SymbolDbHelper.GetString(s, "symbol");
            return sym.Contains(nsPath);
        }).ToList();

        return filtered.Count > 0 ? filtered : symbols;
    }
}
