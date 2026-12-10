using Baihua.Contracts.Stock;
using System.Globalization;
using System.Text.Json;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 估值分位的取数与计算（纯函数，便于单测）。
///
/// 源：东财数据中心「估值分析」<c>RPT_VALUEANALYSIS_DET</c>——按交易日给出 PE(TTM)/PB(MRQ)/PS(TTM)，
/// 一次请求可取上千行，5 年窗口约 1250 个交易日，一枪打完就够。
///
/// 为什么不用已有的行情接口：<c>push2</c> 的 ulist 只给**当前** PE/PB（腾讯行情同样只有当天），
/// 没有历史就没有分位，而「贵不贵」问的恰恰是「相对它自己过去几年算贵吗」。
///
/// 口径刻意写死，不做成参数：
/// <list type="bullet">
/// <item>分位 = 窗口内「值 ≤ 当期值」的交易日占比 × 100，越低越便宜；</item>
/// <item>只统计**正**值：亏损股的负 PE 若参与排序，会把「市盈率 −30 倍」算成「史上最便宜」，结论正好反了；</item>
/// <item>有效样本不足 <see cref="MinSamples"/> 个交易日不给分位：次新股上市三个月的「分位」只是噪声；</item>
/// <item>窗口锚点用**序列最新交易日**而不是今天：停牌股的序列会落后几天，钉今天会把整个窗口往后挪。</item>
/// </list>
/// </summary>
public static class StockValuationSources
{
    /// <summary>东财估值分析的报表名（对外契约，改名等于接口改版）</summary>
    public const string ReportName = "RPT_VALUEANALYSIS_DET";

    /// <summary>主窗口：5 年</summary>
    public const int WindowYears = 5;

    /// <summary>次窗口：3 年（看近端是否比 5 年更极端）</summary>
    public const int ShortWindowYears = 3;

    /// <summary>给分位所需的最少有效样本（交易日）</summary>
    public const int MinSamples = 60;

    /// <summary>一次取多少行。5 年 ≈ 1250 个交易日，留余量；东财实测 1300+ 可用</summary>
    public const int PageSize = 1400;

    private const string Columns = "SECURITY_CODE,SECURITY_NAME_ABBR,TRADE_DATE,PE_TTM,PB_MRQ,PS_TTM";

    /// <summary>估值序列里的一天。三个比率都可能为空（新股上市首日没有 TTM 口径）</summary>
    public sealed record Point(DateTime Date, decimal? Pe, decimal? Pb, decimal? Ps);

