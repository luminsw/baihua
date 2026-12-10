using Baihua.Modules.Family.Services.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 估值分位的解析与统计口径。
///
/// 这组断言的对象是「结论对不对」，不是「代码跑不跑」：分位算错不会报错，
/// 只会让「便宜」和「贵」反过来——而用户看的就是这句话。
/// 所以覆盖的是几条会改变结论的分支：负值怎么处理、样本多短才不给分位、
/// 5 年窗口的边界算不算进来、失败响应怎么显形。
/// </summary>
public class StockValuationSourcesTests
{
    private static readonly DateTime Latest = new(2026, 12, 10);

    private static StockValuationSources.Point P(int daysAgo, decimal? pe, decimal? pb = null, decimal? ps = null)
        => new(Latest.AddDays(-daysAgo), pe, pb, ps);

    /// <summary>造一段同日历的序列：最新一行在最前（东财就是这个顺序）</summary>
    private static List<StockValuationSources.Point> Series(params decimal?[] peValues)
    {
        var list = new List<StockValuationSources.Point>(peValues.Length);
        for (var i = 0; i < peValues.Length; i++) list.Add(P(i, peValues[i]));
        return list;
    }

    private static string Json(params (string Date, decimal? Pe, decimal? Pb, decimal? Ps)[] rows)
    {
        var body = string.Join(',', rows.Select(r =>
        {
            string N(decimal? v) => v.HasValue ? v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
            return $"{{\"SECURITY_CODE\":\"600519\",\"SECURITY_NAME_ABBR\":\"贵州茅台\","
                   + $"\"TRADE_DATE\":\"{r.Date}\",\"PE_TTM\":{N(r.Pe)},\"PB_MRQ\":{N(r.Pb)},\"PS_TTM\":{N(r.Ps)}}}";
        }));
        return $"{{\"version\":\"1\",\"success\":true,\"result\":{{\"pages\":1,\"count\":{rows.Length},\"data\":[{body}]}}}}";
    }

    /// <summary>真实响应片段（2026-12-10 抓的茅台三行）：按字段名取，不按位置取。</summary>
    [Fact]
    public void 按字段名解析估值序列()
    {
        var (points, name, error) = StockValuationSources.Parse(Json(
            ("2026-12-10 00:00:00", 23.21089533m, 7.03167828m, 10.93264614m),
            ("2026-12-09 00:00:00", 23.17255335m, 7.02006268m, 10.91458655m),
            ("2026-12-08 00:00:00", 22.95m, 6.96m, 10.81m)));

        Assert.Null(error);
        Assert.Equal("贵州茅台", name);
        Assert.Equal(3, points.Count);
        Assert.Equal(new DateTime(2026, 12, 10), points[0].Date);
        Assert.Equal(23.21089533m, points[0].Pe);
        Assert.Equal(7.03167828m, points[0].Pb);
        Assert.Equal(10.93264614m, points[0].Ps);
    }

    /// <summary>
    /// 失败响应长这样：{"result":null,"success":false,"message":"返回数据为空","code":9201}。
    /// 必须把源的消息带出来——「无数据」和「接口挂了」在界面上的处理不一样。
    /// </summary>
    [Fact]
    public void 失败响应带出源的消息()
    {
        var (points, _, error) = StockValuationSources.Parse(
            "{\"version\":null,\"result\":null,\"success\":false,\"message\":\"返回数据为空\",\"code\":9201}");

        Assert.Empty(points);
        Assert.Equal("返回数据为空", error);
    }

    /// <summary>坏 JSON 不抛给调用方：一只票的解析失败不该让整个面板 500。</summary>
    [Fact]
    public void 坏JSON返回解析失败而不是抛异常()
    {
        var (points, _, error) = StockValuationSources.Parse("<html>502 Bad Gateway</html>");

        Assert.Empty(points);
        Assert.NotNull(error);
        Assert.StartsWith("估值响应解析失败", error);
    }

    /// <summary>分位 = 窗口内「不高于当期值」的交易日占比：20 当期值、100 天里 81 天不高过它 → 81%。</summary>
    [Fact]
    public void 分位等于不高于当期值的交易日占比()
    {
        var peValues = new List<decimal?> { 20m };            // 当期
        peValues.AddRange(Enumerable.Repeat<decimal?>(10m, 80));
        peValues.AddRange(Enumerable.Repeat<decimal?>(30m, 19));
        Assert.Equal(100, peValues.Count);

        var dto = StockValuationSources.Build("600519", "贵州茅台", Series(peValues.ToArray()));

        Assert.Equal(81m, dto.PePct5y);
        Assert.Equal(100, dto.Samples5y);
    }

