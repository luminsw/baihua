using Baihua.Modules.Family.Services.Stock;
using System.Globalization;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 腾讯行情备源解析：字段位置是硬编码的（1 名称 / 3 现价 / 32 涨跌 / 37 成交额万元 /
/// 38 换手 / 39 PE / 45 总市值亿 / 46 PB），错一位就会把 PE 当成换手率喂给模型，
/// 所以这里按真实响应结构逐字段断言。
/// </summary>
public class StockQuoteSourcesTests
{
    private static string Inv(decimal v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>按腾讯真实响应的字段顺序拼一行（未用到的位置留空，与线上一致）</summary>
    private static string Line(string code, string name, decimal price, decimal changePct,
        decimal amountWan, decimal turnover, decimal pe, decimal totalMvYi, decimal pb, string prefix = "sh")
    {
        var f = new string[50];
        Array.Fill(f, "");
        f[0] = "1";
        f[1] = name;
        f[2] = code;
        f[3] = Inv(price);
        f[4] = Inv(price - 1);          // 昨收
        f[5] = Inv(price);              // 今开
        f[30] = "20261209131133";       // 时间
        f[31] = Inv(changePct * price / 100m); // 涨跌额（解析不用）
        f[32] = Inv(changePct);
        f[33] = Inv(price + 0.1m);
        f[34] = Inv(price - 0.1m);
        f[37] = Inv(amountWan);
        f[38] = Inv(turnover);
        f[39] = Inv(pe);
        f[44] = Inv(totalMvYi * 0.8m);  // 流通市值
        f[45] = Inv(totalMvYi);
        f[46] = Inv(pb);
        return $"v_{prefix}{code}=\"{string.Join('~', f)}\";";
    }

    [Fact]
    public void ParseTencent_MapsEveryFieldByPosition()
    {
        // 招商银行 2026-12-09 真实响应摘录：42.73 / +1.09% / 成交额 300296 万 / 换手 0.34 / PE 7.05 / 市值 10776.44 亿 / PB 0.91
        var text = Line("600036", "招商银行", 42.73m, 1.09m, 300296m, 0.34m, 7.05m, 10776.44m, 0.91m);

        var quotes = StockQuoteSources.ParseTencent(text, namesUsable: true, industryOf: c => c == "600036" ? "银行" : "");

        var q = Assert.Single(quotes);
        Assert.Equal("600036", q.Code);
        Assert.Equal("招商银行", q.Name);
        Assert.Equal("银行", q.Industry);
        Assert.Equal(42.73m, q.Price);
        Assert.Equal(1.09m, q.ChangePercent);
        Assert.Equal(0.34m, q.TurnoverRate);
        Assert.Equal(7.05m, q.Pe);
        Assert.Equal(0.91m, q.Pb);
        Assert.Equal(10776.44m, q.MarketCapYi);
        Assert.True(q.HasData);
    }

    [Fact]
    public void ParseTencent_AmountIsWanYuanNotYuan()
    {
        // 成交额字段单位是万元：300296 万 = 30.0296 亿。若按东财口径（元/1e8）换算会小 1 万倍
        var text = Line("600036", "招商银行", 42.73m, 1.09m, 300296m, 0.34m, 7.05m, 10776.44m, 0.91m);

        var q = Assert.Single(StockQuoteSources.ParseTencent(text));

        Assert.Equal(30.0296m, q.AmountYi);
    }

    [Fact]
    public void ParseTencent_SuspendedIsNotTreatedAsQuote()
    {
        // 停牌：现价 0 → 不能算有行情，否则持仓会按 0 元估值、盈亏瞬间变成 -100%
        var text = Line("600036", "招商银行", 0m, 0m, 0m, 0m, 0m, 0m, 0m);

        Assert.Empty(StockQuoteSources.ParseTencent(text));
    }

    [Fact]
    public void ParseTencent_ShortBodyIsSkippedNotGuessed()
    {
        // 字段不足 47 个说明响应结构变了：跳过比按错位置取值更安全（错位会把市值写成 PB）
        var text = "v_sh600036=\"1~招商银行~600036~42.73~42.27\";";

        Assert.Empty(StockQuoteSources.ParseTencent(text));
    }

    [Fact]
    public void ParseTencent_NamesUnusable_KeepsNumbersAndDropsName()
    {
        // GBK 解码器不可用时：宁可不写名称（调用方沿用已有名称），也不要写乱码
        var text = Line("600036", "招商银行", 42.73m, 1.09m, 300296m, 0.34m, 7.05m, 10776.44m, 0.91m);

        var q = Assert.Single(StockQuoteSources.ParseTencent(text, namesUsable: false));

        Assert.Equal("", q.Name);
        Assert.Equal(42.73m, q.Price);
        Assert.Equal(7.05m, q.Pe);
    }

    [Fact]
    public void ParseTencent_MultipleEntriesAreAllParsed()
    {
        var text = Line("600036", "招商银行", 42.73m, 1.09m, 300296m, 0.34m, 7.05m, 10776.44m, 0.91m, "sh")
                   + "\n"
                   + Line("000001", "平安银行", 12.11m, -0.66m, 90000m, 0.51m, 5.20m, 2350m, 0.55m, "sz");

        var quotes = StockQuoteSources.ParseTencent(text);

        Assert.Equal(2, quotes.Count);
        Assert.Equal("000001", quotes[1].Code);
        Assert.Equal(-0.66m, quotes[1].ChangePercent);
    }

    [Fact]
    public void BuildTencentUrl_UsesExchangePrefix()
    {
        var url = StockQuoteSources.BuildTencentUrl(["600036", "000001", "300750"]);

        Assert.Equal("https://qt.gtimg.cn/q=sh600036,sz000001,sz300750", url);
    }

    [Fact]
    public void ParseTencent_EmptyInputReturnsEmpty()
    {
        Assert.Empty(StockQuoteSources.ParseTencent(null));
        Assert.Empty(StockQuoteSources.ParseTencent(""));
        Assert.Empty(StockQuoteSources.ParseTencent("not a quote"));
    }
}