    /// <summary>
    /// 拼取数地址。sorted 必须倒序（新的在前），<see cref="Build"/> 依赖第一行当「当期」，
    /// 这里也顺手让 pageSize 截断时保留的是最近的一段。
    /// </summary>
    public static string BuildUrl(string code)
        => "https://datacenter-web.eastmoney.com/api/data/v1/get"
           + $"?reportName={ReportName}&columns={Columns}"
           + $"&filter={Uri.EscapeDataString($"(SECURITY_CODE=\"{code}\")")}"
           + "&sortColumns=TRADE_DATE&sortTypes=-1"
           + $"&pageSize={PageSize}&pageNumber=1&source=WEB&client=WEB";

    /// <summary>
    /// 解析响应。返回（序列, 名称, 错误）：错误非空表示这条代码没拿到数据，
    /// 序列为空但错误为空是「接口成功、确实没有这只票」——两种都要能显形，不能都当 0。
    /// 不抛异常：单只失败不该让整批（一个面板）挂掉。
    /// </summary>
    public static (List<Point> Points, string? Name, string? Error) Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (new(), null, "估值接口返回空响应");
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // 失败响应长这样：{"result":null,"success":false,"message":"返回数据为空","code":9201}
            if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                var msg = root.TryGetProperty("message", out var m) ? m.GetString() : null;
                return (new(), null, string.IsNullOrWhiteSpace(msg) ? "估值接口返回失败" : msg);
            }
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                return (new(), null, "估值接口没有 result");
            if (!result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return (new(), null, "估值接口没有 data");

            var points = new List<Point>();
            string? name = null;
            foreach (var row in data.EnumerateArray())
            {
                var dateText = row.TryGetProperty("TRADE_DATE", out var d) ? d.GetString() : null;
                if (!DateTime.TryParse(dateText, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date)) continue;
                name ??= row.TryGetProperty("SECURITY_NAME_ABBR", out var n) ? n.GetString() : null;
                points.Add(new Point(date.Date,
                    ReadDecimal(row, "PE_TTM"),
                    ReadDecimal(row, "PB_MRQ"),
                    ReadDecimal(row, "PS_TTM")));
            }
            return (points, name, null);
        }
        catch (JsonException ex)
        {
            return (new(), null, "估值响应解析失败：" + ex.Message);
        }
    }

    private static decimal? ReadDecimal(JsonElement row, string prop)
        => row.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number
            ? el.GetDecimal()
            : null;

    /// <summary>
    /// 由序列算出 DTO：当期值取最新一条，分位/中位数按 5 年与 3 年两个窗口算。
    /// 传入序列允许乱序（东财已倒序，但解析层不假设）。
    /// </summary>
    public static StockValuationDto Build(string code, string? name, IReadOnlyList<Point> points)
    {
        var dto = new StockValuationDto { Code = code, Name = name };
        if (points.Count == 0)
        {
            dto.Error = "没有估值数据";
            return dto;
        }

        var ordered = points.OrderByDescending(p => p.Date).ToList();
        var latest = ordered[0];
        dto.TradeDate = latest.Date;
        dto.PeTtm = latest.Pe;
        dto.PbMrq = latest.Pb;
        dto.PsTtm = latest.Ps;

        var w5 = ordered.Where(p => p.Date >= latest.Date.AddYears(-WindowYears)).ToList();
        var w3 = ordered.Where(p => p.Date >= latest.Date.AddYears(-ShortWindowYears)).ToList();
        dto.Samples5y = w5.Count;
        dto.Samples3y = w3.Count;
        dto.WindowStart = w5.Count > 0 ? w5[^1].Date : null;

        dto.PePct5y = Percentile(w5.Select(p => p.Pe), latest.Pe);
        dto.PbPct5y = Percentile(w5.Select(p => p.Pb), latest.Pb);
        dto.PsPct5y = Percentile(w5.Select(p => p.Ps), latest.Ps);
        dto.PePct3y = Percentile(w3.Select(p => p.Pe), latest.Pe);
        dto.PbPct3y = Percentile(w3.Select(p => p.Pb), latest.Pb);
        dto.PeMedian5y = Median(w5.Select(p => p.Pe));
        dto.PbMedian5y = Median(w5.Select(p => p.Pb));
        return dto;
    }

    /// <summary>
    /// 分位：窗口内「值 ≤ 当期值」的有效样本占比 × 100（1 位小数）。
    /// 当期值 ≤ 0（亏损 / 净资产为负）或有效样本不足 <see cref="MinSamples"/> 时返回 null——
    /// 返回 0 会被读成「史上最便宜」，那是把「算不出来」说成了结论。
    /// </summary>
    public static decimal? Percentile(IEnumerable<decimal?> series, decimal? current)
    {
        if (current is not > 0) return null;
        var values = series.Where(v => v is > 0).Select(v => v!.Value).ToList();
        if (values.Count < MinSamples) return null;
        var hits = values.Count(v => v <= current.Value);
        return Math.Round(100m * hits / values.Count, 1);
    }

    /// <summary>中位数（只用正值，同 <see cref="Percentile"/> 口径）；无有效样本返回 null</summary>
    public static decimal? Median(IEnumerable<decimal?> series)
    {
        var values = series.Where(v => v is > 0).Select(v => v!.Value).OrderBy(v => v).ToList();
        if (values.Count == 0) return null;
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : Math.Round((values[mid - 1] + values[mid]) / 2m, 4);
    }

    /// <summary>
    /// 代码规整：只认 6 位 A 股代码（<c>600519.SH</c> 取前 6 位），去重保序，最多 <paramref name="max"/> 只。
    /// 上限是防手滑——一次问几百只会把外部接口当成压测，也会让面板等上十几秒。
    /// </summary>
    public static List<string> NormalizeCodes(IEnumerable<string?>? codes, int max)
    {
        var result = new List<string>();
        if (codes == null || max <= 0) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in codes)
        {
            var code = NormalizeCode(raw);
            if (code == null || !seen.Add(code)) continue;
            result.Add(code);
            if (result.Count >= max) break;
        }
        return result;
    }

    /// <summary>单个代码规整：取开头的 6 位数字，不足 6 位或不以数字开头返回 null</summary>
    public static string? NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var digits = new string(raw.Trim().TakeWhile(char.IsAsciiDigit).ToArray());
        return digits.Length == 6 ? digits : null;
    }
}
