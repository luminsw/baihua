using System.Globalization;

namespace Baihua.Core.Services;

/// <summary>MCP 日期参数解析：空白返回 null，支持本地日期/ISO8601。</summary>
public static class DateArgParser
{
    public static bool TryParse(string? raw, out DateTime? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (!DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var parsed))
            return false;
        date = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Local);
        return true;
    }
}
