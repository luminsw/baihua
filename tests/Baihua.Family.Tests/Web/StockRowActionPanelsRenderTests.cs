extern alias webui;

using System.Net;
using System.Text.RegularExpressions;

using Baihua.Contracts.Stock;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;

namespace Baihua.Family.Tests.Web;

/// <summary>
/// 持仓表格行内三个面板（卖出 / 分红 / 送股配股）的独立渲染测试。
///
/// 这三个面板不是「功能开关」，而是「翻开哪一行」，没有深链可走，整页静态渲染也点不到行内按钮，
/// 所以深链快照里永远看不到它们。但它们都带一段初始化逻辑（按建议股数、实时价兜底到成本价、
/// 表头显示当前股数与成本价），这部分能直接给种子持仓渲染出来钉住。
///
/// 断言锚在 markup 文案与属性上；提交后的提示走父组件回调，静态渲染点不到，留给真实页面验证（规矩 3）。
/// </summary>
public class StockRowActionPanelsRenderTests
{
    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);
    }

    private const string SellPanel = "id=\"stock-sell-panel\"";
    private const string DividendPanel = "id=\"stock-dividend-panel\"";
    private const string BonusPanel = "id=\"stock-bonus-panel\"";

    /// <summary>
    /// 有建议卖出股数、有实时行情的持仓：卖出数量预填建议值（300，不是整笔 1000），
    /// 成交价预填实时价，数量输入框的 max 卡在持仓股数上。
    /// </summary>
    [Fact]
    public async Task 卖出面板按建议股数与实时价预填()
        => await AssertSellAsync(
            new StockHoldingDto
            {
                Id = 7, Code = "600036", Name = "招商银行", Account = "华泰",
                Shares = 1000m, CostPrice = 35.20m, Price = 33.50m, HasQuote = true,
                SuggestSellShares = 300m
            },
            sharesValue: "300", priceValue: "33.50");

    /// <summary>没有建议值（未触发减仓规则）时整笔预填；取不到实时行情时成交价回落到成本价。</summary>
    [Fact]
    public async Task 卖出面板无建议值时整笔且无行情时回落到成本价()
        => await AssertSellAsync(
            new StockHoldingDto
            {
                Id = 8, Code = "000001", Name = "平安银行", Account = "",
                Shares = 2000m, CostPrice = 11.10m, Price = 0m, HasQuote = false,
                SuggestSellShares = 0m
            },
            sharesValue: "2000", priceValue: "11.10");

    /// <summary>
    /// 卖出数量 / 成交价两个输入框的预填值。价格用 decimal 的原样 ToString，
    /// 所以 33.50m 渲染成 33.5、11.10m 渲染成 11.10——按 decimal 的小数位断，别按两位小数断。
    /// </summary>
    private static async Task AssertSellAsync(StockHoldingDto holding, string sharesValue, string priceValue)
    {
        var html = await RenderAsync("StockSellPanel", holding);

        Assert.Contains(SellPanel, html);
        Assert.Contains("卖出登记", html);
        // 数量框：min=1、max=持仓股数、value=预填
        Assert.Matches(new Regex($"max=\"{holding.Shares}\"[^>]*value=\"{sharesValue}\""), html);
        Assert.Contains($"value=\"{sharesValue}\"", html);
        Assert.Contains($"value=\"{priceValue}\"", html);
        // 日期标签是「成交日期」（原来借用「建仓日」，卖出场景词不达意）
        Assert.Contains("成交日期", html);
        Assert.Contains("登记卖出", html);
        // 取消按钮把控制权交回父组件
        Assert.Contains("取消", html);
    }

    /// <summary>空账户名走「默认账户」文案，不留空白前缀（原内联块硬编码的是「默认」）。</summary>
    [Fact]
    public async Task 卖出面板空账户名显示默认账户()
    {
        var html = await RenderAsync("StockSellPanel", new StockHoldingDto
        {
            Id = 9, Code = "600519", Name = "贵州茅台", Account = "",
            Shares = 100m, CostPrice = 1500m, Price = 1520m, HasQuote = true
        });
        Assert.Contains("默认账户", html);
    }

    /// <summary>Holding 为 null 时组件不渲染任何节点（父组件虽然也用 @if 包了一层，组件自身要能扛住）。</summary>
    [Fact]
    public async Task 卖出面板无持仓时不渲染()
    {
        var html = await RenderAsync("StockSellPanel", null);
        Assert.DoesNotContain(SellPanel, html);
        Assert.DoesNotContain("卖出登记", html);
    }

    /// <summary>分红面板：到账金额 + 备注 + 记入按钮，锚点是「到账金额（元）」。</summary>
    [Fact]
    public async Task 分红面板渲染金额与备注()
    {
        var html = await RenderAsync("StockDividendPanel", new StockHoldingDto
        {
            Id = 10, Code = "600036", Name = "招商银行", Account = "华泰",
            Shares = 1000m, CostPrice = 35.20m
        });
        Assert.Contains(DividendPanel, html);
        Assert.Contains("记录分红", html);
        Assert.Contains("到账金额（元）", html);
        Assert.Contains("备注", html);
        Assert.Contains("记入", html);
    }

    /// <summary>
    /// 送股配股面板：表头带「当前 N 股 @@ 成本价」——Razor 里 @@ 是转义，
    /// 渲染出来是单个 @，这条断言顺手把转义写错（少写一个 @ 直接编译失败或渲染成 @@）钉住。
    /// </summary>
    [Fact]
    public async Task 送股面板表头带当前股数与成本价()
    {
        var html = await RenderAsync("StockBonusPanel", new StockHoldingDto
        {
            Id = 11, Code = "600036", Name = "招商银行", Account = "华泰",
            Shares = 1000m, CostPrice = 35.20m
        });
        Assert.Contains(BonusPanel, html);
        Assert.Contains("登记送股 / 配股", html);
        Assert.Contains("当前 1,000 股 @ 35.20", html);
        Assert.Contains("配股价（0=送股）", html);
        Assert.DoesNotContain("@@", html);
    }

    /// <summary>三个面板互不串台：渲染卖出面板时另外两个的锚点都不该出现。</summary>
    [Fact]
    public async Task 三个行内面板各自独立渲染()
    {
        var holding = new StockHoldingDto
        {
            Id = 12, Code = "600036", Name = "招商银行", Account = "华泰",
            Shares = 1000m, CostPrice = 35.20m, Price = 33.50m, HasQuote = true
        };
        var sell = await RenderAsync("StockSellPanel", holding);
        Assert.DoesNotContain(DividendPanel, sell);
        Assert.DoesNotContain(BonusPanel, sell);

        var div = await RenderAsync("StockDividendPanel", holding);
        Assert.DoesNotContain(SellPanel, div);

        var bonus = await RenderAsync("StockBonusPanel", holding);
        Assert.DoesNotContain(SellPanel, bonus);
    }

    /// <summary>
    /// 渲染单个行内面板组件。子组件要注入 IApiService 与 IStringLocalizer：
    /// 前者给一个不做任何断言的 Mock（本组测试不提交表单），后者靠 AddLocalization 拿到资源文件。
    /// </summary>
    private static async Task<string> RenderAsync(string component, StockHoldingDto? holding)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        services.AddSingleton(new Moq.Mock<webui::Baihua.Web.Services.IApiService>(Moq.MockBehavior.Loose).Object);
        services.AddSingleton<IJSRuntime>(new NoopJsRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Holding"] = holding
        });

        var raw = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = component switch
            {
                "StockSellPanel" => await renderer.RenderComponentAsync<
                    webui::Baihua.Web.Components.Stock.StockSellPanel>(parameters),
                "StockDividendPanel" => await renderer.RenderComponentAsync<
                    webui::Baihua.Web.Components.Stock.StockDividendPanel>(parameters),
                "StockBonusPanel" => await renderer.RenderComponentAsync<
                    webui::Baihua.Web.Components.Stock.StockBonusPanel>(parameters),
                _ => throw new ArgumentOutOfRangeException(nameof(component), component, "未知的行内面板组件")
            };
            return output.ToHtmlString();
        });

        // HtmlRenderer 会把 @L[...] 与插值里的中文编码成 &#x…;，解码后断言才好读
        return WebUtility.HtmlDecode(raw);
    }
}
