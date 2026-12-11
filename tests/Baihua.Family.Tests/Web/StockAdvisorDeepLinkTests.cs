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

    /// <summary>
    /// 逐日回放的种子（完整版）：命中「可信度分布 / 20 日有值 + 基准 / high 档有值 / 漂移核对 / 日内表（超阈值 + 三档质量）/ 备注」。
    /// </summary>
    private static StockTradeReplayDto SeededReplay() => new()
    {
        GeneratedAt = new DateTime(2026, 12, 10, 15, 0, 0),
        Days = 60,
        Threshold = 0.40m,
        DayCount = 42,
        SampleCount = 128,
        CodeCount = 9,
        DriftChecked = 30,
        DriftMismatch = 3,
        QualityCounts = new Dictionary<string, int> { ["high"] = 64, ["medium"] = 40, ["low"] = 24 },
        HighSampleCount = 64,
        HighFlaggedCount = 11,
        HighAvgForward20Pct = -2.35m,
        HighBaselineAvgForward20Pct = 0.80m,
        FlaggedCount = 22,
        Measured20 = 18,
        AvgForward20Pct = -1.85m,
        BaselineAvgForward20Pct = 0.65m,
        Measured20Short = 0,
        RecentDays = new List<StockReplayDayDto>
        {
            new() { Date = new DateTime(2026, 12, 10), HoldingsCount = 5, MarketValue = 268000m,
                    WeightBaseFromSnapshot = true, WeightBase = "snapshot", Quality = "low",
                    TopCode = "600036", TopWeight = 0.52m },
            new() { Date = new DateTime(2026, 12, 9), HoldingsCount = 5, MarketValue = 265400m,
                    WeightBaseFromSnapshot = true, WeightBase = "snapshot", Quality = "medium",
                    TopCode = "000001", TopWeight = 0.38m },
            new() { Date = new DateTime(2026, 12, 8), HoldingsCount = 4, MarketValue = 259800m,
                    WeightBaseFromSnapshot = false, WeightBase = "cashMissing", Quality = "high",
                    TopCode = "600900", TopWeight = 0.31m },
        },
        Notes = new List<string> { "2 天缺现金快照，权重分母只含持仓市值", "起点股数为负的代码已剔除：000651" }
    };

    /// <summary>
    /// 逐日回放的种子（无 20 日样本版）：命中「20 日 —（无走满 20 日样本）+ 短窗折算」
    /// 与「high 档有样本但 20 日为空」两条分支——这两条最容易把 null 当 0 显示。
    /// </summary>
    private static StockTradeReplayDto SeededReplayShortWindow() => new()
    {
        GeneratedAt = new DateTime(2026, 12, 10, 15, 0, 0),
        Days = 20,
        Threshold = 0.40m,
        DayCount = 12,
        SampleCount = 36,
        CodeCount = 4,
        QualityCounts = new Dictionary<string, int> { ["high"] = 12, ["medium"] = 20, ["low"] = 4 },
        HighSampleCount = 12,
        HighFlaggedCount = 5,
        HighAvgForward20Pct = null,
        HighBaselineAvgForward20Pct = null,
        FlaggedCount = 9,
        Measured20 = 0,
        AvgForward20Pct = null,
        BaselineAvgForward20Pct = null,
        Measured20Short = 6,
        AvgForward20ShortPct = -1.12m,
        AvgShortWindowDays = 8.5m,
        RecentDays = new List<StockReplayDayDto>
        {
            new() { Date = new DateTime(2026, 12, 10), HoldingsCount = 3, MarketValue = 96000m,
                    WeightBaseFromSnapshot = true, WeightBase = "snapshot", Quality = "medium",
                    TopCode = "600036", TopWeight = 0.36m },
        },
        Notes = new List<string> { "回放窗口不足 20 个交易日，20 日一栏只能给短窗折算" }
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
        api.Setup(a => a.GetStockValuationsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockValuationResponse());
        api.Setup(a => a.GetStockBackupsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockBackupListDto());
        api.Setup(a => a.GetStockTradeReplayAsync(It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SeededReplay());
        api.Setup(a => a.GetStockFeesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockFeeSettings());

        api.Setup(a => a.GetStockAllocationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockAllocationPolicyDto
            {
                HasPolicy = false, TermYears = 3m, MaxDrawdownPct = 20m,
                StockTargetPct = 50m, BondTargetPct = 40m, CashTargetPct = 10m, Risk = "steady"
            });
        api.Setup(a => a.GetStockRuleReviewAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockRuleReviewDto());
        api.Setup(a => a.GetStockAiReviewAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockAiReviewDto());
        api.Setup(a => a.GetStockBacktestAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockBacktestResultDto());
        api.Setup(a => a.GetStockShadowPortfolioAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockShadowPortfolioDto());
        api.Setup(a => a.GetStockShadowTradesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<StockShadowTradeDto>());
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

    /// <summary>
    /// 备份面板的种子：两份备份 + 「同盘」提示。同盘这一支要用警示色（text-warning-emphasis），
    /// 空列表种子渲染不到它，只能靠换种子覆盖（规矩 13）。目录故意给 Linux 路径，
    /// 顺带钉住「路径是原样输出、不做分隔符替换」。
    /// </summary>
    private static StockBackupListDto SeededBackups() => new()
    {
        Directory = "/var/lib/baihua/backups",
        Keep = 30,
        Enabled = true,
        Files = new List<StockBackupFileDto>
        {
            new()
            {
                FileName = "baihua-20261210-090000.db.gz",
                Bytes = 1_847_296,
                CreatedAt = new DateTime(2026, 12, 10, 9, 0, 0)
            },
            new()
            {
                FileName = "baihua-20261209-090000.db.gz",
                Bytes = 1_842_112,
                CreatedAt = new DateTime(2026, 12, 9, 9, 0, 0)
            }
        },
        Layout = new StockStorageLayoutDto
        {
            DatabasePath = "/var/lib/baihua/baihua.db",
            BackupDirectory = "/var/lib/baihua/backups",
            SameVolume = "same",
            Hint = "备份和库在同一块盘（/var/lib）：防得住误删，防不住盘坏，建议再往外部盘存一份"
        }
    };

    /// <summary>
    /// 费率面板的种子：A 股万 2.5 / 最低 5 元 / 过户 0.001% / 印花税 0.05% / 摊薄阈值 1 万，
    /// 分板块用默认（ETF 免印花税、可转债万 0.5 无门槛、港股通 0.1% 印花税）。
    /// 与 DTO 默认值一致——这里显式写出来，是为了让快照里那几个小数有过改变更时能被拦住。
    /// </summary>
    private static StockFeeSettings SeededFees() => new()
    {
        CommissionRate = 0.00025m,
        MinCommission = 5m,
        TransferFeeRate = 0.00001m,
        StampDutyRate = 0.0005m,
        MinTicketValue = 10000m,
        Fund = new StockFeeBoardSettings { CommissionRate = 0.00025m, MinCommission = 5m, TransferFeeRate = 0m, StampDutyRate = 0m },
        Bond = new StockFeeBoardSettings { CommissionRate = 0.00005m, MinCommission = 0.1m, TransferFeeRate = 0m, StampDutyRate = 0m },
        HkConnect = new StockFeeBoardSettings { CommissionRate = 0.00025m, MinCommission = 5m, TransferFeeRate = 0.000077m, StampDutyRate = 0.001m }
    };

    private static int CountOf(string html, string needle)
    {
        var n = 0;
        for (var i = html.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = html.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static async Task<string> RenderAsync(string uri, Action<Mock<webui::Baihua.Web.Services.IApiService>>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        var api = CreateApi();
        configure?.Invoke(api);
        services.AddSingleton(api.Object);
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
    [InlineData("replay", "StockAdvisor-deeplink-replay.html")]
    public Task 深链展开面板渲染快照不变(string panel, string snapshotFile)
        => AssertSnapshotAsync(snapshotFile, $"http://localhost/stock-advisor?open={panel}");

    /// <summary>
    /// 估值分位面板（后补的第 18 个面板）：空持仓时只展开面板、显示空态，不去打外部接口。
    /// 有数据时的渲染由 StockValuationPanelRenderTests 直接给种子盖（深链拿不到持仓种子时更省事）。
    /// </summary>
    [Fact]
    public async Task 深链展开估值面板时空态可见()
    {
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=valuation"));
        Assert.Equal(1, CountOf(html, PanelClass));
        Assert.Contains("id=\"stock-valuation-panel\"", html);
        Assert.Contains("还没有持仓", html);
        // 说明文案在空态下也要在：它解释「分位」是什么，不能只在有数据时才出现
        Assert.Contains("相对它自己过去几年", html);
    }

    /// <summary>
    /// 策略回测面板（后补的第 20 个）：空数据时只展开面板、显示空态提示。
    /// 有数据时的规则证据表由 StockBacktestEngineTests 纯函数层盖（引擎 13 条用例），
    /// 深链快照只需钉住面板展开 + 空态文案。
    /// </summary>
    [Fact]
    public async Task 深链展开回测面板时空态可见()
    {
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=backtest"));
        Assert.Equal(1, CountOf(html, PanelClass));
        Assert.Contains("暂无回测数据", html);
    }

    /// <summary>
    /// 影子模拟盘面板（后补的第 21 个）：空持仓时只展开面板、显示空态提示。
    /// 交易录入表单的交互状态静态渲染覆盖不到，靠真实页面点（规矩 3）。
    /// </summary>
    [Fact]
    public async Task 深链展开影子盘面板时空态可见()
    {
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=shadow"));
        Assert.Equal(1, CountOf(html, PanelClass));
        Assert.Contains("还没有虚拟持仓", html);
    }

    /// <summary>
    /// 配置比例面板（第 19 个，后补）：深链只能覆盖空账本这一条——
    /// 静态渲染里持仓是空的，所以面板展开、目标比例在、但偏离提示要说「先录持仓」。
    /// 有市值时「目标 / 实际 / 该怎么做」三列的渲染由 StockAllocationPanelRenderTests 直接给种子盖。
    /// </summary>
    [Fact]
    public async Task 深链展开配置面板时空账本提示可见()
    {
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=allocation"));

        Assert.Equal(1, CountOf(html, PanelClass));
        Assert.Contains("id=\"stock-allocation-panel\"", html);
        Assert.Contains("稳健", html);
        Assert.Contains("先录一笔持仓或现金", html);
        // 三个目标比例都在：50%（股票）/ 40%（债券）/ 10%（现金）
        Assert.Contains("50%", html);
        Assert.Contains("40%", html);
    }

    /// <summary>
    /// 备份面板（A1 第六个切出的组件）的锚点：拆之前是页面里的 @if (_showBackup) 内联块，
    /// 静态渲染点不到「备份恢复」入口，深链才让它可测。这里钉住三件容易切丢的东西：
    /// 导出按钮（id 被探针与手工都引用）、导出范围下拉、恢复模式两个按钮。
    /// </summary>
    [Fact]
    public async Task 深链展开备份面板时导出与恢复控件都在()
    {
        var html = await RenderAsync("http://localhost/stock-advisor?open=backup");
        Assert.Equal(1, CountOf(html, PanelClass));
        Assert.Contains("id=\"stock-export-btn\"", html);
        Assert.Contains("id=\"stock-export-scope\"", html);
        Assert.Contains("整本替换", html);
        Assert.Contains("合并补缺", html);
    }

    /// <summary>
    /// 备份面板快照：种子带两份备份 + 「同盘」提示。
    /// 同盘是「有备份就安全」的常见误解所在，颜色降级成 text-warning-emphasis 那一步别被改掉。
    /// </summary>
    [Fact]
    public Task 备份面板渲染快照不变()
        => AssertSnapshotAsync(
            "StockAdvisor-deeplink-backup.html",
            "http://localhost/stock-advisor?open=backup",
            api => api.Setup(a => a.GetStockBackupsAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(SeededBackups()));

    /// <summary>
    /// 逐日回放的第二个快照：换成「无 20 日样本 + 短窗折算」的种子。
    /// 这条专门钉住「null 不能渲染成 0.00%」——只有换种子才覆盖得到，默认种子走的是有值分支。
    /// </summary>
    [Fact]
    public Task 逐日回放无20日样本时渲染快照不变()
        => AssertSnapshotAsync(
            "StockAdvisor-deeplink-replay-short.html",
            "http://localhost/stock-advisor?open=replay",
            api => api.Setup(a => a.GetStockTradeReplayAsync(
                    It.IsAny<int>(), It.IsAny<decimal>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SeededReplayShortWindow()));

    /// <summary>
    /// 费率面板（A1 第七个）的锚点：14 个数字输入 + 保存/重置 + 两行示例费用。
    /// 这面板全是双向绑定，快照只能证明「初值渲染对」；绑定是否可用要在真实页面点（见交接文档规矩 3）。
    /// </summary>
    [Fact]
    public async Task 深链展开费率面板时输入框与保存按钮都在()
    {
        var html = await RenderAsync("http://localhost/stock-advisor?open=fees");
        Assert.Equal(1, CountOf(html, PanelClass));
        Assert.Equal(14, CountOf(html, "type=\"number\""));
        Assert.Contains("分板块覆盖", html);
        Assert.Contains("示例（买 1 万元）", html);
    }

    /// <summary>费率面板快照：种子给一套真实费率（万 2.5 / 最低 5 元 / 港股通印花税 0.1%），钉住数值格式化。</summary>
    [Fact]
    public Task 费率面板渲染快照不变()
        => AssertSnapshotAsync(
            "StockAdvisor-deeplink-fees.html",
            "http://localhost/stock-advisor?open=fees",
            api => api.Setup(a => a.GetStockFeesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(SeededFees()));

    /// <summary>
    /// 成交明细导入面板（A1 第八个）的锚点：文本框 + 账户输入（id 被探针引用）+ 「先看差异 / 记成流水」两个按钮。
    /// 这块原来在 @if (_showTradeImport) 里，静态渲染点不到入口按钮，只有深链能验；
    /// 另配一条「不传 open 就不渲染」的反向断言，防止把面板写成常显。
    /// </summary>
    [Fact]
    public async Task 深链展开成交明细导入面板时表单控件都在()
    {
        // 要归一化再比：@L[...] 的输出被 HtmlEncoder 编成了 &#x..;，而标记里的中文字面量是原样输出的；
        // 不归一化的话「记成流水」这类本地化按钮文案永远匹配不到（整本替换那种字面量反而能匹配）。
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=tradeimport"));
        Assert.Contains("id=\"tradeImportAccount\"", html);
        Assert.Contains("记成流水", html);
        Assert.Contains("先看差异", html);

        var closed = Normalize(await RenderAsync("http://localhost/stock-advisor"));
        Assert.DoesNotContain("id=\"tradeImportAccount\"", closed);
    }

    /// <summary>
    /// 成交明细导入面板快照：空表单（文本框 + 账户 + 两按钮 + 提示）。
    /// 「记入/跳过/拒绝」三枚徽章是点击后才有的内部状态，静态渲染覆盖不到——那部分靠真实页面点（规矩 3）。
    /// </summary>
    [Fact]
    public Task 成交明细导入面板渲染快照不变()
        => AssertSnapshotAsync(
            "StockAdvisor-deeplink-tradeimport.html",
            "http://localhost/stock-advisor?open=tradeimport");

    /// <summary>
    /// 粘贴导入面板（A1 第九个）的锚点：文本框 + 账户输入 + 「覆盖所选账户」勾选框 + 两个按钮。
    /// 这块比第八个多两处纠缠（覆盖导入要先弹确认框、导入干净后自己收起面板），
    /// 确认框跟着搬进了组件，收起的 bool 仍归页面 → 走 OnClose 回传。
    /// </summary>
    [Fact]
    public async Task 深链展开粘贴导入面板时表单控件都在()
    {
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=import"));
        Assert.Contains("id=\"importAccount\"", html);
        Assert.Contains("id=\"importReplace\"", html);
        Assert.Contains("解析并导入", html);
        Assert.Contains("按导入结果覆盖所选账户的持仓", html);

        var closed = Normalize(await RenderAsync("http://localhost/stock-advisor"));
        Assert.DoesNotContain("id=\"importReplace\"", closed);
    }

    /// <summary>粘贴导入面板快照：空表单（提示 + 文本框 + 账户 + 勾选框 + 两按钮）。</summary>
    [Fact]
    public Task 粘贴导入面板渲染快照不变()
        => AssertSnapshotAsync(
            "StockAdvisor-deeplink-import.html",
            "http://localhost/stock-advisor?open=import");

    /// <summary>
    /// 现金面板（A1 第十个）的锚点：账户输入 + 可用现金输入 + 保存 + 已记现金的删除叉。
    /// 这块搬成组件后最脆的是「保存成功提示」——提示现在活在组件里，父组件一开 loading 门
    /// 就会连组件一起销毁重建（费率面板踩过的旧账），所以回调必须静默刷新。
    /// 快照只能证明初值渲染对，提示与清除要在真实页面点（规矩 3）。
    /// </summary>
    [Fact]
    public async Task 深链展开现金面板时输入与保存按钮都在()
    {
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=cash"));
        Assert.Equal(1, CountOf(html, PanelClass));
        Assert.Contains("id=\"stock-cash-panel\"", html);
        Assert.Contains("可用现金（元）", html);
        Assert.DoesNotContain("id=\"stock-capital-panel\"", html);

        var closed = Normalize(await RenderAsync("http://localhost/stock-advisor"));
        Assert.DoesNotContain("id=\"stock-cash-panel\"", closed);
    }

    /// <summary>现金面板快照：两档已记现金（有账户名 / 空账户名走「默认」文案），钉住 N0 千分位与删除叉。</summary>
    [Fact]
    public Task 现金面板渲染快照不变()
        => AssertSnapshotAsync(
            "StockAdvisor-deeplink-cash.html",
            "http://localhost/stock-advisor?open=cash",
            api => api.Setup(a => a.GetStockPortfolioAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(SeededWithCash()));

    /// <summary>
    /// 出入金面板（A1 第十一个）的锚点：两类表单（记一笔 / 账户间调拨）+ 下方流水表。
    /// 拆这里之前先定的一件事是「分页状态归谁」——`_capFlows` 在页面上只被这一块引用过，
    /// 没有「别的面板也要看第几页」的约束，所以页码、每页条数、翻页请求全留在组件内，不必往上提。
    /// </summary>
    [Fact]
    public async Task 深链展开出入金面板时调拨与表单都在()
    {
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=capital"));
        Assert.Equal(1, CountOf(html, PanelClass));
        Assert.Contains("id=\"stock-capital-panel\"", html);
        Assert.Contains("账户间调拨（内部转账，不改本金）", html);
        // 账户 / 转出 / 转入 三个输入框挂同一个 datalist（datalist 本身在页面里，跨组件照样生效）
        Assert.Equal(3, CountOf(html, "list=\"stockAccounts\""));
        Assert.DoesNotContain("id=\"stock-cash-panel\"", html);
    }

    /// <summary>
    /// 出入金面板快照：四条流水（含调拨的调入/调出、空备注）+ 命中 24 条（分页露出上/下一页，「上一页」在首页禁用）。
    /// 净入金只算 deposit − withdraw，调拨不计入——这条口径钉在快照里。
    /// </summary>
    [Fact]
    public Task 出入金面板渲染快照不变()
        => AssertSnapshotAsync(
            "StockAdvisor-deeplink-capital.html",
            "http://localhost/stock-advisor?open=capital",
            api => api.Setup(a => a.GetStockCapitalFlowsAsync(
                    It.IsAny<StockCapitalFlowQuery?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SeededCapitalFlows()));

    /// <summary>现金种子：一笔带账户名、一笔空账户名（后者应显示「默认」而非空白）。</summary>
    private static StockPortfolioResponse SeededWithCash() => new()
    {
        Cashes = new List<StockCashDto>
        {
            new() { Account = "华泰", Cash = 12345.67m },
            new() { Account = "", Cash = 2000m },
        }
    };

    /// <summary>出入金种子：入 5 万 / 出 3 千 / 一进一出各 8 千（调拨不计净入金），Total 24 让分页按钮露出来。</summary>
    private static StockCapitalFlowPageDto SeededCapitalFlows() => new()
    {
        Items = new List<StockCapitalFlowDto>
        {
            new() { Id = 12, Account = "华泰", Type = "deposit", Amount = 50000m, FlowDate = new DateTime(2026, 12, 8), Note = "年终奖" },
            new() { Id = 11, Account = "招行", Type = "transfer_in", Amount = 8000m, FlowDate = new DateTime(2026, 12, 5), Note = "" },
            new() { Id = 10, Account = "华泰", Type = "transfer_out", Amount = 8000m, FlowDate = new DateTime(2026, 12, 5), Note = "" },
            new() { Id = 9, Account = "华泰", Type = "withdraw", Amount = 3000m, FlowDate = new DateTime(2026, 11, 20), Note = "" },
        },
        Total = 24,
        Page = 1,
        PageSize = 10,
        DepositAmount = 50000m,
        WithdrawAmount = 3000m
    };

    /// <summary>
    /// 净值面板（A1 第十二个）的锚点：记快照按钮 + 补录两个按钮 + 快照表。
    /// 拆这块时把「快照序列」和「折线算法」一起搬进组件——判据仍是 grep 页面里有没有别处引用，
    /// 两者都只在块内被读，所以一个参数都没往上提（同 StockCapitalPanel 的分页状态）。
    /// </summary>
    [Fact]
    public async Task 深链展开净值面板时快照与补录控件都在()
    {
        var html = Normalize(await RenderAsync("http://localhost/stock-advisor?open=nav"));
        Assert.Equal(1, CountOf(html, PanelClass));
        Assert.Contains("id=\"stock-nav-panel\"", html);
        Assert.Contains("补录历史：", html);
        Assert.Contains("确认补录", html);
        Assert.DoesNotContain("id=\"stock-cash-panel\"", html);

        var closed = Normalize(await RenderAsync("http://localhost/stock-advisor"));
        Assert.DoesNotContain("id=\"stock-nav-panel\"", closed);
    }

    /// <summary>
    /// 净值面板快照：三个快照点 → 3 点折线（两条 polyline）+ 表里三行（收益率按 总资产−本金 算，
    /// 亏损行走 text-success、盈利行走 text-danger，即 A 股「红涨绿跌」口径）。空序列那种一支都覆盖不到。
    /// </summary>
    [Fact]
    public Task 净值面板渲染快照不变()
        => AssertSnapshotAsync(
            "StockAdvisor-deeplink-nav.html",
            "http://localhost/stock-advisor?open=nav",
            api => api.Setup(a => a.GetStockSnapshotsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(SeededSnapshots()));

    /// <summary>快照种子：先亏后赚再小赚，让两条折线都要倾斜、且颜色分支各走一遍。</summary>
    private static StockSnapshotSeriesDto SeededSnapshots() => new()
    {
        Points = new List<StockSnapshotDto>
        {
            new() { Date = new DateTime(2026, 12, 8), MarketValue = 96000m, Cash = 4000m,
                    Equity = 100000m, Principal = 105000m, RealProfit = -5000m, RealReturnPct = -4.76m },
            new() { Date = new DateTime(2026, 12, 9), MarketValue = 108000m, Cash = 4000m,
                    Equity = 112000m, Principal = 105000m, RealProfit = 7000m, RealReturnPct = 6.67m },
            new() { Date = new DateTime(2026, 12, 10), MarketValue = 111500m, Cash = 3200m,
                    Equity = 114700m, Principal = 105000m, RealProfit = 9700m, RealReturnPct = 9.24m },
        },
        FirstDate = new DateTime(2026, 12, 8),
        LastDate = new DateTime(2026, 12, 10)
    };

    private async Task AssertSnapshotAsync(string fileName, string uri,
        Action<Mock<webui::Baihua.Web.Services.IApiService>>? configure = null)
    {
        var html = Normalize(await RenderAsync(uri, configure));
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
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "services", "BaiHua.slnx")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "tests", "Baihua.Family.Tests", "Web", "Snapshots", fileName);
    }
}
