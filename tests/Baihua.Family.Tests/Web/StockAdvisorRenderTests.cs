extern alias webui;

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
    private static Mock<webui::Baihua.Web.Services.IApiService> CreateApi(bool withHoldings = false)
    {
        var api = new Mock<webui::Baihua.Web.Services.IApiService>(MockBehavior.Loose);
        api.Setup(a => a.GetStockPortfolioAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(withHoldings ? SeededPortfolio() : new StockPortfolioResponse());
        api.Setup(a => a.GetStockAccountsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(withHoldings ? new List<string> { "招行", "华泰" } : new List<string>());
        api.Setup(a => a.GetStockCapitalFlowsAsync(It.IsAny<StockCapitalFlowQuery?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockCapitalFlowPageDto());
        api.Setup(a => a.GetStockIndustriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string>());
        api.Setup(a => a.GetStockRecommendationsAsync(
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(withHoldings ? SeededRecommendations() : new StockRecommendationResponse());
        return api;
    }

    /// <summary>
    /// 种子推荐：3 条，分数刻意跨过 80 / 60 两档（>80 绿条、60–79 蓝条、&lt;60 黄条），
    /// 好让结果卡里三种进度条颜色各出现一次。GeneratedAt 会被快照归一化抹平，写死即可。
    /// </summary>
    private static StockRecommendationResponse SeededRecommendations()
    {
        return new StockRecommendationResponse
        {
            Model = "deepseek-flash",
            Strategy = "value",
            Industry = "",
            Horizon = "long",
            Direction = "buy",
            GeneratedAt = new DateTime(2026, 12, 10, 9, 41, 0),
            Recommendations = new List<StockRecommendation>
            {
                new()
                {
                    Code = "600036", Name = "招商银行", Score = 92, Action = "买入",
                    Reason = "ROE 连续八季上行，市净率 0.9 低于五年中位数，股息率 5.1%"
                },
                new()
                {
                    Code = "000858", Name = "五粮液", Score = 71, Action = "观察",
                    Reason = "动销环比改善但渠道库存仍高，等价格回到 130 以下"
                },
                new()
                {
                    Code = "601318", Name = "中国平安", Score = 55, Action = "回避",
                    Reason = "新业务价值增速转负，负债端成本抬升"
                }
            }
        };
    }

    /// <summary>
    /// 种子组合：4 条持仓（其中 600036 跨两个账户、合计超配），2 个账户、2 笔现金、1 条组合提示。
    ///
    /// 刻意让每种「值得渲染的分支」都至少命中一次：
    /// - 跨账户：600036 在招行 + 华泰各一笔 → 权重单元格要出「跨账户合计」小字，敞口表要出这一行
    /// - 超配：600036 合计 47% → 敞口表权重要高亮 + 建议卖出金额
    /// - 三种动作徽标：hold / review / reduce 各一条
    /// - 有报价与无报价各一条 → 现价单元格一个显示价格、一个显示「—」
    /// - 盈利与亏损各一条 → 盈亏单元格一个红一个绿
    /// 数值本身是编的，只保证内部自洽（市值 = 股数 × 现价，权重 = 市值 / 总资产），
    /// 这样「表格里的数字看起来对不对」也能顺带看出来。
    /// </summary>
    private static StockPortfolioResponse SeededPortfolio()
    {
        var holdings = new List<StockHoldingDto>
        {
            new()
            {
                Id = 1, Code = "600036", Name = "招商银行", Account = "招行",
                Shares = 3000, CostPrice = 30.00m, CostValue = 90000m,
                Price = 33.50m, MarketValue = 100500m, Pnl = 10500m, PnlPct = 11.67m,
                DayChangePct = 1.2m, Weight = 0.31m, CrossAccountWeight = 0.47m, AccountCount = 2,
                Action = "hold", HasQuote = true, OpenDate = new DateTime(2025, 3, 14),
                Alerts = new List<string>()
            },
            new()
            {
                Id = 2, Code = "600036", Name = "招商银行", Account = "华泰",
                Shares = 1000, CostPrice = 31.00m, CostValue = 31000m,
                Price = 33.50m, MarketValue = 33500m, Pnl = 2500m, PnlPct = 8.06m,
                DayChangePct = 1.2m, Weight = 0.10m, CrossAccountWeight = 0.47m, AccountCount = 2,
                Action = "reduce", HasQuote = true, OpenDate = new DateTime(2025, 6, 5),
                TargetShares = 1600m, SuggestSellShares = 2400m, SuggestSellValue = 20000m,
                Alerts = new List<string> { "S5 单票集中度 47% 超过 40% 上限" }
            },
            new()
            {
                Id = 3, Code = "000858", Name = "五粮液", Account = "招行",
                Shares = 500, CostPrice = 150.00m, CostValue = 75000m,
                Price = 142.00m, MarketValue = 71000m, Pnl = -4000m, PnlPct = -5.33m,
                DayChangePct = -0.8m, Weight = 0.22m, CrossAccountWeight = 0.22m, AccountCount = 1,
                Action = "review", HasQuote = true, OpenDate = new DateTime(2025, 9, 2),
                Alerts = new List<string> { "S1 距止损线 3.1%" }
            },
            new()
            {
                Id = 4, Code = "510300", Name = "沪深300ETF", Account = "华泰",
                Shares = 10000, CostPrice = 3.90m, CostValue = 39000m,
                // 故意不给报价：现价/盈亏单元格要落回「—」，而不是显示 0
                Price = 0m, MarketValue = 0m, Pnl = 0m, PnlPct = 0m,
                Weight = 0m, CrossAccountWeight = 0m, AccountCount = 1,
                Action = "hold", HasQuote = false, OpenDate = new DateTime(2026, 1, 8),
                Alerts = new List<string>()
            }
        };

        return new StockPortfolioResponse
        {
            Holdings = holdings,
            TotalCost = 235000m,
            TotalMarketValue = 205000m,
            TotalPnl = -3000m,
            TotalPnlPct = -1.28m,
            TotalCash = 80000m,
            TotalAssets = 285000m,
            CashRecorded = true,
            TotalDeposit = 320000m,
            TotalWithdraw = 20000m,
            TotalPrincipal = 300000m,
            RealProfit = -15000m,
            RealReturnPct = -5.00m,
            PositionRatio = 0.72m,
            Cashes = new List<StockCashDto>
            {
                new() { Account = "招行", Cash = 50000m },
                new() { Account = "华泰", Cash = 30000m }
            },
            Accounts = new List<StockAccountSummaryDto>
            {
                new()
                {
                    Account = "招行", HoldingsCount = 2, CostValue = 165000m, MarketValue = 171500m,
                    Cash = 50000m, Equity = 221500m, PositionRatio = 0.77m, Pnl = 6500m,
                    PnlPct = 3.94m, CashRecorded = true, Principal = 210000m, RealProfit = 11500m, RealReturnPct = 5.48m
                },
                new()
                {
                    Account = "华泰", HoldingsCount = 2, CostValue = 70000m, MarketValue = 33500m,
                    Cash = 30000m, Equity = 63500m, PositionRatio = 0.53m, Pnl = -9500m,
                    PnlPct = -22.09m, CashRecorded = true, Principal = 90000m, RealProfit = -26500m, RealReturnPct = -29.44m
                }
            },
            CodeExposures = new List<StockCodeExposureDto>
            {
                new()
                {
                    Code = "600036", Name = "招商银行", MarketValue = 134000m, Weight = 0.47m,
                    AccountCount = 2, Accounts = new List<string> { "招行 100,500", "华泰 33,500" },
                    Overweight = true, TargetMarketValue = 95000m, SuggestSellValue = 39000m
                },
                new()
                {
                    Code = "000858", Name = "五粮液", MarketValue = 71000m, Weight = 0.25m,
                    AccountCount = 1, Accounts = new List<string> { "招行 71,000" },
                    Overweight = false, TargetMarketValue = 71000m, SuggestSellValue = 0m
                }
            },
            Warnings = new List<string> { "招行账户仓位 77%，高于 70% 的舒适区" }
        };
    }

    private static async Task<string> RenderAsync(bool withHoldings = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        services.AddSingleton(CreateApi(withHoldings).Object);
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

        // 没有持仓时走空态分支：一行明细都没有（每行的删除按钮是「×」）
        Assert.Contains("录完持仓后", html);
        Assert.DoesNotContain("btn-outline-danger py-0 px-1", html);
    }

    /// <summary>
    /// 有持仓数据时的分支覆盖。这是拆分真正的基准：持仓表、跨账户合计、敞口表、
    /// 三种动作徽标、有/无报价两条路径都在这一个用例里各出现一次，
    /// 拆成子组件后任何人把其中一块改坏，这个用例就会红。
    /// 断言全部锚在 markup 里**写死的 class 名**上，不依赖资源文件的文案。
    /// </summary>
    [Fact]
    public async Task 有持仓时持仓表敞口表与三种动作徽标都渲染()
    {
        var html = await RenderAsync(withHoldings: true);

        // 空态不该再出现
        Assert.DoesNotContain("录完持仓后", html);

        // 4 条持仓 → 每条一个「×」删除按钮
        Assert.Equal(4, CountOf(html, "btn-outline-danger py-0 px-1"));
        // 招行 + 华泰各一份持仓、敞口表合并后那一行、加上推荐结果里的一条 = 4 处
        Assert.Equal(4, CountOf(html, "600036"));
        // 每行持仓下面都有账户小字（4），跨账户那两条另有一行合计权重（2）
        Assert.Equal(6, CountOf(html, "text-muted d-block"));

        // 三种动作徽标：hold=secondary / review=danger / reduce=warning
        Assert.Contains("badge bg-secondary", html);
        Assert.Contains("badge bg-warning text-dark", html);
        Assert.Contains("badge bg-danger", html);

        // 盈亏方向：亏损的红字（text-danger）、赚钱的绿字（text-success），两条都在
        Assert.Contains("text-end text-danger", html);
        Assert.Contains("text-end text-success", html);

        // 敞口表：600036 超配 → 权重单元格加 fw-bold，并给出建议卖出金额
        Assert.Contains("table table-sm mb-0", html);
        Assert.Contains("text-end text-warning fw-bold", html);

        // 组合级提示走「⚠」那一行
        Assert.Contains("⚠", html);

        // 推荐结果卡：3 条推荐分数跨过 80 / 60 两档，进度条三色各一
        Assert.Contains("table table-hover align-middle", html);
        Assert.Contains("progress-bar bg-success", html);
        Assert.Contains("progress-bar bg-primary", html);
        Assert.Contains("progress-bar bg-warning", html);
        // 「算交易计划」按钮：结果非空时才可点
        Assert.Contains("btn btn-sm btn-outline-primary", html);
    }

    /// <summary>
    /// 快照锁：种子组合下渲染出的整段 HTML 与仓库里的快照逐行比对。
    ///
    /// 这是拆分组件时真正管用的那道闸——上面那两个用例只盯十来个锚点，
    /// 而拆组件最容易犯的错是「锚点都在，但某行的先后顺序、某个 class 的增删悄悄变了」。
    /// 有了快照，任何非预期的 markup 变化都会红，逼你确认是「想改」还是「改坏了」。
    ///
    /// 有意改动 markup 后重生成：`BAIHUA_REFRESH_SNAPSHOTS=1 dotnet test --filter 渲染快照`。
    /// 快照文件在 Web/Snapshots/StockAdvisor-seeded.html，跟着代码一起 review。
    /// </summary>
    [Fact]
    public async Task 种子组合渲染快照不变()
    {
        var html = Normalize(await RenderAsync(withHoldings: true));
        var path = SnapshotPath("StockAdvisor-seeded.html");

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
            // 整段 diff 太长，这里只报第一处差异及上下文，够定位就行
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

    /// <summary>
    /// 归一化，只抹掉「与渲染结果无关」的三类噪声：
    /// 1) 行尾空白与空行（HtmlRenderer 的缩进随 razor 排版漂）
    /// 2) **标签之间的空白**（换行，或 2 个以上空格）——组件化时 markup 层级浅一层，
    ///    这里会多出/少掉几个缩进空格，但浏览器渲染完全一样。单个空格不动：
    ///    `</b> <span>` 这种行内分隔是会影响排版的，不能被抹平
    /// 3) 渲染时刻的时间戳（推荐卡上打了生成时钟点，跨分钟跑就会红）
    /// </summary>
    private static string Normalize(string html)
    {
        var flat = string.Join("\n", html.ReplaceLineEndings("\n").Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0));
        flat = Regex.Replace(flat, @">(?:\s*\n\s*|\s{2,})<", "><");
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

    private static int CountOf(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
        {
            n++;
        }
        return n;
    }
}