using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 区间收益的出入金口径：时间加权（TWR）把每个快照日的出入金剔掉再连乘，因此「靠入金把资产做大」不算收益；
/// 回撤也改在净值指数上算，避免入金抬高曲线让回撤虚高。
/// </summary>
public class StockPerformanceTwrTests
{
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

    private static StockDailySnapshot Snap(DateTime date, decimal equity, string account = "招行")
        => new()
        {
            SnapshotDate = date.Date, Account = account,
            HoldingCount = 1, CostValue = 0m, MarketValue = equity, Cash = 0m,
            Equity = equity, Principal = equity, RealProfit = 0m,
            CreatedAt = DateTime.UtcNow
        };

    private static StockCapitalFlow Flow(DateTime date, decimal amount, string type = "deposit", string account = "招行")
        => new()
        {
            Account = account, Type = type, Amount = amount, FlowDate = date.Date,
            Note = "", CreatedAt = DateTime.UtcNow
        };

    /// <summary>取最早那个全周期（Days=0）的结果；测试里快照只有几天，短周期会因「点数不足」被跳过</summary>
    private static Baihua.Contracts.Stock.StockPerformancePeriodDto All(
        List<Baihua.Contracts.Stock.StockPerformancePeriodDto> periods)
        => Assert.Single(periods, p => p.Days == 0);

    [Fact]
    public async Task NoFlows_TwrEqualsSimpleReturn()
    {
        var today = DateTime.Today;
        var factory = await NewDbAsync(db =>
        {
            db.StockDailySnapshots.Add(Snap(today.AddDays(-10), 10000m));
            db.StockDailySnapshots.Add(Snap(today.AddDays(-5), 10500m));
            db.StockDailySnapshots.Add(Snap(today, 11000m));
        });
        var svc = NewService(factory);

        var perf = await svc.GetPerformanceAsync();
        var p = All(perf.Periods);

        // 无出入金：+10%（10000 → 11000），两种口径必须一致
        Assert.Equal(10m, p.ReturnPct);
        Assert.Equal(10m, p.TwrPct);
    }

    [Fact]
    public async Task DepositInflatedEquity_CountsAsZeroReturnInTwr()
    {
        var today = DateTime.Today;
        var factory = await NewDbAsync(db =>
        {
            db.StockDailySnapshots.Add(Snap(today.AddDays(-10), 10000m));
            db.StockDailySnapshots.Add(Snap(today.AddDays(-5), 20500m));   // 中间入金 10000，市值其实涨了 500
            db.StockDailySnapshots.Add(Snap(today, 20500m));
            db.StockCapitalFlows.Add(Flow(today.AddDays(-5), 10000m));
        });
        var svc = NewService(factory);

        var perf = await svc.GetPerformanceAsync();
        var p = All(perf.Periods);

        // 收益额已把入金剔掉：20500 − 10000 − 10000 = 500
        Assert.Equal(500m, p.Profit);
        // TWR 段收益 = (20500 − 10000) / 10000 = 1.05，之后持平 → +5%
        Assert.Equal(5m, p.TwrPct);
        // 简化口径（净入金按半期算）会把 500 摊到更大分母上，必然低于 TWR
        Assert.True(p.ReturnPct < p.TwrPct);
    }

    [Fact]
    public async Task DepositThenLoss_TwrShowsRealLoss()
    {
        var today = DateTime.Today;
        var factory = await NewDbAsync(db =>
        {
            db.StockDailySnapshots.Add(Snap(today.AddDays(-10), 10000m));
            db.StockDailySnapshots.Add(Snap(today.AddDays(-5), 20000m));   // 入金 10000，无涨跌
            db.StockDailySnapshots.Add(Snap(today, 18000m));               // 之后亏 10%
            db.StockCapitalFlows.Add(Flow(today.AddDays(-5), 10000m));
        });
        var svc = NewService(factory);

        var p = All((await svc.GetPerformanceAsync()).Periods);

        // (20000−10000)/10000 = 1.0 → 18000/20000 = 0.9 ⇒ -10%
        Assert.Equal(-10m, p.TwrPct);
        Assert.Equal(10m, p.MaxDrawdownPct);
    }

