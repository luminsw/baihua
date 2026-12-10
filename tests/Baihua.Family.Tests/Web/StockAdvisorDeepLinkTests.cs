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
    /// <summary>
    /// 对账面板的种子：三条覆盖三种分支——ok 行（绿徽标、无差异）、
    /// shares 差异行（黄徽标 + 股数差值 + 成本总额差值）、no_ledger 行（LedgerCostPrice 为 null，成本口径整段不渲染）。
    /// </summary>
    private static StockReconciliationDto SeededRecon() => new()
    {
        GeneratedAt = new DateTime(2026, 12, 10, 15, 0, 0),
        CheckedCount = 3,
        DiffCount = 2,
        Summary = "2 处需要核对，其余一致",
        Items = new List<StockReconciliationItemDto>
        {
            new()
            {
                Account = "默认",
                Code = "600036",
                Name = "招商银行",
                HoldingShares = 1000,
                LedgerShares = 1000,
                HoldingCostPrice = 35.20m,
                LedgerCostPrice = 35.20m,
                HoldingCostValue = 35200m,
                LedgerCostValue = 35200m,
                Status = "ok"
            },
            new()
            {
                Account = "融资户",
                Code = "000001",
                Name = "平安银行",
                HoldingShares = 2000,
                LedgerShares = 1800,
                ShareDiff = 200,
                HoldingCostPrice = 11.10m,
                LedgerCostPrice = 11.05m,
                HoldingCostValue = 22200m,
                LedgerCostValue = 19890m,
                CostValueDiff = 2310m,
                Status = "shares",
                Note = "有 200 股没有买入流水，可能是手工改过台账"
            },
            new()
            {
                Account = "",
                Code = "600900",
                Name = "长江电力",
                HoldingShares = 500,
                LedgerShares = 0,
                ShareDiff = 500,
                HoldingCostPrice = 27.30m,
                HoldingCostValue = 13650m,
                Status = "no_ledger",
                Note = "这笔持仓完全没有流水，无法重放成本"
            }
        }
    };

    /// <summary>
    /// 归因面板的种子：两行——默认账户（Account 为空，要渲染成「默认账户」）与融资户；
    /// 第二行 Variance 大于 1（要带 text-danger）且有 Note（要多渲染一行说明）。
    /// </summary>
    private static StockPnlAttributionDto SeededPnl() => new()
    {
        GeneratedAt = new DateTime(2026, 12, 10, 15, 0, 0),
        Unrealized = 8600m,
        Realized = 3200m,
        Dividend = 640m,
        TotalPnl = 12440m,
        Principal = 200000m,
        RealProfit = 12750m,
        Variance = 310m,
        Summary = "差额 310 元，疑似分红未记账",
        Items = new List<StockPnlAttributionItemDto>
        {
            new()
            {
                Account = "",
                Unrealized = 5200m,
                Realized = 1800m,
                Dividend = 640m,
                TotalPnl = 7640m,
                Principal = 120000m,
                RealProfit = 7640m,
                Variance = 0m
            },
            new()
            {
                Account = "融资户",
                Unrealized = 3400m,
                Realized = 1400m,
                Dividend = 0m,
                TotalPnl = 4800m,
                Principal = 80000m,
                RealProfit = 5110m,
                Variance = 310m,
                Note = "有两笔费用没进流水"
            }
        }
    };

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
            .ReturnsAsync(SeededTuning());
        api.Setup(a => a.GetStockDiagnosticsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockDiagnosticsDto());
        api.Setup(a => a.GetStockReconciliationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(SeededRecon());
        api.Setup(a => a.GetStockPnlAttributionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(SeededPnl());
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

    /// <summary>一条阈值的种子：覆盖「5 日/20 日样本不足显示 —」「超额为空显示 —」「high 档缺失」三种分支。</summary>
    private static StockThresholdCandidateDto SeedCandidate(
        decimal threshold, int flagged, int measured, int measured5,
        decimal avg5, decimal avg20, decimal downRate20, decimal? edge20,
        StockThresholdCandidateDto? highOnly = null) => new()
    {
        Threshold = threshold,
        FlaggedCount = flagged,
        Measured = measured,
        Measured5 = measured5,
        AvgForward5Pct = avg5,
        AvgForward20Pct = avg20,
        DownRate20 = downRate20,
        Edge20Pct = edge20,
        HighOnly = highOnly
    };

    /// <summary>
    /// 调参面板的种子数据：两条规则（百分比口径 + minholdings 计数值口径），
    /// 候选里既有当前生效值（要高亮 table-warning），也有 Measured==0（要显示「—」而不是 0.00%）。
    /// </summary>
    private static StockRuleTuningDto SeededTuning() => new()
    {
        Days = 60,
        SignalCount = 120,
        Source = "holdings",
        SampleCount = 120,
        SnapshotDateCount = 12,
        CodeCount = 8,
        QualityCounts = new Dictionary<string, int> { ["high"] = 40, ["medium"] = 50, ["low"] = 30 },
        Notes = new List<string> { "样本偏少，仅作方向参考", "high 档只覆盖快照日有明细的持仓" },
        Groups = new List<StockRuleTuningGroupDto>
        {
            new()
            {
                Rule = "concentration",
                Label = "集中度上限",
                CurrentValue = 0.4m,
                Baseline = SeedCandidate(-1m, 120, 100, 120, 0.42m, 1.35m, 0.45m, null,
                    SeedCandidate(-1m, 40, 35, 40, 0m, 2.10m, 0m, null)),
                Candidates = new List<StockThresholdCandidateDto>
                {
                    // 当前生效值：应带 table-warning + 「当前」徽标
                    SeedCandidate(0.4m, 90, 78, 90, -0.35m, -1.10m, 0.58m, -1.75m,
                        SeedCandidate(0.4m, 30, 26, 30, 0m, -0.40m, 0m, 1.20m)),
                    // 20 日样本为 0：三列都应显示「—」，不能显示 0.00%
                    SeedCandidate(0.3m, 60, 0, 55, -1.20m, 0m, 0m, null),
                }
            },
            new()
            {
                Rule = "minholdings",
                Label = "最小持仓数",
                CurrentValue = 3m,
                Baseline = SeedCandidate(-1m, 80, 70, 80, 0.11m, 0.90m, 0.41m, null),
                Candidates = new List<StockThresholdCandidateDto>
                {
                    SeedCandidate(3m, 80, 70, 80, 0.11m, 0.90m, 0.41m, 0.05m),
                    SeedCandidate(5m, 55, 48, 55, 0.20m, 1.40m, 0.36m, 0.55m),
                }
            }
        }
    };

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

    /// <summary>
    /// 逗号被整体编码成 %2C 时也要拆开。
    /// 真实页面就长这样：AuthenticationMiddleware 用 cli-token 换 cookie 时会重新转义 query，
    /// 于是浏览器地址栏成了 ?open=recon%2Cpnl，先拆后解的写法会把它当成一个非法 key → 一个面板都不展开。
    /// </summary>
    [Fact]
    public async Task 编码后的逗号仍能拆分多个key()
    {
        var html = await RenderAsync("http://localhost/stock-advisor?open=recon%2Cpnl");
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
    /// 快照锁：深链展开某个面板后的整页 markup 钉住。
    /// 这是 B1「深链让面板可测」的实物证据——以后改这个面板的 markup 会被这道闸拦下；
    /// 同时它也是「把内联块搬成组件」的验收手段：搬家不该改变渲染，快照应原样通过（别重生成）。
    /// </summary>
    [Theory]
    [InlineData("perf", "StockAdvisor-deeplink-perf.html")]
    [InlineData("tuning", "StockAdvisor-deeplink-tuning.html")]
    [InlineData("recon", "StockAdvisor-deeplink-recon.html")]
    [InlineData("pnl", "StockAdvisor-deeplink-pnl.html")]
    public Task 深链展开面板渲染快照不变(string panel, string snapshotFile)
        => AssertSnapshotAsync(snapshotFile, $"http://localhost/stock-advisor?open={panel}");

    private async Task AssertSnapshotAsync(string fileName, string uri)
    {
        var html = Normalize(await RenderAsync(uri));
        var path = SnapshotPath(fileName);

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