    /// <summary>
    /// 负市盈率（亏损）不参与排序。若参与，「PE −5」会被算成极低值，
    /// 于是亏损股在分位表上显示成「史上最便宜」——结论正好反了。
    /// </summary>
    [Fact]
    public void 负PE不参与分位排序()
    {
        var peValues = new List<decimal?> { 10m };             // 当期
        peValues.AddRange(Enumerable.Repeat<decimal?>(10m, 79));  // 有效样本 80
        peValues.AddRange(Enumerable.Repeat<decimal?>(null, 5));
        peValues.AddRange(Enumerable.Repeat<decimal?>(-5m, 15));  // 亏损的交易日

        var dto = StockValuationSources.Build("600519", "贵州茅台", Series(peValues.ToArray()));

        // 80 个有效值全都不高于当期 10 → 100%；负值和空值都不进分母
        Assert.Equal(100m, dto.PePct5y);
        Assert.Equal(100, dto.Samples5y);
    }

    /// <summary>当期本身就亏（PE ≤ 0）时不给分位：显示「—」，而不是「0%＝最便宜」。</summary>
    [Fact]
    public void 当期PE为负时不给分位()
    {
        var peValues = new List<decimal?> { -3m };
        peValues.AddRange(Enumerable.Repeat<decimal?>(10m, 100));

        var dto = StockValuationSources.Build("600519", "贵州茅台", Series(peValues.ToArray()));

        Assert.Null(dto.PePct5y);
        Assert.Equal(-3m, dto.PeTtm);
    }

    /// <summary>有效样本不足 60 个交易日（次新股）不给分位：三个月的「分位」只是噪声。</summary>
    [Fact]
    public void 样本不足六十个交易日不给分位()
    {
        var peValues = new List<decimal?> { 10m };
        peValues.AddRange(Enumerable.Repeat<decimal?>(10m, 49));

        var dto = StockValuationSources.Build("600519", "贵州茅台", Series(peValues.ToArray()));

        Assert.Null(dto.PePct5y);
        Assert.Equal(50, dto.Samples5y);
    }

    /// <summary>5 年窗口按「最新交易日往前 5 年」切：边界当天算进来，前一天不算。</summary>
    [Fact]
    public void 五年窗口边界按最新交易日往前推()
    {
        var points = new List<StockValuationSources.Point>
        {
            new(Latest, 10m, 1m, 1m),
            new(Latest.AddYears(-5), 10m, 1m, 1m),          // 正好 5 年前：算进来
            new(Latest.AddYears(-5).AddDays(-1), 10m, 1m, 1m) // 5 年零 1 天：不参与
        };

        var dto = StockValuationSources.Build("600519", "贵州茅台", points);

        Assert.Equal(2, dto.Samples5y);
        Assert.Equal(Latest.AddYears(-5), dto.WindowStart);
        Assert.Equal(1, dto.Samples3y);
    }

    /// <summary>中位数偶数个取中间两个的均值，奇数个取正中间。</summary>
    [Fact]
    public void 中位数按有效样本取中()
    {
        Assert.Equal(25m, StockValuationSources.Median(new decimal?[] { 10m, 20m, 30m, 40m }));
        Assert.Equal(20m, StockValuationSources.Median(new decimal?[] { 10m, 20m, 100m }));
        Assert.Null(StockValuationSources.Median(new decimal?[] { -1m, null }));
    }

    /// <summary>空序列：给出错误文案而不是「值全 0」的 DTO。</summary>
    [Fact]
    public void 空序列给出错误说明()
    {
        var dto = StockValuationSources.Build("600519", null, Array.Empty<StockValuationSources.Point>());

        Assert.False(dto.HasData);
        Assert.Equal("没有估值数据", dto.Error);
    }

    /// <summary>取数地址要带报表名与代码过滤（报表名是外部契约，改了等于接口失效）。</summary>
    [Fact]
    public void 取数地址带报表名与代码过滤()
    {
        var url = StockValuationSources.BuildUrl("600036");

        Assert.Contains("reportName=RPT_VALUEANALYSIS_DET", url);
        Assert.Contains("SECURITY_CODE", url);
        Assert.Contains("600036", url);
        Assert.Contains("sortTypes=-1", url);
        Assert.Contains($"pageSize={StockValuationSources.PageSize}", url);
    }

    /// <summary>代码规整：去重保序、只认 6 位、带后缀的取前 6 位、超过上限截断。</summary>
    [Fact]
    public void 代码规整去重保序并截断()
    {
        var codes = StockValuationSources.NormalizeCodes(
            new[] { "600036", "600036", "600519.SH", "abc", "12345", " 000001 " }, 10);

        Assert.Equal(new[] { "600036", "600519", "000001" }, codes);
        Assert.Equal(2, StockValuationSources.NormalizeCodes(new[] { "600036", "600519", "000001" }, 2).Count);
    }

    /// <summary>不以数字开头的代码不做猜测式修正（宁可报「不支持」，也不要拉错一只票的估值）。</summary>
    [Fact]
    public void 非数字开头的代码不规整()
    {
        Assert.Equal("600519", StockValuationSources.NormalizeCode("600519.SH"));
        Assert.Null(StockValuationSources.NormalizeCode("sh600519"));
        Assert.Null(StockValuationSources.NormalizeCode(""));
        Assert.Null(StockValuationSources.NormalizeCode(null));
    }
}
