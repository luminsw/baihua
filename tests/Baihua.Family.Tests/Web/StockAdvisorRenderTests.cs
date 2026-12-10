extern alias webui;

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
/// StockAdvisor 页面（3238 行、83 个方法）的渲染冒烟测试。
///
/// 存在的理由：这一页的 markup 里大量 @if 分支，没有持仓/流水数据时永远不会渲染。
/// 之前想把它按卡片拆成组件，但拿不到「拆之前长什么样」的基准——只能确认「能编译」，
/// 无法确认「没改坏」。这个测试把最低限度的基准钉住：空数据下整页能渲染完成、
/// 不抛异常、关键区块存在。
///
/// 用框架自带的 HtmlRenderer，不引 bUnit：不加任何 NuGet 依赖。
/// 项目引用带 extern alias webui（见 csproj），避免和 Server 的顶层 Program 撞名。
/// </summary>
public class StockAdvisorRenderTests
{
    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);
    }

    private sealed class NoopNavigationManager : NavigationManager
    {
        public NoopNavigationManager() => Initialize("http://localhost/", "http://localhost/");

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
    }

    /// <summary>
    /// 空数据 API：OnInitializedAsync 里会调 portfolio / accounts / capital-flows / industries / recommendations，
    /// 其余接口按需触发，交给 Moq 的默认实现（Task 已完成）。
    /// </summary>
    private static Mock<webui::Baihua.Web.Services.IApiService> CreateApi()
    {
        var api = new Mock<webui::Baihua.Web.Services.IApiService>(MockBehavior.Loose);
        api.Setup(a => a.GetStockPortfolioAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockPortfolioResponse());
        api.Setup(a => a.GetStockAccountsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>());
        api.Setup(a => a.GetStockCapitalFlowsAsync(It.IsAny<StockCapitalFlowQuery?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockCapitalFlowPageDto());
        api.Setup(a => a.GetStockIndustriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>());
        api.Setup(a => a.GetStockRecommendationsAsync(
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockRecommendationResponse());
        return api;
    }

    private static async Task<string> RenderAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        services.AddSingleton(CreateApi().Object);
        services.AddSingleton<IJSRuntime>(new NoopJsRuntime());
        services.AddSingleton<NavigationManager>(new NoopNavigationManager());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            // 渲染的是页面正文组件，不是带 @rendermode 的 StockAdvisor 壳：
            // HtmlRenderer 不支持 InteractiveServerRenderMode，会直接抛 NotSupportedException。
            var output = await renderer.RenderComponentAsync<webui::Baihua.Web.Components.Stock.StockAdvisorPage>();
            return output.ToHtmlString();
        });
    }

    [Fact]
    public async Task 空数据下整页可以渲染且关键区块存在()
    {
        var html = await RenderAsync();

        Assert.False(string.IsNullOrWhiteSpace(html));
        // 页面根节点：<style> 的作用域锚点（见 KNOWN_ISSUES 2.2）
        Assert.Contains("class=\"sa-page\"", html);
        // 两张主卡片：我的持仓 + 分析条件
        Assert.Contains("card mb-4", html);
        // 分析条件的策略下拉确实渲染出来了，不是只渲了个空壳
        Assert.Contains("form-select", html);
        // 文末免责声明区块
        Assert.Contains("text-muted small mt-4", html);
    }
}