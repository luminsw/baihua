using System.Globalization;
using System.Text.RegularExpressions;
using Baihua.Contracts.Stock;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 券商客户端「资金股票」列表的文本解析器（纯函数，无 IO，可单测）。
///
/// 目标格式（同花顺/多数券商客户端，复制出来是 Tab 或多空格分隔）：
/// 明细 | 证券代码 | 证券名称 | 股票余额 | 可用余额 | 冻结数量 | 成本价 | 市价 |
/// 盈亏 | 盈亏比(%) | 当日盈亏 | 当日盈亏比(%) | 市值 | 仓位占比(%) | 当日买入 | 当日卖出 | 交易市场
///
/// 设计原则：以"第一个 6 位数字单元格"为锚点定位代码列，其后的列按固定偏移取，
/// 这样前面有没有「明细」列、左菜单有没有混进来，都不影响解析。
/// </summary>
public static class StockImportParser
{
    private static readonly Regex CodeRegex = new(@"^\d{6}$", RegexOptions.Compiled);

    // 代码列之后的固定偏移
    private const int OffsetName = 1;
    private const int OffsetShares = 2;
    private const int OffsetCostPrice = 5;
    private const int OffsetMarketPrice = 6;

    private static readonly string[] HeaderMarkers = { "证券代码", "股票余额", "可用余额" };
    private static readonly string[] MenuMarkers = { "资金股票", "当日委托", "当日成交", "历史委托", "历史成交", "查询[" };

    /// <summary>解析文本，返回成功行与错误行（错误带行号）</summary>
    public static (List<StockImportRow> Rows, List<string> Errors) Parse(string? text)
    {
        var rows = new List<StockImportRow>();
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return (rows, errors);

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var lineNo = 0;

        foreach (var raw in lines)
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (HeaderMarkers.Any(line.Contains)) continue;   // 表头
            if (MenuMarkers.Any(line.Contains)) continue;     // 客户端左菜单

            var cells = SplitCells(raw);
            var codeIdx = cells.FindIndex(c => CodeRegex.IsMatch(c.Trim()));
            if (codeIdx < 0)
            {
                errors.Add($"第 {lineNo} 行：找不到 6 位证券代码 —— {Shorten(line)}");
                continue;
            }
            if (codeIdx + OffsetMarketPrice >= cells.Count)
            {
                errors.Add($"第 {lineNo} 行：列数不足，至少需要「代码/名称/余额/可用/冻结/成本价/市价」7 列");
                continue;
            }

            var code = cells[codeIdx].Trim();
            var name = cells[codeIdx + OffsetName].Trim();
            var shares = ToDecimal(cells[codeIdx + OffsetShares]);
            var cost = ToDecimal(cells[codeIdx + OffsetCostPrice]);
            var market = ToDecimal(cells[codeIdx + OffsetMarketPrice]);

            if (shares <= 0)
            {
                errors.Add($"第 {lineNo} 行（{code}）：股票余额为 0 或无法识别，已跳过");
                continue;
            }
            if (cost <= 0)
            {
                errors.Add($"第 {lineNo} 行（{code}）：成本价为空或 0，无法记账。若确实无成本，请手工补录");
                continue;
            }

            if (seen.TryGetValue(code, out var firstLine))
                errors.Add($"第 {lineNo} 行（{code}）：与第 {firstLine} 行重复，仅保留后一条");
            seen[code] = lineNo;

            rows.RemoveAll(r => r.Code == code);
            rows.Add(new StockImportRow
            {
                Code = code,
                Name = name,
                Shares = shares,
                CostPrice = cost,
                MarketPrice = market
            });
        }

        return (rows, errors);
    }

    /// <summary>按 Tab 优先切分；没有 Tab 时按 2 个以上空格切；仍不足则按单空格切</summary>
    private static List<string> SplitCells(string line)
    {
        if (line.Contains('\t'))
            return line.Split('\t').Select(c => c.Trim()).ToList();

        var wide = Regex.Split(line.Trim(), @"[\s\u3000]{2,}")
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .ToList();
        if (wide.Count >= 7) return wide;

        return Regex.Split(line.Trim(), @"[\s\u3000]+")
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .ToList();
    }

    /// <summary>把 "1,234.56" / "－1,234" / "—" / "--" 统一成 decimal（无法识别返回 0）</summary>
    private static decimal ToDecimal(string? cell)
    {
        if (string.IsNullOrWhiteSpace(cell)) return 0m;
        var s = cell.Trim()
            .Replace(",", "")
            .Replace("，", "")
            .Replace("－", "-")
            .Replace("＋", "")
            .Replace("−", "-")
            .Replace("—", "")
            .Replace("--", "")
            .Replace("元", "")
            .Trim();
        if (s.Length == 0 || s == "-") return 0m;
        return decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0m;
    }

    private static string Shorten(string s) => s.Length <= 40 ? s : s[..40] + "…";
}
