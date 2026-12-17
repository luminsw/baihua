using Microsoft.AspNetCore.Mvc;
using System.Text;
using System.Text.Json;

namespace Baihua.Modules.Family.Controllers;

public partial class LogsController : ControllerBase
{
    private IActionResult HandleGetLogs(
        string? level,
        string? category,
        string? search,
        string? since,
        string? until,
        int lines,
        string? file,
        string? correlationId)
    {
        lines = Math.Clamp(lines, 1, 1000);

        string fileName;
        if (!string.IsNullOrEmpty(file))
        {
            // 只接受规范文件名，拒绝路径分隔符/穿越（如 ../server.env）
            if (!AllowedLogFilePattern.IsMatch(file) || !string.Equals(Path.GetFileName(file), file, StringComparison.Ordinal))
                return BadRequest(new { error = "Invalid log file name" });
            fileName = file;
        }
        else
        {
            fileName = $"baihua-server-{DateTime.Now:yyyyMMdd}.log";
        }

        var logFile = Path.Combine(_logsDir, fileName);
        if (!System.IO.File.Exists(logFile))
        {
            return Ok(new { total = 0, logs = Array.Empty<object>(), file = fileName });
        }

        var minLevel = ParseLevel(level);

        DateTime? sinceTime = null, untilTime = null;
        if (!string.IsNullOrEmpty(since) && DateTime.TryParse(since, out var st)) sinceTime = st;
        if (!string.IsNullOrEmpty(until) && DateTime.TryParse(until, out var ut)) untilTime = ut;

        // 流式扫描 + 只保留最近 lines 条命中：避免 ReadAllLines 把大日志文件整份读进内存
        var matches = new Queue<Dictionary<string, JsonElement>>();

        using var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            Dictionary<string, JsonElement>? entry;
            try
            {
                entry = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(line);
                if (entry == null) continue;
            }
            catch { continue; }

            if (minLevel != null && entry.TryGetValue("Level", out var entryLevel))
            {
                var entryLevelInt = LevelToInt(entryLevel.ValueKind == JsonValueKind.String ? entryLevel.GetString() ?? "" : "");
                if (entryLevelInt < minLevel.Value) continue;
            }

            if (!string.IsNullOrEmpty(category) && entry.TryGetValue("Cat", out var entryCat))
            {
                var catStr = entryCat.ValueKind == JsonValueKind.String ? entryCat.GetString() ?? "" : "";
                if (!catStr.StartsWith(category, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (!string.IsNullOrEmpty(search))
            {
                var msgStr = TryGetString(entry, "Msg");
                var errMsgStr = TryGetString(entry, "ErrMsg");
                if (!msgStr.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                    !errMsgStr.Contains(search, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (sinceTime != null && entry.TryGetValue("Ts", out var entryTs))
            {
                var tsStr = entryTs.ValueKind == JsonValueKind.String ? entryTs.GetString() ?? "" : "";
                if (DateTime.TryParse(tsStr, out var ts) && ts < sinceTime.Value)
                    continue;
            }
            if (untilTime != null && entry.TryGetValue("Ts", out var entryTs2))
            {
                var tsStr2 = entryTs2.ValueKind == JsonValueKind.String ? entryTs2.GetString() ?? "" : "";
                if (DateTime.TryParse(tsStr2, out var ts2) && ts2 > untilTime.Value)
                    continue;
            }

            if (!string.IsNullOrEmpty(correlationId) && !MatchesCorrelationId(entry, correlationId))
                continue;

            matches.Enqueue(entry);
            while (matches.Count > lines)
                matches.Dequeue();
        }

        // 队列中已是时间顺序（与写入顺序一致）
        var results = matches.ToList();

        return Ok(new { total = results.Count, logs = results, file = fileName });
    }

    private static bool MatchesCorrelationId(Dictionary<string, JsonElement> entry, string correlationId)
    {
        if (entry.TryGetValue("Cid", out var cid) &&
            cid.ValueKind == JsonValueKind.String &&
            string.Equals(cid.GetString(), correlationId, StringComparison.OrdinalIgnoreCase))
            return true;

        // 兼容旧格式：CorrelationId 可能出现在结构化参数里
        if (entry.TryGetValue("Props", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in props.EnumerateObject())
            {
                if (string.Equals(prop.Name, "CorrelationId", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String &&
                    string.Equals(prop.Value.GetString(), correlationId, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static string TryGetString(Dictionary<string, JsonElement> entry, string key)
        => entry.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static int? ParseLevel(string? level) => level?.ToUpperInvariant() switch
    {
        "TRCE" => 0,
        "DBG" or "DEBUG" => 1,
        "INFO" or "INFORMATION" => 2,
        "WARN" or "WARNING" => 3,
        "ERR" or "ERROR" => 4,
        "CRIT" or "CRITICAL" or "FATAL" => 5,
        _ => null
    };

    private static int LevelToInt(string level) => level.ToUpperInvariant() switch
    {
        "TRCE" => 0,
        "DBG" => 1,
        "INFO" => 2,
        "WARN" => 3,
        "ERR" => 4,
        "CRIT" => 5,
        _ => 2
    };
}
