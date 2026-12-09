using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 逐日回放：用「当前持仓 − 窗口内成交」倒推窗口起点股数，再逐日重演。
/// 行情源为 null 时没有 K 线，日历退化成「成交日 ∪ 快照日」，价格退回快照价 / 当前成本价——
/// 这样可以在不联网的前提下断言股数重建与偏差检测。
/// </summary>
public class StockTradeReplayTests
{
    private static readonly DateTime Today = DateTime.Today;

    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync(
        Action<FamilyDbContext>? seed = null)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            seed?.Invoke(db);
            await db.SaveChangesAsync();
        }
        return factory;
    }

    private static StockPortfolioService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    private static StockHolding Holding(string code, decimal shares, decimal cost, string account = "招行")
        => new()
        {
            Code = code, Name = "测试股", Shares = shares, CostPrice = cost, Account = account,
            OpenDate = Today.AddDays(-120), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };

    private static StockTrade Trade(string side, decimal shares, decimal price, DateTime date,
        decimal realized = 0m, string account = "招行", string code = "600036")
        => new()
        {
            Code = code, Account = account, Side = side, Shares = shares, Price = price, Fee = 0m,
            RealizedPnl = realized, TradeDate = date, CreatedAt = DateTime.UtcNow
        };

    private static StockDailySnapshot Snap(DateTime date, string account, decimal equity)
        => new()
        {
            SnapshotDate = date, Account = account, HoldingCount = 1, CostValue = equity,
            MarketValue = equity, Cash = 0m, Equity = equity, Principal = 0m, RealProfit = 0m,
            CreatedAt = DateTime.UtcNow
        };

    private static StockSnapshotHolding Detail(DateTime date, string account, string code,
        decimal shares, decimal cost, decimal price)
        => new()
        {
            SnapshotDate = date, Account = account, Code = code, Name = "测试股", Shares = shares,
            CostPrice = cost, Price = price, MarketValue = shares * price, CreatedAt = DateTime.UtcNow
        };

    [Fact]
    public async Task RebuildsShares_Backwards_AndSnapshotDetailMatches_NoDrift()
    {
        // 当前 800 股；窗口内只有一笔卖出 200（买入在窗口外）→ 倒推 11-10 应为 1000 股
        var day = Today.AddDays(-20);
        var buyDay = Today.AddDays(-80);
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 800m, 10m));
            db.StockTrades.Add(Trade("buy", 1000m, 10m, buyDay));
            db.StockTrades.Add(Trade("sell", 200m, 15m, Today.AddDays(-10), realized: 1000m));
            db.StockDailySnapshots.Add(Snap(day, "招行", 12000m));
            db.StockSnapshotHoldings.Add(Detail(day, "招行", "600036", 1000m, 10m, 12m));
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 60, threshold: 0.40m);

        Assert.Equal(1, r.DriftChecked);
        Assert.Equal(0, r.DriftMismatch);
        Assert.Equal(2, r.DayCount);                 // 快照日 + 卖出日
        Assert.Equal(2, r.SampleCount);
        Assert.Contains(r.RecentDays, d => d.Date == day && d.HoldingsCount == 1 && d.MarketValue == 12000m);
        // 11-10：1000 股 × 12 = 12000，快照总资产 12000 → 权重 100%
        Assert.Equal(1.0m, r.RecentDays.Single(d => d.Date == day).TopWeight);
        Assert.Equal(2, r.FlaggedCount);
        Assert.Contains(r.Notes, n => n.Contains("全部对得上"));
    }

    [Fact]
    public async Task DetectsDrift_WhenHoldingsHaveNoTrades()
    {
        // 持仓 1000 股、窗口内没有任何流水，而快照明细只有 500 股 → 倒推 1000，差 500
        var day = Today.AddDays(-15);
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockDailySnapshots.Add(Snap(day, "招行", 5000m));
            db.StockSnapshotHoldings.Add(Detail(day, "招行", "600036", 500m, 10m, 10m));
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 60);

        Assert.Equal(1, r.DriftChecked);
        Assert.Equal(1, r.DriftMismatch);
        Assert.Equal(500m, r.DriftMaxShares);
        Assert.Contains(r.Notes, n => n.Contains("对不上") && n.Contains("导入建仓"));
    }

    [Fact]
    public async Task WeightBase_SplitsSnapshotMissingAndNegativeCash()
    {
        // 三天各有快照：d1 现金 0 → snapshot；d2 无快照 → cashMissing；d3 现金 -2000 → cashNegative
        var d1 = Today.AddDays(-3);
        var d2 = Today.AddDays(-2);
        var d3 = Today.AddDays(-1);
        static string Line(DateTime d, decimal close)
            => $"{d:yyyy-MM-dd},0,{close.ToString(CultureInfo.InvariantCulture)},0,0,0,0,0";
        var rows = new[] { Line(d1, 10m), Line(d2, 10m), Line(d3, 10m) };

        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 8m));
            var s1 = Snap(d1, "招行", 10000m);
            db.StockDailySnapshots.Add(s1);                       // 市值 10000 + 现金 0 = 10000 → 权重 100%
            var s3 = Snap(d3, "招行", 8000m);                     // 市值 10000 + 现金 -2000 = 8000 → 权重 125%
            s3.Cash = -2000m;
            db.StockDailySnapshots.Add(s3);
        });
        var svc = new KlinePortfolioService(factory, new() { ["600036"] = rows.ToList() });

        var r = await svc.GetTradeReplayAsync(days: 30, threshold: 0.40m);

        Assert.Equal(3, r.DayCount);
        Assert.Equal(3, r.SampleCount);
        Assert.Equal(1, r.WeightBaseCounts[StockWeightBase.Snapshot]);
        Assert.Equal(1, r.WeightBaseCounts[StockWeightBase.CashMissing]);
        Assert.Equal(1, r.WeightBaseCounts[StockWeightBase.CashNegative]);
        Assert.Equal(StockWeightBase.Snapshot, r.RecentDays.Single(d => d.Date == d1).WeightBase);
        Assert.Equal(StockWeightBase.CashMissing, r.RecentDays.Single(d => d.Date == d2).WeightBase);
        Assert.Equal(StockWeightBase.CashNegative, r.RecentDays.Single(d => d.Date == d3).WeightBase);
        Assert.True(r.RecentDays.Single(d => d.Date == d1).WeightBaseFromSnapshot);
        Assert.False(r.RecentDays.Single(d => d.Date == d3).WeightBaseFromSnapshot);
        // 负现金那天权重不被截断：10000 / 8000 = 1.25
        Assert.Equal(1.25m, r.RecentDays.Single(d => d.Date == d3).TopWeight);
        Assert.Contains(r.Notes, n => n.Contains("上限值") && n.Contains("cashMissing"));
        Assert.Contains(r.Notes, n => n.Contains("超过 100%"));
    }

    [Fact]
    public async Task EmptyLedger_ReturnsNoteOnly()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 60);

        Assert.Equal(0, r.DayCount);
        Assert.Equal(0, r.SampleCount);
        Assert.Contains(r.Notes, n => n.Contains("还没有持仓"));
    }

    [Fact]
    public async Task DaysWithoutHoldings_AreNotCounted()
    {
        // 10 天前清仓（卖 1000），5 天前重新买 500 → 清仓那天回放后剩 0 股，不该算进回放天数
        var sellDay = Today.AddDays(-10);
        var buyDay = Today.AddDays(-5);
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 500m, 10m));
            db.StockTrades.Add(Trade("sell", 1000m, 12m, sellDay, realized: 2000m));
            db.StockTrades.Add(Trade("buy", 500m, 11m, buyDay));
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 60);

        Assert.Equal(1, r.DayCount);          // 只剩 5 天前那天有持仓
        Assert.Equal(1, r.SampleCount);
        Assert.DoesNotContain(r.RecentDays, d => d.Date == sellDay);
    }

    [Fact]
    public async Task NegativeAnchor_IsMarkedAndExplained()
    {
        // 600036 当前 500 股，窗口内买入 1000 股且没有对应卖出 → 起点反推为 −500，不可信。
        // 000001 仍有持仓，保证不会走「还没有持仓」的早退分支。
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 500m, 10m));
            db.StockHoldings.Add(Holding("000001", 100m, 10m));
            db.StockTrades.Add(Trade("buy", 1000m, 10m, Today.AddDays(-5)));
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 30);

        Assert.Equal(new[] { "600036" }, r.AnchorUnreliableCodes);
        Assert.Contains(r.Notes, n => n.Contains("反推为负") && n.Contains("600036"));
    }

    [Theory]
    [InlineData("auto", "auto", 1, 10000d)]
    [InlineData("ledger", "ledger", 0, 5000d)]
    [InlineData("bogus", "auto", 1, 10000d)]
    public async Task SnapshotAnchor_OverridesLedgerReverse(string requested, string effective,
        int anchorDays, double expectedMv)
    {
        // 当前 500 股，快照明细却有 1000 股：auto 以快照为准，ledger 仍按流水倒推的 500 股
        var day = Today.AddDays(-5);
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 500m, 10m));
            db.StockDailySnapshots.Add(Snap(day, "招行", 10000m));
            db.StockSnapshotHoldings.Add(Detail(day, "招行", "600036", 1000m, 10m, 10m));
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 30, windowAnchor: requested);

        Assert.Equal(effective, r.WindowAnchor);
        Assert.Equal(anchorDays, r.SnapshotAnchorDays);
        Assert.Equal((decimal)expectedMv, r.RecentDays.Single(d => d.Date == day).MarketValue);
    }

    [Fact]
    public async Task SnapshotMode_OnlyReplaysDaysWithSnapshotDetail()
    {
        var snapDay = Today.AddDays(-6);
        var tradeDay = Today.AddDays(-3);
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 500m, 10m));
            db.StockTrades.Add(Trade("buy", 100m, 10m, tradeDay));
            db.StockDailySnapshots.Add(Snap(snapDay, "招行", 6000m));
            db.StockSnapshotHoldings.Add(Detail(snapDay, "招行", "600036", 600m, 10m, 10m));
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 30, windowAnchor: "snapshot");

        Assert.Equal("snapshot", r.WindowAnchor);
        Assert.Equal(1, r.DayCount);          // 只有快照日，成交日被排除
        Assert.Equal(snapDay, r.ToDate);
        Assert.Equal(1, r.SnapshotAnchorDays);
    }

    [Fact]
    public async Task SnapshotMode_DriftStillReplaysTradesBeforeFirstSnapshot()
    {
        // 回归：snapshot 模式会把展示日历裁成「只剩快照日」。若 Drift 对照也沿用裁剪后的日历，
        // 窗口起点到第一个快照日之间的建仓成交就不会被重演，纯流水倒推值停在起点（这里是 0），
        // 于是一本流水完整的账反而被报成「倒推股数与快照明细全部对不上」。
        var buyDay = Today.AddDays(-10);     // 建仓：在快照日之前，会被 snapshot 模式从日历里裁掉
        var snapDay = Today.AddDays(-5);
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockTrades.Add(Trade("buy", 1000m, 10m, buyDay));
            db.StockDailySnapshots.Add(Snap(snapDay, "招行", 12000m));
            db.StockSnapshotHoldings.Add(Detail(snapDay, "招行", "600036", 1000m, 10m, 12m));
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 30, windowAnchor: "snapshot");

        Assert.Equal("snapshot", r.WindowAnchor);
        Assert.Equal(1, r.DayCount);             // 只剩快照日
        Assert.Equal(1, r.DriftChecked);
        Assert.Equal(0, r.DriftMismatch);        // 流水完整 → 不该报不符
        Assert.Equal(0m, r.DriftMaxShares);
        Assert.Contains(r.Notes, n => n.Contains("全部对得上"));
    }

    [Fact]
    public async Task SnapshotMode_DriftStillDetectsRealGap()
    {
        // 反向保护：snapshot 模式下真缺流水时仍要报出来，不能被上面的修复洗白。
        // 建仓 1000 股（10 天前），快照明细只有 600 股 → 倒推 1000，差 400。
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockTrades.Add(Trade("buy", 1000m, 10m, Today.AddDays(-10)));
            db.StockDailySnapshots.Add(Snap(Today.AddDays(-5), "招行", 7200m));
            db.StockSnapshotHoldings.Add(Detail(Today.AddDays(-5), "招行", "600036", 600m, 10m, 12m));
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 30, windowAnchor: "snapshot");

        Assert.Equal(1, r.DriftChecked);
        Assert.Equal(1, r.DriftMismatch);
        Assert.Equal(400m, r.DriftMaxShares);
    }

    [Fact]
    public async Task Threshold_ChangesFlaggedCount()
    {
        var day = Today.AddDays(-12);
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 500m, 10m));
            db.StockHoldings.Add(Holding("000001", 500m, 10m));
            db.StockDailySnapshots.Add(Snap(day, "招行", 10000m));
            db.StockSnapshotHoldings.Add(Detail(day, "招行", "600036", 500m, 10m, 10m));
            db.StockSnapshotHoldings.Add(Detail(day, "招行", "000001", 500m, 10m, 10m));
        });
        var svc = NewService(factory);

        var tight = await svc.GetTradeReplayAsync(days: 30, threshold: 0.60m);
        var loose = await svc.GetTradeReplayAsync(days: 30, threshold: 0.40m);

        Assert.Equal(0, tight.FlaggedCount);   // 各 50%，都不超 60%
        Assert.Equal(2, loose.FlaggedCount);   // 各 50%，都超 40%
    }

    [Fact]
    public async Task NoFull20DaySample_ReturnsNullNotZero()
    {
        // 只有 3 根 K 线：20 日涨跌一条都算不出来。此时 AvgForward20Pct 与基准必须是 null，
        // 前端显示「—」。若返回 0，界面会出现「20 日 0.00%」，而备注同时说结论为空，自相矛盾。
        static string Line(DateTime d, decimal close)
            => $"{d:yyyy-MM-dd},0,{close.ToString(CultureInfo.InvariantCulture)},0,0,0,0,0";
        var rows = new List<string>
        {
            Line(Today.AddDays(-3), 10m), Line(Today.AddDays(-2), 11m), Line(Today.AddDays(-1), 12m)
        };

        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 8m)));
        var svc = new KlinePortfolioService(factory, new() { ["600036"] = rows });

        var r = await svc.GetTradeReplayAsync(days: 30);

        Assert.True(r.FlaggedCount > 0);      // 满仓 100% 必然被点名，确保样本不是空的
        Assert.Equal(0, r.Measured20);
        Assert.Null(r.AvgForward20Pct);
        Assert.Null(r.BaselineAvgForward20Pct);
    }

    [Fact]
    public async Task Full20DaySamples_ReturnsValue()
    {
        // 反向保护：有完整 20 日样本时必须给出数值，避免「无脑返回 null」也能把上一条测试混过去
        static string Line(DateTime d, decimal close)
            => $"{d:yyyy-MM-dd},0,{close.ToString(CultureInfo.InvariantCulture)},0,0,0,0,0";
        var rows = Enumerable.Range(0, 80)
            .Select(i => Line(Today.AddDays(-79 + i), 10m + i * 0.1m))
            .ToList();

        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 8m)));
        var svc = new KlinePortfolioService(factory, new() { ["600036"] = rows });

        var r = await svc.GetTradeReplayAsync(days: 60);

        Assert.True(r.Measured20 > 0);
        Assert.NotNull(r.AvgForward20Pct);
        Assert.NotNull(r.BaselineAvgForward20Pct);
    }

    /// <summary>用注入的 K 线替掉真实行情，验证取价与排序口径</summary>
    private sealed class KlinePortfolioService : StockPortfolioService
    {
        private readonly Dictionary<string, List<string>> _klines;

        public KlinePortfolioService(IDbContextFactory<FamilyDbContext> factory,
            Dictionary<string, List<string>> klines)
            : base(factory, null!, NullLogger<StockPortfolioService>.Instance)
            => _klines = klines;

        protected override Task<List<string>?> FetchKlineRawAsync(string code, int days, CancellationToken ct)
            => Task.FromResult(_klines.TryGetValue(code, out var rows) ? rows : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayPrice_UsesLatestKlineOnOrBeforeEachDay(bool reverseInput)
    {
        // 回归：升序 K 线下 FindIndex(Date <= day) 永远命中索引 0，三天价格会全部相同。
        // 服务应显式排序后取「当天或之前最近一根」，且不受上游返回顺序影响。
        var d1 = Today.AddDays(-3);
        var d2 = Today.AddDays(-2);
        var d3 = Today.AddDays(-1);
        static string Line(DateTime d, decimal close)
            => $"{d:yyyy-MM-dd},0,{close.ToString(CultureInfo.InvariantCulture)},0,0,0,0,0";
        var rows = new List<string> { Line(d1, 10m), Line(d2, 11m), Line(d3, 12m) };
        if (reverseInput) rows.Reverse();

        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 8m)));
        var svc = new KlinePortfolioService(factory, new() { ["600036"] = rows });

        var r = await svc.GetTradeReplayAsync(days: 30);

        Assert.Equal(3, r.DayCount);
        Assert.Equal(10000m, r.RecentDays.Single(d => d.Date == d1).MarketValue);
        Assert.Equal(11000m, r.RecentDays.Single(d => d.Date == d2).MarketValue);
        Assert.Equal(12000m, r.RecentDays.Single(d => d.Date == d3).MarketValue);
    }
}
