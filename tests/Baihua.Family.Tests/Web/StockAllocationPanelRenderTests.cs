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
/// 配置比例面板的独立渲染。
///
/// 深链（?open=allocation）只能覆盖「空账本」那一条路：静态渲染里持仓是空的，
/// 算不出任何偏离。这张面板真正要证明的是「目标 / 实际 / 该怎么做」三列怎么落到界面上，
/// 所以直接给市值与现金种子渲染组件。
/// </summary>
public class StockAllocationPanelRenderTests
{
    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);
    }

    private const string Panel = "id=\"stock-allocation-panel\"";

    /// <summary>3 年 / 20% 回撤 → 50/40/10，稳健。</summary>
    private static StockAllocationPolicyDto Policy(bool hasPolicy = true) => new()
    {
        HasPolicy = hasPolicy,
        Principal = 100000m,
        TermYears = 3m,
        MaxDrawdownPct = 20m,
        StockTargetPct = 50m,
        BondTargetPct = 40m,
        CashTargetPct = 10m,
        Risk = "steady",
        Manual = false,
        Notes = new List<string>
        {
            $"投资年限 3 年 → 股票上限 60%",
            $"可承受回撤 20% ÷ 股票极端回撤 40% → 股票最多 50.0%"
        }
    };

    /// <summary>股票 78%、现金 22%（目标 50/10）：两档都超配，金额按总资产 10 万算。</summary>
    [Fact]
    public async Task 超配时给出目标实际与要调的金额()
    {
        var html = await RenderAsync(true, 78000m, 22000m, Policy());

        Assert.Contains(Panel, html);
        Assert.Contains("稳健", html);
        Assert.Contains("50%", html);
        Assert.Contains("40%", html);
        Assert.Contains("10%", html);

        // 股票 78% - 50% = 28pct × 10 万 = 28,000（千分位随测试进程文化，用同一格式算期望值）
        Assert.Contains(28000m.ToString("N0"), html);
        Assert.Contains("超配", html);
        // 现金是「超配」但动作要反过来：现金多 → 拿去补股票
        Assert.Contains("现金偏多", html);
        Assert.Contains(12000m.ToString("N0"), html);
    }

    /// <summary>债券在账本之外：只给目标金额，不给实际占比，也不给「该卖多少」。</summary>
    [Fact]
    public async Task 债券只给目标金额并说明账本外()
    {
        var html = await RenderAsync(true, 78000m, 22000m, Policy());

        Assert.Contains("账本外", html);
        Assert.Contains(40000m.ToString("N0"), html);
    }

    /// <summary>本金与总资产的差 = 盈亏，已经赚钱时要显示正数。</summary>
    [Fact]
    public async Task 显示本金与总资产的差()
    {
        var html = await RenderAsync(true, 78000m, 22000m, Policy());
        Assert.Contains("本金与当前总资产的差", html);
    }

    /// <summary>没有政策时显示的是草稿：不能让用户以为「系统已经替他决定了」。</summary>
    [Fact]
    public async Task 未保存过政策时说明这是草稿()
    {
        var draft = Policy(hasPolicy: false);
        draft.Principal = 0m;
        draft.Notes = new List<string> { "还没填过政策，下面是按「3 年 / 可忍 20% 回撤」算的草稿" };

        var html = await RenderAsync(true, 78000m, 22000m, draft);

        Assert.Contains("草稿", html);
        Assert.DoesNotContain("本金与当前总资产的差", html);
    }

    /// <summary>账本里市值和现金都为 0 时算不出偏离，只提示去录数据，不能显示 0% 冒充结论。</summary>
    [Fact]
    public async Task 账本为空时提示先录持仓()
    {
        var html = await RenderAsync(true, 0m, 0m, Policy());

        Assert.Contains("先录一笔持仓或现金", html);
    }

    /// <summary>收起时不渲染也不请求：面板收起还偷偷读库是白跑一趟。</summary>
    [Fact]
    public async Task 面板收起时不渲染也不请求()
    {
        var api = new Mock<webui::Baihua.Web.Services.IApiService>(MockBehavior.Loose);
        api.Setup(a => a.GetStockAllocationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Policy());

        var html = await RenderAsync(false, 0m, 0m, Policy(), api);

        Assert.DoesNotContain(Panel, html);
        api.Verify(a => a.GetStockAllocationAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Task<string> RenderAsync(bool visible, decimal stockValue, decimal cashValue, StockAllocationPolicyDto policy)
        => RenderAsync(visible, stockValue, cashValue, policy, null);

    private static async Task<string> RenderAsync(bool visible, decimal stockValue, decimal cashValue,
        StockAllocationPolicyDto policy, Mock<webui::Baihua.Web.Services.IApiService>? api)
    {
        api ??= new Mock<webui::Baihua.Web.Services.IApiService>(MockBehavior.Loose);
        api.Setup(a => a.GetStockAllocationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(policy);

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
            ["StockValue"] = stockValue,
            ["CashValue"] = cashValue
        });

        var raw = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<
                webui::Baihua.Web.Components.Stock.StockAllocationPanel>(parameters);
            return output.ToHtmlString();
        });
        return WebUtility.HtmlDecode(raw);
    }
}
