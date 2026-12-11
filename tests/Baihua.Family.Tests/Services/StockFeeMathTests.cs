using Baihua.Contracts.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 费用口径分板块：ETF/LOF 免印花税与过户费、可转债免印花税且佣金更低、港股通印花税双向。
/// 板块按代码段识别，识别不出就沿用 A 股主板那套。
/// </summary>
public class StockFeeMathTests
{
    private static readonly StockFeeSettings Default = new();

    [Theory]
    [InlineData("600036", StockBoard.AShare)]
    [InlineData("688981", StockBoard.AShare)]
    [InlineData("300750", StockBoard.AShare)]
    [InlineData("430047", StockBoard.AShare)]
    [InlineData("900901", StockBoard.AShare)]
    [InlineData("510300", StockBoard.Fund)]
    [InlineData("588000", StockBoard.Fund)]
    [InlineData("501018", StockBoard.Fund)]
    [InlineData("508056", StockBoard.Fund)]
    [InlineData("159915", StockBoard.Fund)]
    [InlineData("161725", StockBoard.Fund)]
    [InlineData("113050", StockBoard.ConvertibleBond)]
    [InlineData("123456", StockBoard.ConvertibleBond)]
    [InlineData("00700", StockBoard.HkConnect)]
    [InlineData("00700.HK", StockBoard.HkConnect)]
    [InlineData("", StockBoard.AShare)]
    public void BoardOf_ClassifiesByCodeSegment(string code, StockBoard expected)
        => Assert.Equal(expected, StockFeeMath.BoardOf(code));

    [Fact]
    public void AShare_KeepsStampDutyOnSellOnly()
    {
        Assert.Equal(5.1m, StockFeeMath.BuyFee(Default, 10000m, "600036"));   // 5 佣金 + 0.1 过户
        Assert.Equal(10.1m, StockFeeMath.SellFee(Default, 10000m, "600036")); // + 5 印花税
    }

    [Fact]
    public void Fund_WaivesStampDutyAndTransferFee()
    {
        Assert.Equal(5m, StockFeeMath.BuyFee(Default, 10000m, "510300"));
        // 卖出也不收印花税与过户费——这是 ETF 与股票最大的差别
        Assert.Equal(5m, StockFeeMath.SellFee(Default, 10000m, "510300"));
    }

    [Fact]
    public void ConvertibleBond_UsesLowerCommissionAndNoStamp()
    {
        // 万 0.5 → 0.5 元，最低 0.1 元不生效
        Assert.Equal(0.5m, StockFeeMath.BuyFee(Default, 10000m, "113050"));
        Assert.Equal(0.5m, StockFeeMath.SellFee(Default, 10000m, "113050"));
        // 小单走最低佣金 0.1，而不是股票的 5 元
        Assert.Equal(0.1m, StockFeeMath.BuyFee(Default, 1000m, "113050"));
    }

    [Fact]
    public void HkConnect_ChargesStampBothWays()
    {
        // 佣金 5 + 其他费率 0.77 + 印花税 10（买入也收）
        Assert.Equal(15.77m, StockFeeMath.BuyFee(Default, 10000m, "00700"));
        Assert.Equal(15.77m, StockFeeMath.SellFee(Default, 10000m, "00700"));
    }

    [Fact]
    public void BoardOverridesRespectCustomSettings()
    {
        var f = new StockFeeSettings
        {
            Fund = new StockFeeBoardSettings { CommissionRate = 0.0001m, MinCommission = 0m, TransferFeeRate = 0m, StampDutyRate = 0m }
        };
        Assert.Equal(1m, StockFeeMath.BuyFee(f, 10000m, "510300"));   // 免 5 券商：万 1
        Assert.Equal(1m, StockFeeMath.SellFee(f, 10000m, "510300"));
    }

    [Fact]
    public void MissingBoardOverride_FallsBackToMainRate()
    {
        var f = new StockFeeSettings { Fund = null!, Bond = null!, HkConnect = null! };
        Assert.Equal(5.1m, StockFeeMath.BuyFee(f, 10000m, "510300"));
        Assert.Equal(10.1m, StockFeeMath.SellFee(f, 10000m, "510300"));
    }

    [Fact]
    public void WithoutCode_BehavesLikeAShare()
    {
        Assert.Equal(StockFeeMath.BuyFee(Default, 10000m, "600036"), StockFeeMath.BuyFee(Default, 10000m));
        Assert.Equal(StockFeeMath.SellFee(Default, 10000m, "600036"), StockFeeMath.SellFee(Default, 10000m));
    }

    [Fact]
    public void BoardName_IsReadable()
    {
        Assert.Equal("ETF/LOF", StockFeeMath.BoardName("510300"));
        Assert.Equal("可转债", StockFeeMath.BoardName("113050"));
        Assert.Equal("港股通", StockFeeMath.BoardName("00700"));
        Assert.Equal("A 股", StockFeeMath.BoardName("600036"));
    }
}
