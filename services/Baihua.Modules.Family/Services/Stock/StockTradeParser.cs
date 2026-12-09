using System.Globalization;
using System.Text.RegularExpressions;
using Baihua.Contracts.Stock;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 券商「成交明细 / 交割单」的文本解析器（纯函数，无 IO，可单测）。
///
/// 目标格式（同花顺/多数券商「当日成交」复制出来是 Tab 或多空格分隔），一行一笔成交：
/// 成交日期 | 证券代码 | 证券名称 | 操作(买入/卖出) | 成交价格 | 成交数量 | 手续费
///
/// 设计原则：用「6 位代码」定位关键列，用关键字识别方向，代码之后剩下的数字按
/// 「价格 → 数量 → 手续费」顺序取。列顺序有小幅差别（名称在前/在后、多一列成交金额）都不会解析失败：
/// 若出现第 4 个数字（常见于成交金额 = 价格×数量），能被识别出来并跳过。
/// </summary>
public static class StockTradeParser
{
    private static readonly Regex CodeRegex = new(@"^\d{6}$", RegexOptions.Compiled);
    private static readonly Regex DateRegex = new(@"(?<y>\d{4})[-/.年]?(?<m>\d{1,2})[-/.月]?(?<d>\d{1,2})", RegexOptions.Compiled);

    private static readonly string[] HeaderMarkers = { "证券代码", "成交数量", "成交价格", "成交金额", "委托编号" };
    private static readonly string[] MenuMarkers = { "资金股票", "当日委托", "历史委托", "历史成交", "查询[" };

    /// <summary>解析文本，返回成功行与错误行（错误带行号）</summary>
    public static (List<StockTradeParseRow> Rows, List<string> Errors) Parse(string? text)
    {
        var rows = new List<StockTradeParseRow>();
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return (rows, errors);

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var lineNo = 0;

        foreach (var raw in lines)
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (HeaderMarkers.Any(line.Contains)) continue;
            if (MenuMarkers.Any(line.Contains)) continue;

            var cells = SplitCells(raw);
            var codeIdx = cells.FindIndex(c => CodeRegex.IsMatch(c.Trim()));
            if (codeIdx < 0)
            {
                errors.Add($"第 {lineNo} 行：找不到 6 位证券代码 —— {Shorten(line)}");
                continue;
            }

            var code = cells[codeIdx].Trim();

            // 方向：任一单元格含「买」/「卖」；「证券买入」「担保品买入」都按含字判定
            string? side = null;
            foreach (var c in cells)
            {
                if (c.Contains('买')) { side = "buy"; break; }
                if (c.Contains('卖')) { side = "sell"; break; }
            }
            if (side == null)
            {
                errors.Add($"第 {lineNo} 行（{code}）：认不出方向（没有「买入」或「卖出」字样）");
                continue;
            }

            // 日期：整行找第一个像日期的单元格；找不到就用今天（导入后再手工改也可）
            var date = DateTime.Today;
            var dateFound = false;
            foreach (var c in cells)
            {
                if (TryParseDate(c, out var d)) { date = d; dateFound = true; break; }
            }

            // 代码之后的数字：价格 → 数量 → 手续费；若第 3 个数约等于「价格×数量」则判定为成交金额并跳过
            var numbers = new List<decimal>();
            for (var i = codeIdx + 1; i < cells.Count; i++)
            {
                var cell = cells[i].Trim();
                if (cell.Length == 0 || CodeRegex.IsMatch(cell)) continue;
                if (!LooksNumeric(cell)) continue;
                numbers.Add(ToDecimal(cell));
            }
            if (numbers.Count < 2)
            {
                errors.Add($"第 {lineNo} 行（{code}）：数字不足，至少需要「成交价格 + 成交数量」");
                continue;
            }

            var price = numbers[0];
            var shares = numbers[1];
            decimal? fee = numbers.Count >= 3 ? numbers[2] : null;
            if (fee.HasValue && shares > 0 && Math.Abs(fee.Value - price * shares) < Math.Max(1m, price * shares * 0.001m))
            {
                // 这一列更像成交金额而不是手续费：往后挪一位
                fee = numbers.Count >= 4 ? numbers[3] : null;
                if (fee.HasValue && Math.Abs(fee.Value - price * shares) < Math.Max(1m, price * shares * 0.001m))
                    fee = null;
            }

            if (price <= 0) { errors.Add($"第 {lineNo} 行（{code}）：成交价格必须大于 0"); continue; }
            if (shares <= 0) { errors.Add($"第 {lineNo} 行（{code}）：成交数量必须大于 0"); continue; }
            if (shares != decimal.Truncate(shares)) { errors.Add($"第 {lineNo} 行（{code}）：成交数量必须是整数股"); continue; }
            if (fee is < 0) { errors.Add($"第 {lineNo} 行（{code}）：手续费不能为负数"); continue; }

            rows.Add(new StockTradeParseRow
            {
                LineNo = lineNo,
                Code = code,
                Side = side,
                Price = price,
                Shares = shares,
                Fee = fee,
                TradeDate = date,
                DateParsed = dateFound
            });
        }

        return (rows, errors);
    }

    private static bool LooksNumeric(string cell)
    {
        var s = cell.Replace(",", "").Replace("，", "").Replace("元", "").Replace("＋", "").Replace("−", "-").Replace("－", "-").Trim();
        if (s.Length == 0) return false;
        return decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out _);
    }

    private static bool TryParseDate(string cell, out DateTime date)
    {
        date = DateTime.Today;
        if (!DateRegex.IsMatch(cell)) return false;
        var m = DateRegex.Match(cell);
        if (m.Groups["m"].Value.Length == 0 || m.Groups["d"].Value.Length == 0) return false;
        var y = int.Parse(m.Groups["y"].Value);
        var mo = int.Parse(m.Groups["m"].Value);
        var d = int.Parse(m.Groups["d"].Value);
        if (mo is < 1 or > 12 || d is < 1 or > 31) return false;
        try { date = new DateTime(y, mo, d); return true; }
        catch { return false; }
    }

    private static List<string> SplitCells(string line)
    {
        if (line.Contains('\t'))
            return line.Split('\t').Select(c => c.Trim()).ToList();

        var wide = Regex.Split(line.Trim(), @"[\s\u3000]{2,}")
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .ToList();
        if (wide.Count >= 4) return wide;

        return Regex.Split(line.Trim(), @"[\s\u3000]+")
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .ToList();
    }

    private static decimal ToDecimal(string? cell)
    {
        if (string.IsNullOrWhiteSpace(cell)) return 0m;
        var s = cell.Trim()
            .Replace(",", "").Replace("，", "")
            .Replace("－", "-").Replace("＋", "").Replace("−", "-").Replace("—", "").Replace("--", "")
            .Replace("元", "").Trim();
        if (s.Length == 0 || s == "-") return 0m;
        return decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0m;
    }

    private static string Shorten(string s) => s.Length <= 40 ? s : s[..40] + "…";
}
