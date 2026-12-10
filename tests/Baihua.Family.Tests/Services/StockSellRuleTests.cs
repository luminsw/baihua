using Baihua.Contracts.Stock;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 卖出规则的对偶面：原来只有「亏了怎么办」（S1 止损 / S5 集中度），
/// 这里补「赚过又跌回去怎么办」（S2 移动止损）、「赚够了怎么办」（S3 分批止盈）、
/// 「拿太久还不涨怎么办」（S4 时间止损）。
///
/// 三条规则的分工不能重叠：S2 要求高点赚过，S4 只覆盖 −15%~0 这一段，
/// 否则同一次下跌会被报三遍，用户会直接把提示当噪音。
/// </summary>
public class StockSellRuleTests
{
    private static StockHoldingDto Row(decimal cost, decimal price, decimal shares = 1000m,
        string action = "hold", bool hasQuote = true, DateTime? openDate = null, decimal weight = 0.1m)
        => new()
        {
            Code = "600036",
            Name = "招商银行",
            CostPrice = cost,
            Price = price,
            Shares = shares,
            Weight = weight,
            Action = action,
            HasQuote = hasQuote,
            MarketValue = price * shares,
            OpenDate = openDate ?? DateTime.Today.AddDays(-30)
        };

    [Fact]
    public void 移动止损_高点赚过又回撤10percent_判复核()
    {
        // 成本 100，记录到最高 150，现价 134 ≤ 150×0.9 = 135
        var row = Row(100m, 134m);

        StockPortfolioService.ApplyRules(row, 1, false, peakPrice: 150m);

        Assert.Equal("review", row.Action);
        Assert.Contains(row.Alerts, a => a.Contains("移动止损线") && a.Contains("150.00"));
    }

    [Fact]
    public void 移动止损_高点没赚过10percent_不触发()
    {
        // 峰值只有 +9%：这种回撤归 S1 管，不能两条规则报同一个下跌
        var row = Row(100m, 99m);

        StockPortfolioService.ApplyRules(row, 1, false, peakPrice: 109m);

        Assert.Equal("hold", row.Action);
        Assert.DoesNotContain(row.Alerts, a => a.Contains("移动止损"));
    }

    [Fact]
    public void 移动止损_没有快照峰值时不算()
    {
        // 没有快照就没有峰值（0），移动止损无从算起——不猜、不给假信号
        var row = Row(100m, 99m);

        StockPortfolioService.ApplyRules(row, 1, false, peakPrice: 0m);

        Assert.Equal("hold", row.Action);
        Assert.DoesNotContain(row.Alerts, a => a.Contains("移动止损"));
    }

    [Fact]
    public void 移动止损_涨得多时跟得紧_回撤15percent就出提示()
    {
        // 成本 100 涨到 200（翻倍）后回落到 170：仍是大赚，但已经跌掉 15%，该提醒了
        var row = Row(100m, 170m);

        StockPortfolioService.ApplyRules(row, 1, false, peakPrice: 200m);

        Assert.Equal("review", row.Action);
        Assert.Contains(row.Alerts, a => a.Contains("回撤 15"));
    }

    [Fact]
    public void 分批止盈_浮盈过30percent_提示减三分之一但不改结论()
    {
        var row = Row(100m, 130m, shares: 1000m);

        StockPortfolioService.ApplyRules(row, 1, false);

        Assert.Equal("hold", row.Action);   // 长期底仓不该因为 +30% 被判减仓
        Assert.Contains(row.Alerts, a => a.Contains("减 1/3") && a.Contains("300"));
    }

    [Fact]
    public void 分批止盈_不足三手时说清减三分之一不到一手()
    {
        var row = Row(100m, 135m, shares: 100m);

        StockPortfolioService.ApplyRules(row, 1, false);

        Assert.Contains(row.Alerts, a => a.Contains("不到一手"));
    }

    [Fact]
    public void 分批止盈_未到30percent不提示()
    {
        var row = Row(100m, 129m);

        StockPortfolioService.ApplyRules(row, 1, false);

        Assert.DoesNotContain(row.Alerts, a => a.Contains("减 1/3"));
    }

