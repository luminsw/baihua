using Baihua.Modules.Family.Services.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// K 线多源兜底：东财 push2his 与腾讯 ifzq 的地址构造、符号映射、解析归一。
/// 关键是两个源的输出都要落在「日期,开盘,收盘,最高,最低,成交量」这套位置约定上，
/// 上层解析取 parts[0]=日期、parts[2]=收盘，换源不能改变收盘价的位置。
/// </summary>
public class StockKlineSourcesTests
{
    // 腾讯 qfqday 真实响应片段（sh600519，2026-12-04 起 4 根）
    private const string TencentJson = """
    {"code":0,"msg":"","data":{"sh600519":{"qfqday":[
      ["2026-12-04","1489.880","1513.000","1518.510","1472.800","57515.000"],
      ["2026-12-07","1510.000","1520.500","1525.000","1505.000","41000.000"]
    ]}}}
    """;

    [Theory]
    [InlineData("600519", "sh600519")]
    [InlineData("688981", "sh688981")]
    [InlineData("900901", "sh900901")]
    [InlineData("510300", "sh510300")]
    [InlineData("113050", "sh113050")]
    [InlineData("000001", "sz000001")]
    [InlineData("300750", "sz300750")]
    [InlineData("159915", "sz159915")]
    [InlineData("200011", "sz200011")]
    [InlineData("123456", "sz123456")]
    [InlineData("128001", "sz128001")]
    [InlineData("430047", "bj430047")]
    [InlineData("830799", "bj830799")]
    [InlineData("sh600519", "sh600519")]
    [InlineData("", "")]
    public void ToTencentSymbol_MapsBoardPrefix(string code, string expected)
        => Assert.Equal(expected, StockKlineSources.ToTencentSymbol(code));

    [Fact]
    public void ToTencentSymbol_ConvertibleBond_NotConfusedWithSzDefault()
    {
        // 11 开头是沪市可转债，12 开头是深市可转债；两者都从 1 开始，顺序错了就会串市场
        Assert.Equal("sh113050", StockKlineSources.ToTencentSymbol("113050"));
        Assert.Equal("sz123456", StockKlineSources.ToTencentSymbol("123456"));
    }

    [Fact]
    public void BuildEastmoneyUrl_KeepsSecidAndLmt()
    {
        var url = StockKlineSources.BuildEastmoneyUrl("1.600519", 90);
        Assert.Contains("secid=1.600519", url);
        Assert.Contains("lmt=90", url);
        Assert.Contains("klt=101", url);
        Assert.Contains("fqt=1", url);
    }

    [Fact]
    public void BuildTencentUrl_UsesQfqDayAndSymbol()
    {
        var url = StockKlineSources.BuildTencentUrl("510300", 60);
        Assert.Contains("param=sh510300,day,,,60,qfq", url);
    }

    [Fact]
    public void BuildTencentProxyUrl_SameParamAsPrimaryTencentHost()
    {
        // 第三路兜底必须和主腾讯源用同一套 param（同一份 qfqday），只是主机/路径不同，
        // 否则解析出来的列位置会对不上
        var primary = StockKlineSources.BuildTencentUrl("600036", 150);
        var proxy = StockKlineSources.BuildTencentProxyUrl("600036", 150);

        Assert.Contains("proxy.finance.qq.com/ifzqgtimg/appstock/app/newfqkline/get", proxy);
        Assert.Equal(primary[(primary.IndexOf("param=", StringComparison.Ordinal))..],
                     proxy[(proxy.IndexOf("param=", StringComparison.Ordinal))..]);
    }

    [Fact]
    public void ParseTencent_HandlesProxyHostResponse()
    {
        // proxy 主机返回的也是 {data:{symbol:{qfqday:[...]}}}，解析逻辑必须能直接复用
        const string proxyJson = """
        {"code":0,"msg":"","data":{"sh600036":{"qfqday":[
          ["2026-12-04","37.910","37.500","38.020","37.340","253311717"],
          ["2026-12-07","37.500","37.800","38.100","37.400","198000000"]
        ]}}}
        """;
        var rows = StockKlineSources.ParseTencent(proxyJson, "sh600036");

        Assert.NotNull(rows);
        Assert.Equal(2, rows!.Count);
        Assert.Equal(37.500m, decimal.Parse(rows[0].Split(',')[2])); // 第 3 列为收盘
        Assert.Equal(38.020m, decimal.Parse(rows[0].Split(',')[3])); // 第 4 列为最高
        Assert.Equal(37.340m, decimal.Parse(rows[0].Split(',')[4])); // 第 5 列为最低
    }

    [Fact]
    public void ParseTencent_PutsCloseAtThirdColumn()
    {
        var rows = StockKlineSources.ParseTencent(TencentJson, "sh600519");
        Assert.NotNull(rows);
        Assert.Equal(2, rows!.Count);

        // 上层解析契约：parts[0] 日期、parts[2] 收盘
        var parts = rows[0].Split(',');
        Assert.Equal("2026-12-04", parts[0]);
        Assert.Equal(1513.000m, decimal.Parse(parts[2]));
        Assert.True(DateTime.TryParse(parts[0], out var d) && d.Date == new DateTime(2026, 12, 4));
    }

    [Fact]
    public void ParseTencent_FallsBackToUnadjustedDayNode()
    {
        const string json = """
        {"code":0,"data":{"sz000001":{"day":[
          ["2026-12-04","12.090","12.190","12.200","12.050","900000.000"]
        ]}}}
        """;
        var rows = StockKlineSources.ParseTencent(json, "sz000001");
        Assert.NotNull(rows);
        Assert.Single(rows!);
        Assert.Equal(12.190m, decimal.Parse(rows[0].Split(',')[2]));
    }

    [Fact]
    public void ParseTencent_UnknownSymbolOrEmptyKlines_ReturnsNull()
    {
        Assert.Null(StockKlineSources.ParseTencent(TencentJson, "sh000000"));
        Assert.Null(StockKlineSources.ParseTencent("""{"code":0,"data":{"bj430047":{"qfqday":[]}}}""", "bj430047"));
        Assert.Null(StockKlineSources.ParseTencent("""{"code":0,"data":{}}""", "sh600519"));
        Assert.Null(StockKlineSources.ParseTencent("not json", "sh600519"));
        Assert.Null(StockKlineSources.ParseTencent(TencentJson, ""));
    }

    [Fact]
    public void ParseEastmoney_ReadsKlinesArray()
    {
        const string json = """
        {"rc":0,"data":{"code":"600519","klines":[
          "2026-12-04,1489.88,1513.00,1518.51,1472.80,57515",
          "2026-12-07,1510.00,1520.50,1525.00,1505.00,41000"
        ]}}
        """;
        var rows = StockKlineSources.ParseEastmoney(json);
        Assert.NotNull(rows);
        Assert.Equal(2, rows!.Count);
        Assert.Equal(1513.00m, decimal.Parse(rows[0].Split(',')[2]));
    }

    [Fact]
    public void ParseEastmoney_EmptyOrBroken_ReturnsNull()
    {
        Assert.Null(StockKlineSources.ParseEastmoney("""{"rc":0,"data":null}"""));
        Assert.Null(StockKlineSources.ParseEastmoney("""{"rc":0,"data":{"klines":[]}}"""));
        Assert.Null(StockKlineSources.ParseEastmoney("oops"));
        Assert.Null(StockKlineSources.ParseEastmoney(""));
    }
}
