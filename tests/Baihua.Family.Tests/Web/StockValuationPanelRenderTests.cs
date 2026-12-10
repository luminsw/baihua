extern alias webui;

using System.Net;

using Baihua.Contracts.Stock;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using Xunit;

namespace Baihua.Family.Tests.Web;

/// <summary>
/// 估值分位面板的独立渲染。
///
/// 深链（?open=valuation）只能覆盖「空持仓」这一条路：静态渲染里持仓来自 mock 的空组合。
/// 而这面板真正要证明的是「算出来的分位怎么呈现」——分位条、五档徽标、亏损回退到 PB、
/// 单只失败不拖垮整表。这些都得给种子数据直接渲染组件才看得到（同 A2 / 行内三面板的手法）。
/// </summary>
public class StockValuationPanelRenderTests
{
    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);
    }

    private const string Panel = "id=\"stock-valuation-panel\"";

    private static List<StockHoldingDto> Holdings() => new()
    {
        new() { Id = 1, Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 35.20m },
        new() { Id = 2, Code = "600519", Name = "贵州茅台", Shares = 100m, CostPrice = 1500m }
    };

    private static StockValuationDto Cheap() => new()
    {
        Code = "600036", Name = "招商银行", TradeDate = new DateTime(2026, 12, 10),
        PeTtm = 7.006m, PbMrq = 0.906m, PsTtm = 3.052m,
        PePct5y = 12.3m, PbPct5y = 8.1m, PePct3y = 15.0m, PbPct3y = 9.0m,
        PeMedian5y = 8.2m, PbMedian5y = 1.05m, Samples5y = 1218, Samples3y = 730,
        WindowStart = new DateTime(2021, 12, 10)
    };

    private static StockValuationDto Expensive() => new()
    {
        Code = "600519", Name = "贵州茅台", TradeDate = new DateTime(2026, 12, 10),
        PeTtm = 23.21m, PbMrq = 7.03m, PsTtm = 10.93m,
        PePct5y = 91.2m, PbPct5y = 13.9m, PePct3y = 88.4m, PbPct3y = 12.0m,
        PeMedian5y = 30.5m, PbMedian5y = 9.4m, Samples5y = 1218, Samples3y = 730,
        WindowStart = new DateTime(2021, 12, 10)
    };

    /// <summary>亏损股：PE 为负，分位算不出来；档位回退到 PB 分位（30% → 偏低）。</summary>
    private static StockValuationDto Loss() => new()
    {
        Code = "600519", Name = "贵州茅台", TradeDate = new DateTime(2026, 12, 10),
        PeTtm = -12.5m, PbMrq = 1.42m, PsTtm = 0.98m,
        PePct5y = null, PbPct5y = 30.0m, PePct3y = null, PbPct3y = 28.0m,
        PbMedian5y = 2.10m, Samples5y = 900, Samples3y = 700,
        WindowStart = new DateTime(2021, 12, 10)
    };

    /// <summary>有持仓、两行数据都在：分位条宽度、五档徽标、数据日、窗口起点都要出来。</summary>
    [Fact]
    public async Task 估值面板按分位显示档位与数据日()
    {
        var html = await RenderAsync(true, Holdings(), new StockValuationResponse
        {
            Items = new List<StockValuationDto> { Cheap(), Expensive() },
            FetchedAt = new DateTime(2026, 12, 10, 15, 30, 0)
        });

        Assert.Contains(Panel, html);
        Assert.Contains("PE 5 年分位", html);
        Assert.Contains("PB 5 年分位", html);
        Assert.Contains("12.3%", html);
        Assert.Contains("91.2%", html);
        // 便宜 → 绿底；贵 → 红底（档位文案与配色都得对得上，不能两行同一个徽标）
        Assert.Contains("bg-success", html);
        Assert.Contains("bg-danger", html);
        Assert.Contains("便宜", html);
        Assert.Contains("贵", html);
        // 分位条宽度按 0 位小数走，和数据同源
        Assert.Contains("width:12%", html);
        // 数据日、取数时刻、窗口起点
        Assert.Contains("12-10", html);
        Assert.Contains("取数于", html);
        Assert.Contains("2021-12-10", html);
        // 3 年分位与中位数不占列宽，塞在 title 里
        Assert.Contains("3 年 15.0%", html);
        Assert.Contains("复制估值", html);
    }

    /// <summary>亏损股：PE 显示负数、分位显示「—」，档位退到 PB 分位 30% → 偏低。</summary>
    [Fact]
    public async Task 亏损股的PE分位显示破折号并退到PB定档()
    {
        var html = await RenderAsync(true, Holdings(), new StockValuationResponse
        {
            Items = new List<StockValuationDto> { Loss() },
            FetchedAt = new DateTime(2026, 12, 10, 15, 30, 0)
        });

        Assert.Contains("-12.50", html);
        Assert.Contains("偏低", html);
        // PE 分位那一格是「—」，不是 0%——0% 会被读成「史上最便宜」
        Assert.Contains("PE ≤ 0（亏损），分位不可比", html);
    }

    /// <summary>单只失败：那一行显示原因，其余行照常——不能整块变成错误页。</summary>
    [Fact]
    public async Task 单只失败只影响自己那一行()
    {
        var html = await RenderAsync(true, Holdings(), new StockValuationResponse
        {
            Items = new List<StockValuationDto>
            {
                Cheap(),
                new() { Code = "600519", Error = "返回数据为空" }
            },
            FetchedAt = new DateTime(2026, 12, 10, 15, 30, 0)
        });

        Assert.Contains("返回数据为空", html);
        Assert.Contains("12.3%", html);
        Assert.Contains("便宜", html);
    }

    /// <summary>没有持仓就不该打外部接口：面板显示空态，API 一次都不调。</summary>
    [Fact]
    public async Task 无持仓时显示空态且不请求()
    {
        var api = new Mock<webui::Baihua.Web.Services.IApiService>(MockBehavior.Loose);
        api.Setup(a => a.GetStockValuationsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockValuationResponse());

        var html = await RenderAsync(true, new List<StockHoldingDto>(), new StockValuationResponse(), api);

        Assert.Contains(Panel, html);
        Assert.Contains("还没有持仓", html);
        api.Verify(a => a.GetStockValuationsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>收起时不渲染，也不请求——面板收起还偷偷拉数据是白烧外部接口。</summary>
    [Fact]
    public async Task 面板收起时不渲染也不请求()
    {
        var api = new Mock<webui::Baihua.Web.Services.IApiService>(MockBehavior.Loose);
        api.Setup(a => a.GetStockValuationsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockValuationResponse());

        var html = await RenderAsync(false, Holdings(), new StockValuationResponse(), api);

        Assert.DoesNotContain(Panel, html);
        api.Verify(a => a.GetStockValuationsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static Task<string> RenderAsync(bool visible, List<StockHoldingDto> holdings, StockValuationResponse response)
        => RenderAsync(visible, holdings, response, null);

    private static async Task<string> RenderAsync(bool visible, List<StockHoldingDto> holdings,
        StockValuationResponse response, Mock<webui::Baihua.Web.Services.IApiService>? api)
    {
        api ??= new Mock<webui::Baihua.Web.Services.IApiService>(MockBehavior.Loose);
        api.Setup(a => a.GetStockValuationsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        services.AddSingleton(api.Object);
        services.AddSingleton<IJSRuntime>(new NoopJsRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Visible"] = visible,
            ["Holdings"] = holdings
        });

        var raw = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<
                webui::Baihua.Web.Components.Stock.StockValuationPanel>(parameters);
            return output.ToHtmlString();
        });
        return WebUtility.HtmlDecode(raw);
    }
}