    [Fact]
    public void 时间止损_持有满两年仍小亏_判复核()
    {
        var row = Row(100m, 95m, openDate: DateTime.Today.AddDays(-800));

        StockPortfolioService.ApplyRules(row, 1, false);

        Assert.Equal("review", row.Action);
        Assert.Contains(row.Alerts, a => a.Contains("买入理由"));
    }

    [Fact]
    public void 时间止损_大亏时交给止损线_不重复报警()
    {
        // −20% 已经在 S1 报过「跌破成本」，这里不该再叠一条「拿太久」
        var row = Row(100m, 80m, openDate: DateTime.Today.AddDays(-800));

        StockPortfolioService.ApplyRules(row, 1, false);

        Assert.Equal("review", row.Action);
        Assert.Contains(row.Alerts, a => a.Contains("止损线"));
        Assert.DoesNotContain(row.Alerts, a => a.Contains("买入理由"));
    }

    [Fact]
    public void 时间止损_未满两年不触发()
    {
        var row = Row(100m, 95m, openDate: DateTime.Today.AddDays(-700));

        StockPortfolioService.ApplyRules(row, 1, false);

        Assert.Equal("hold", row.Action);
    }

    [Fact]
    public void 无行情时三条新规则都不触发()
    {
        // 没取到实时价时只能按成本估市值，这时候谈「回撤」「浮盈」都是假的
        var row = Row(100m, 100m, hasQuote: false, openDate: DateTime.Today.AddDays(-800));

        StockPortfolioService.ApplyRules(row, 1, false, peakPrice: 200m);

        Assert.Equal("hold", row.Action);
        Assert.DoesNotContain(row.Alerts, a => a.Contains("移动止损"));
        Assert.DoesNotContain(row.Alerts, a => a.Contains("减 1/3"));
        Assert.DoesNotContain(row.Alerts, a => a.Contains("买入理由"));
    }

    // ---- ComputePeakPrices：峰值只算「建仓之后、同代码同账户」的快照 ----

    private static StockHolding Holding(string code, string account, DateTime open)
        => new() { Code = code, Account = account, OpenDate = open };

    private static StockSnapshotHolding Snap(string code, string account, DateTime date, decimal price)
        => new() { Code = code, Account = account, SnapshotDate = date, Price = price };

    [Fact]
    public void 峰值_取建仓之后的最高价()
    {
        var holdings = new[] { Holding("600036", "招行", new DateTime(2026, 3, 1)) };
        var snaps = new[]
        {
            Snap("600036", "招行", new DateTime(2026, 2, 20), 200m),   // 建仓前，不算
            Snap("600036", "招行", new DateTime(2026, 3, 2), 120m),
            Snap("600036", "招行", new DateTime(2026, 5, 6), 150m),
            Snap("600036", "招行", new DateTime(2026, 6, 1), 130m)
        };

        var peaks = StockPortfolioService.ComputePeakPrices(holdings, snaps);

        Assert.Equal(150m, peaks[("600036", "招行")]);
    }

    [Fact]
    public void 峰值_同代码不同账户互不串()
    {
        var holdings = new[]
        {
            Holding("600036", "招行", new DateTime(2026, 3, 1)),
            Holding("600036", "华泰", new DateTime(2026, 3, 1))
        };
        var snaps = new[]
        {
            Snap("600036", "招行", new DateTime(2026, 3, 2), 120m),
            Snap("600036", "华泰", new DateTime(2026, 3, 2), 140m)
        };

        var peaks = StockPortfolioService.ComputePeakPrices(holdings, snaps);

        Assert.Equal(120m, peaks[("600036", "招行")]);
        Assert.Equal(140m, peaks[("600036", "华泰")]);
    }

    [Fact]
    public void 峰值_没有快照的持仓不出现在结果里()
    {
        // 用 TryGetValue 拿不到 → 调用方传 0 → 移动止损直接不判，而不是拿成本冒充峰值
        var holdings = new[] { Holding("000001", "招行", new DateTime(2026, 3, 1)) };

        var peaks = StockPortfolioService.ComputePeakPrices(holdings, Array.Empty<StockSnapshotHolding>());

        Assert.Empty(peaks);
    }
}