    [Fact]
    public async Task Withdrawal_IsNotCountedAsLoss()
    {
        var today = DateTime.Today;
        var factory = await NewDbAsync(db =>
        {
            db.StockDailySnapshots.Add(Snap(today.AddDays(-4), 20000m));
            db.StockDailySnapshots.Add(Snap(today, 10000m));               // 出金 10000，无涨跌
            db.StockCapitalFlows.Add(Flow(today, 10000m, "withdraw"));
        });
        var svc = NewService(factory);

        var p = All((await svc.GetPerformanceAsync()).Periods);

        Assert.Equal(0m, p.Profit);
        Assert.Equal(0m, p.TwrPct);
        Assert.Equal(0m, p.MaxDrawdownPct);
    }

    [Fact]
    public async Task TransferBetweenAccounts_DoesNotChangeTwr()
    {
        var today = DateTime.Today;
        var factory = await NewDbAsync(db =>
        {
            // 组合总资产不变（钱只是从 A 搬到 B），真实收益为 0
            db.StockDailySnapshots.Add(Snap(today.AddDays(-4), 10000m));
            db.StockDailySnapshots.Add(Snap(today.AddDays(-2), 10000m));
            db.StockDailySnapshots.Add(Snap(today, 10000m));
            // 一次调拨 = 两条配对流水，合计为 0
            db.StockCapitalFlows.Add(Flow(today.AddDays(-2), 5000m, "transfer_out", "A"));
            db.StockCapitalFlows.Add(Flow(today.AddDays(-2), 5000m, "transfer_in", "B"));
        });
        var svc = NewService(factory);

        var p = All((await svc.GetPerformanceAsync()).Periods);

        // 回归：TWR 的段内净流入必须只算外部出入金。旧实现手写「非 deposit 即流出」，
        // 把 transfer_in / transfer_out 两条腿各记成 -5000，段内净流入成了 -10000，
        // 于是 TWR 虚增 +100%（sub = (10000+10000)/10000 = 2）。
        Assert.Equal(0m, p.NetFlow);
        Assert.Equal(0m, p.Profit);
        Assert.Equal(0m, p.TwrPct);
        Assert.Equal(0m, p.MaxDrawdownPct);
    }

    [Fact]
    public async Task DepositOnFirstSnapshotDay_IsInsideOpeningEquity_NotALoss()
    {
        var today = DateTime.Today;
        var factory = await NewDbAsync(db =>
        {
            // 全新账户：第一天入金 5 万，当天小亏 1000（快照是日终口径，入金已在期初资产里）
            db.StockDailySnapshots.Add(Snap(today.AddDays(-1), 50000m));
            db.StockDailySnapshots.Add(Snap(today, 49000m));
            db.StockCapitalFlows.Add(Flow(today.AddDays(-1), 50000m));
        });
        var svc = NewService(factory);

        var p = All((await svc.GetPerformanceAsync()).Periods);

        // 回归：旧实现用 >= 把首日入金又当成期间净流入扣了一次，
        // profit = 49000 − 50000 − 50000 = −51000，分母 50000 + 25000 = 75000，区间收益被算成 −68%，
        // 于是新账户第一天就「亏掉三分之二」。首日入金必须只算一次（已在期初资产里）。
        Assert.Equal(-1000m, p.Profit);
        Assert.Equal(0m, p.NetFlow);
        Assert.Equal(-2m, p.ReturnPct);
        Assert.Equal(-2m, p.TwrPct);
    }

    [Fact]
    public async Task DrawdownUsesNetValueIndex_NotRawEquity()
    {
        var today = DateTime.Today;
        var factory = await NewDbAsync(db =>
        {
            // 资产从 10000 涨到 30000（其中 20000 是入金），再跌到 27000（策略回撤 10%）
            db.StockDailySnapshots.Add(Snap(today.AddDays(-10), 10000m));
            db.StockDailySnapshots.Add(Snap(today.AddDays(-5), 30000m));
            db.StockDailySnapshots.Add(Snap(today, 27000m));
            db.StockCapitalFlows.Add(Flow(today.AddDays(-5), 20000m));
        });
        var svc = NewService(factory);

        var p = All((await svc.GetPerformanceAsync()).Periods);

        // 朴素算法会用 30000 做峰值，得到 (30000−27000)/30000 = 10%；净值法同样是 10%——但若入金发生在峰值之后，
        // 朴素算法会把「入金抬高的资产」当成回撤起点，从而虚高。这里断言净值法只算策略自身的跌幅。
        Assert.Equal(10m, p.MaxDrawdownPct);
        Assert.Equal(-10m, p.TwrPct);
    }
}
