extern alias webui;

using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Baihua.Family.Tests.Web;

/// <summary>
/// 估值分档（「贵不贵」）的展示口径。
///
/// 阈值只有一处（StockUiText.ValuationBand），这组断言就是钉住那一条边界：
/// 同一只票在持仓表和估值面板必须同档，而 null（亏损 / 样本不足）不能落进「中性」——
/// 「算不出来」和「不贵不便宜」是两件事，混在一起用户会当成结论。
/// </summary>
public class StockUiTextValuationTests
{
    private static readonly IStringLocalizer<webui::Baihua.Web.Localization.SharedResources> L =
        new StringLocalizer<webui::Baihua.Web.Localization.SharedResources>(
            new ResourceManagerStringLocalizerFactory(
                Options.Create(new LocalizationOptions()), NullLoggerFactory.Instance));

    private static string? Band(decimal? pct) => webui::Baihua.Web.Components.Stock.StockUiText.ValuationBand(pct);

    private static string Label(decimal? pct) => webui::Baihua.Web.Components.Stock.StockUiText.ValuationBandLabel(L, pct);

    private static string BadgeClass(decimal? pct)
        => webui::Baihua.Web.Components.Stock.StockUiText.ValuationBandClass(pct);

    /// <summary>五档边界：≤20 便宜、≤40 偏低、≤60 中性、≤80 偏高、其余贵。</summary>
    [Fact]
    public void 分档边界按二十分位切()
    {
        Assert.Equal("cheap", Band(0m));
        Assert.Equal("cheap", Band(20m));
        Assert.Equal("low", Band(20.1m));
        Assert.Equal("low", Band(40m));
        Assert.Equal("fair", Band(40.1m));
        Assert.Equal("fair", Band(60m));
        Assert.Equal("high", Band(60.1m));
        Assert.Equal("high", Band(80m));
        Assert.Equal("expensive", Band(80.1m));
        Assert.Equal("expensive", Band(100m));
    }

    /// <summary>null 单独一档：没有分档码、文案是「—」、配色不是中性灰。</summary>
    [Fact]
    public void 没有分位时显示破折号而不是中性()
    {
        Assert.Null(Band(null));
        Assert.Equal("—", Label(null));
        Assert.Equal("bg-light text-muted", BadgeClass(null));
    }

    /// <summary>文案与配色都要能落到资源键上（cheap/expensive 不能是同一个词、同一个颜色）。</summary>
    [Fact]
    public void 分档文案与配色各自独立()
    {
        Assert.Equal("便宜", Label(10m));
        Assert.Equal("偏低", Label(30m));
        Assert.Equal("中性", Label(50m));
        Assert.Equal("偏高", Label(70m));
        Assert.Equal("贵", Label(90m));

        Assert.Equal("bg-success", BadgeClass(10m));
        Assert.Equal("bg-danger", BadgeClass(90m));
        Assert.NotEqual(BadgeClass(10m), BadgeClass(90m));
    }

    /// <summary>分位数字保留 1 位小数；null 是「—」不是「0.0%」。</summary>
    [Fact]
    public void 分位数字保留一位小数()
    {
        Assert.Equal("42.1%", webui::Baihua.Web.Components.Stock.StockUiText.Pct1(42.07m));
        Assert.Equal("0.0%", webui::Baihua.Web.Components.Stock.StockUiText.Pct1(0m));
        Assert.Equal("—", webui::Baihua.Web.Components.Stock.StockUiText.Pct1(null));
    }
}
