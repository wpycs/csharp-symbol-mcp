using System.Diagnostics;
using System.Text.Json;

namespace CSharpMcp;

/// <summary>
/// 通过 sqlite3 CLI 查询符号数据库（保持与 JS 版本一致的查询方式）
/// </summary>
public static class SymbolDbHelper
{
    static readonly string DbPath = Environment.GetEnvironmentVariable("CSHARP_SYMBOL_DB") ?? "";
    static readonly string Sqlite3Path = Environment.GetEnvironmentVariable("SQLITE3_PATH") ?? "sqlite3.exe";

    public static List<Dictionary<string, JsonElement>> Query(string sql)
    {
        if (string.IsNullOrEmpty(DbPath))
            throw new InvalidOperationException("未配置 CSHARP_SYMBOL_DB 环境变量");

        var fullCmd = $".mode json\n{sql}";
        var psi = new ProcessStartInfo(Sqlite3Path, $"\"{DbPath}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi)!;
        proc.StandardInput.Write(fullCmd);
        proc.StandardInput.Close();

        var output = proc.StandardOutput.ReadToEnd();
        var error = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30000);

        if (proc.ExitCode != 0 && !string.IsNullOrWhiteSpace(error))
            throw new Exception($"SQLite query failed: {error}");

        var trimmed = output.Trim();
        if (string.IsNullOrEmpty(trimmed)) return [];

        return JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(trimmed) ?? [];
    }

    public static string GetString(Dictionary<string, JsonElement> row, string key)
    {
        if (row.TryGetValue(key, out var val) && val.ValueKind == JsonValueKind.String)
            return val.GetString() ?? "";
        return "";
    }

    public static long GetLong(Dictionary<string, JsonElement> row, string key)
    {
        if (row.TryGetValue(key, out var val))
        {
            if (val.ValueKind == JsonValueKind.Number) return val.GetInt64();
        }
        return 0;
    }
}
