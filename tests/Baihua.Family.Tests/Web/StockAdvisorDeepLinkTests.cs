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
using Moq;
using Xunit;

namespace Baihua.Family.Tests.Web;

/// <summary>
/// B1 深链入口测试：?open=diag,recon 时页面初始化就展开对应门控面板。
///
/// 深链让原本「静态渲染点不到按钮」的弹层变得可测——这是选 D 方案的核心收益。
/// 这里用 HtmlRenderer + 带 query 的 NavigationManager 渲染整页，断言面板确实展开。
/// 注意：这些面板的原始 markup 没改，所以原 StockAdvisor-seeded 快照不受影响。
/// </summary>
public class StockAdvisorDeepLinkTests
{
    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);
    }

    /// <summary>允许带 query 的 NavigationManager，用来模拟 /stock-advisor?open=xxx。</summary>
    private sealed class QueryNavigationManager : NavigationManager
    {
        public QueryNavigationManager(string uri) => Initialize(uri, uri);
        protected override void NavigateToCore(string uri, bool forceLoad) { }
    }

    /// <summary>
    /// Loose Mock + 给所有「面板展开时会调」的 API 配空 DTO，避免 Moq 默认给 null 导致子组件 NRE。
    /// 这些 API 的入参/返回都是值对象，空 DTO 足以让面板走「空态」分支。
    /// </summary>
    private static Mock<webui::Baihua.Web.Services.IApiService> CreateApi()
    {
        var api = new Mock<webui::Baihua.Web.Services.IApiService>(MockBehavior.Loose);
        api.Setup(a => a.GetStockPortfolioAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new StockPortfolioResponse());
        api.Setup(a => a.GetStockAccountsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<string>());
        api.Setup(a => a.GetStockCapitalFlowsAsync(It.IsAny<StockCapitalFlowQuery?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockCapitalFlowPageDto());
        api.Setup(a => a.GetStockIndustriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<string>());
        api.Setup(a => a.GetStockRecommendationsAsync(
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockRecommendationResponse());
        api.Setup(a => a.GetStockSnapshotsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockSnapshotSeriesDto());
        api.Setup(a => a.GetStockPerformanceAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockPerformanceDto());
        api.Setup(a => a.GetStockRuleTuningAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockRuleTuningDto());
        api.Setup(a => a.GetStockDiagnosticsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockDiagnosticsDto());
        api.Setup(a => a.GetStockReconciliationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockReconciliationDto());
        api.Setup(a => a.GetStockPnlAttributionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockPnlAttributionDto());
        api.Setup(a => a.GetStockBackupsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockBackupListDto());
        api.Setup(a => a.GetStockTradeReplayAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockTradeReplayDto());
        api.Setup(a => a.GetStockFeesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockFeeSettings());
        api.Setup(a => a.GetStockRuleReviewAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockRuleReviewDto());
        api.Setup(a => a.GetStockAiReviewAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockAiReviewDto());
        api.Setup(a => a.GetStockTradesAsync(It.IsAny<StockTradeQuery?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockTradePageDto());
        return api;
    }

    /// <summary>门控面板的统一根 class；用出现次数断言「展开了几个」，不依赖资源文件文案。</summary>
    private const string PanelClass = "p-2 bg-light rounded mt-2";

    private static int CountOf(string html, string needle)
    {
        var n = 0;
        for (var i = html.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = html.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static async Task<string> RenderAsync(string uri)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        services.AddSingleton(CreateApi().Object);
        services.AddSingleton<IJSRuntime>(new NoopJsRuntime());
        services.AddSingleton<NavigationManager>(new QueryNavigationManager(uri));

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<webui::Baihua.Web.Components.Stock.StockAdvisorPage>();
            return output.ToHtmlString();
        });
    }

    /// <summary>无 ?open 时所有门控面板都不渲染（深链不影响默认行为）。</summary>
    [Fact]
    public async Task 无open参数时门控面板都不展开()
    {
        var html = await RenderAsync("http://localhost/stock-advisor");
        Assert.Equal(0, CountOf(html, PanelClass));
    }

    /// <summary>单个 key：perf 面板被展开（走 TogglePerfPanel，带数据加载）。</summary>
    [Fact]
    public async Task open等于perf时期末收益面板展开()
    {
        var html = await RenderAsync("http://localhost/stock-advisor?open=perf");
        // 恰好展开一个面板（perf）；其余门控面板保持关闭
        Assert.Equal(1, CountOf(html, PanelClass));
    }

    /// <summary>多个 key（逗号分隔）：perf + tuning 一起展开，未列出的 nav 不展开。</summary>
    [Fact]
    public async Task 多个key逗号分隔时对应面板都展开()
    {
        var html = await RenderAsync("http://localhost/stock-advisor?open=perf,tuning");
        // perf + tuning 两个面板展开，nav 没请求
        Assert.Equal(2, CountOf(html, PanelClass));
    }

    /// <summary>URL 编码 + 重复 key：解码后只展开一次（Toggle 取反两次会关掉，必须去重）。</summary>
    [Fact]
    public async Task 重复key只展开一次()
    {
        var html = await RenderAsync("http://localhost/stock-advisor?open=perf,perf");
        // 去重后仍只展开一次；若没去重，Toggle 取反两次会把面板关掉 → 0
        Assert.Equal(1, CountOf(html, PanelClass));
    }

    /// <summary>非法 key 静默忽略，页面其余部分照常渲染。</summary>
    [Fact]
    public async Task 非法key被忽略且页面正常()
    {
        var html = await RenderAsync("http://localhost/stock-advisor?open=nonexistent_panel");
        Assert.False(string.IsNullOrWhiteSpace(html));
        Assert.Contains("sa-page", html);
        Assert.Equal(0, CountOf(html, PanelClass));
    }

    /// <summary>非 open 的 query 参数不误触发。</summary>
    [Fact]
    public async Task 非open的query参数不触发展开()
    {
        var html = await RenderAsync("http://localhost/stock-advisor?foo=perf&bar=diag");
        Assert.Equal(0, CountOf(html, PanelClass));
    }

    /// <summary>
    /// 快照锁：深链展开 perf 面板后的整页 markup 钉住。
    /// 这是 B1「深链让面板可测」的实物证据——以后改这个面板的 markup 会被这道闸拦下。
    /// </summary>
    [Fact]
    public async Task 深链展开perf面板渲染快照不变()
    {
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=perf"));
        var path = SnapshotPath("StockAdvisor-deeplink-perf.html");

        if (Environment.GetEnvironmentVariable("BAIHUA_REFRESH_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, html);
            return;
        }

        Assert.True(File.Exists(path), $"快照文件缺失：{path}（用 BAIHUA_REFRESH_SNAPSHOTS=1 生成）");
        var expected = Normalize(File.ReadAllText(path));
        if (expected != html)
        {
            var i = 0;
            while (i < expected.Length && i < html.Length && expected[i] == html[i]) i++;
            var from = Math.Max(0, i - 160);
            Assert.Fail(
                $"渲染结果与快照不一致（首个差异在第 {i} 字符）。\n" +
                $"快照：…{Snippet(expected, from)}…\n" +
                $"实际：…{Snippet(html, from)}…\n" +
                "确认是有意改动就用 BAIHUA_REFRESH_SNAPSHOTS=1 重新生成。");
        }
    }

    private static string Snippet(string s, int from)
        => s[from..Math.Min(s.Length, from + 320)].ReplaceLineEndings(" ");

    /// <summary>与 StockAdvisorRenderTests 同口径：抹掉缩进行空白、插值中文的 HTML 实体、渲染时刻。</summary>
    private static string Normalize(string html)
    {
        var flat = string.Join("\n", html.ReplaceLineEndings("\n").Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0));
        flat = Regex.Replace(flat, @">(?:\s*\n\s*|\s{2,})<", "><");
        flat = WebUtility.HtmlDecode(flat);
        flat = Regex.Replace(flat, @"\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}", "<ts>");
        flat = Regex.Replace(flat, @"\b\d{1,2}:\d{2}:\d{2}\b", "<time>");
        return Regex.Replace(flat, @"\b\d{4}-\d{2}-\d{2}\b", "<date>");
    }

    private static string SnapshotPath(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "services", "Baihua.slnx")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "tests", "Baihua.Family.Tests", "Web", "Snapshots", fileName);
    }
}
