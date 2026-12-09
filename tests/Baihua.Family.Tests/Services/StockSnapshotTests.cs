using Baihua.Contracts.Stock;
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
/// 日终快照：每账户一行、同一天覆盖、跨账户按日期汇总、收益率按「资产−本金」算。
/// 行情源传 null（拉取抛异常被降级），市值 = 数量 × 成本价，可精确断言。
/// </summary>
public class StockSnapshotTests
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

    private static void SeedTwoAccounts(FamilyDbContext db)
    {
        db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 40000m, UpdatedAt = DateTime.UtcNow });
        db.StockHoldings.Add(new StockHolding
        {
            Code = "000001", Name = "平安银行", Shares = 500m, CostPrice = 12m, Account = "华泰",
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        db.StockAccountCashes.Add(new StockAccountCash { Account = "华泰", Cash = 0m, UpdatedAt = DateTime.UtcNow });
        db.StockCapitalFlows.Add(new StockCapitalFlow
        {
            Account = "招行", Type = "deposit", Amount = 50000m, FlowDate = DateTime.Today,
            CreatedAt = DateTime.UtcNow
        });
    }

    [Fact]
    public async Task TakeSnapshot_WritesOneRowPerAccount()
    {
        var factory = await NewDbAsync(SeedTwoAccounts);
        var svc = NewService(factory);

        var result = await svc.TakeSnapshotAsync();

        Assert.True(result.Success);
        using var db = factory.CreateDbContext();
        var rows = await db.StockDailySnapshots.OrderBy(s => s.Account).ToListAsync();
        Assert.Equal(2, rows.Count);
        var cmb = rows[0];
        Assert.Equal("华泰", cmb.Account);
        Assert.Equal(6000m, cmb.MarketValue);   // 500 × 12
        Assert.Equal(0m, cmb.Cash);
        Assert.Equal(6000m, cmb.Equity);

        var zs = rows[1];
        Assert.Equal("招行", zs.Account);
        Assert.Equal(10000m, zs.MarketValue);
        Assert.Equal(40000m, zs.Cash);
        Assert.Equal(50000m, zs.Equity);
        Assert.Equal(50000m, zs.Principal);
        Assert.Equal(0m, zs.RealProfit);
        Assert.Equal(1, zs.HoldingCount);
    }

    [Fact]
    public async Task TakeSnapshot_SameDayTwice_OverwritesInsteadOfDuplicating()
    {
        var factory = await NewDbAsync(SeedTwoAccounts);
        var svc = NewService(factory);
        await svc.TakeSnapshotAsync();

        // 当天又加仓：再记一次应覆盖同一行，而不是长出第二条
        await svc.SetCashAsync(new StockCashRequest { Account = "招行", Cash = 20000m });
        await svc.TakeSnapshotAsync();

        using var db = factory.CreateDbContext();
        var rows = await db.StockDailySnapshots.Where(s => s.Account == "招行").ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal(20000m, row.Cash);
        Assert.Equal(30000m, row.Equity);
        Assert.Equal(50000m, row.Principal);
        // 现金少了 2 万但没记出金：真实收益立刻变成 −2 万，这正是提醒用户「转走的钱要记出金」
        Assert.Equal(-20000m, row.RealProfit);
    }

    [Fact]
    public async Task GetSnapshots_AggregatesByDateAndComputesReturnPct()
    {
        var factory = await NewDbAsync(db =>
        {
            void Add(DateTime d, string acct, decimal mv, decimal cash, decimal principal) =>
                db.StockDailySnapshots.Add(new StockDailySnapshot
                {
                    SnapshotDate = d, Account = acct, HoldingCount = 1, MarketValue = mv, Cash = cash,
                    Equity = mv + cash, Principal = principal, RealProfit = mv + cash - principal,
                    CreatedAt = DateTime.UtcNow
                });
            var day1 = DateTime.Today.AddDays(-2);
            var day2 = DateTime.Today.AddDays(-1);
            Add(day1, "招行", 10000m, 40000m, 50000m);
            Add(day1, "华泰", 6000m, 0m, 6000m);
            Add(day2, "招行", 11000m, 40000m, 50000m);
            Add(day2, "华泰", 6000m, 0m, 6000m);
        });
        var svc = NewService(factory);

        var series = await svc.GetSnapshotsAsync(30);
        var pts = series.Points.ToList();

        Assert.Equal(2, pts.Count);
        Assert.Equal(56000m, pts[0].Equity);        // 50000 + 6000
        Assert.Equal(0m, pts[0].RealReturnPct);      // 资产 = 本金
        Assert.Equal(57000m, pts[1].Equity);
        Assert.Equal(57000m - 56000m, pts[1].RealProfit);
        Assert.Equal(1000m / 56000m * 100m, pts[1].DayChangePct);
        Assert.True(pts[1].RealReturnPct > 0);
        Assert.Equal(DateTime.Today.AddDays(-2), series.FirstDate);
    }

    [Fact]
    public async Task Portfolio_ClearedAccountStillListed_WithCashAndPrincipal()
    {
        // 清仓后账户从持仓里消失，但钱和本金还在：账户汇总必须继续列出它，否则总资产里少了现金
        var factory = await NewDbAsync(db =>
        {
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 40000m, UpdatedAt = DateTime.UtcNow });
            db.StockCapitalFlows.Add(new StockCapitalFlow
            {
                Account = "招行", Type = "deposit", Amount = 50000m, FlowDate = DateTime.Today,
                CreatedAt = DateTime.UtcNow
            });
            db.StockCapitalFlows.Add(new StockCapitalFlow
            {
                Account = "招行", Type = "withdraw", Amount = 10000m, FlowDate = DateTime.Today,
                CreatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var portfolio = await svc.GetPortfolioAsync();

        Assert.Empty(portfolio.Holdings);
        Assert.Equal(40000m, portfolio.TotalAssets);
        Assert.Equal(40000m, portfolio.TotalPrincipal);
        var account = Assert.Single(portfolio.Accounts);
        Assert.Equal("招行", account.Account);
        Assert.Equal(0, account.HoldingsCount);
        Assert.Equal(40000m, account.Cash);
        Assert.Equal(40000m, account.Principal);
        Assert.Equal(0m, account.RealProfit);
    }

    [Fact]
    public async Task DeleteSnapshot_OnlyThatDate()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockDailySnapshots.Add(new StockDailySnapshot
            {
                SnapshotDate = DateTime.Today, Account = "招行", Equity = 1m, CreatedAt = DateTime.UtcNow
            });
            db.StockDailySnapshots.Add(new StockDailySnapshot
            {
                SnapshotDate = DateTime.Today.AddDays(-1), Account = "招行", Equity = 2m, CreatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var result = await svc.DeleteSnapshotAsync(DateTime.Today);

        Assert.True(result.Success);
        using var check = factory.CreateDbContext();
        var left = await check.StockDailySnapshots.ToListAsync();
        Assert.Equal(DateTime.Today.AddDays(-1), Assert.Single(left).SnapshotDate);
    }

    [Fact]
    public async Task TakeSnapshot_NoData_IsSkipped()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var result = await svc.TakeSnapshotAsync();

        Assert.False(result.Success);
        using var db = factory.CreateDbContext();
        Assert.Empty(await db.StockDailySnapshots.ToListAsync());
    }

    [Fact]
    public async Task TakeSnapshot_AlsoWritesRuleSignals()
    {
        // 集中度超 40% 的持仓 → 信号应落成 reduce，供事后复盘
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 1000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = NewService(factory);

        await svc.TakeSnapshotAsync();

        using var check = factory.CreateDbContext();
        var signal = Assert.Single(await check.StockRuleSignals.ToListAsync());
        Assert.Equal("600036", signal.Code);
        Assert.Equal("reduce", signal.Action);
        Assert.Contains("超过 40%", signal.Alert);
        Assert.Equal(DateTime.Today, signal.SignalDate);
    }

    [Fact]
    public async Task Performance_ExcludesNetFlowAndMeasuresDrawdown()
    {
        var factory = await NewDbAsync(db =>
        {
            void Snap(int daysAgo, decimal equity, decimal principal) =>
                db.StockDailySnapshots.Add(new StockDailySnapshot
                {
                    SnapshotDate = DateTime.Today.AddDays(-daysAgo), Account = "招行", HoldingCount = 1,
                    Equity = equity, Principal = principal, RealProfit = equity - principal,
                    CreatedAt = DateTime.UtcNow
                });
            // 期初 5 万 → 涨到 5.5 万 → 回落 5.2 万（回撤 5.45%）→ 期末 5.3 万
            Snap(10, 50000m, 50000m);
            Snap(6, 55000m, 50000m);
            Snap(3, 52000m, 50000m);
            Snap(0, 53000m, 50000m);
            db.StockCapitalFlows.Add(new StockCapitalFlow
            {
                Account = "招行", Type = "deposit", Amount = 2000m, FlowDate = DateTime.Today.AddDays(-4),
                CreatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var perf = await svc.GetPerformanceAsync();
        var all = perf.Periods.Single(p => p.Days == 0);

        Assert.Equal(50000m, all.StartEquity);
        Assert.Equal(53000m, all.EndEquity);
        Assert.Equal(2000m, all.NetFlow);
        Assert.Equal(1000m, all.Profit);           // 53000 − 50000 − 2000
        Assert.Equal(Math.Round(1000m / 51000m * 100m, 6), Math.Round(all.ReturnPct, 6));
        // 回撤改在「净值指数」上算（第十七轮）：入金 2000 不算涨，所以 55000 → 52000 里真正的策略回撤是
        // 55000 → 50000（剔除 2000 入金）= 5000/55000；旧算法用原始资产会算成 3000/55000 = 5.45%，把亏损算小了。
        Assert.Equal(Math.Round(5000m / 55000m * 100m, 6), Math.Round(all.MaxDrawdownPct, 6));
        // TWR：1.0 → 1.1（持平到 -6）→ (52000−2000)/55000 → 53000/52000 ⇒ 约 +1.92%
        Assert.Equal(Math.Round((55000m / 50000m * ((52000m - 2000m) / 55000m) * (53000m / 52000m) - 1m) * 100m, 6),
            Math.Round(all.TwrPct, 6));
        Assert.Equal(4, all.PointCount);
    }

    [Fact]
    public void FeeMath_HonoursMinCommissionAndRates()
    {
        var free = new StockFeeSettings { CommissionRate = 0.00025m, MinCommission = 0m, TransferFeeRate = 0.00001m, StampDutyRate = 0.0005m };
        // 买 1 万：佣金 2.5 + 过户 0.1 = 2.6（免 5 券商不再补到 5）
        Assert.Equal(2.6m, StockFeeMath.BuyFee(free, 10000m));
        // 卖 1 万：2.5 + 0.1 + 5（印花税）= 7.6
        Assert.Equal(7.6m, StockFeeMath.SellFee(free, 10000m));

        var defaultFee = new StockFeeSettings();
        Assert.Equal(5.1m, StockFeeMath.BuyFee(defaultFee, 10000m));
        Assert.Equal(10.1m, StockFeeMath.SellFee(defaultFee, 10000m));

        // ETF 免印花税
        var etf = new StockFeeSettings { StampDutyRate = 0m };
        Assert.Equal(StockFeeMath.BuyFee(etf, 10000m), StockFeeMath.SellFee(etf, 10000m));
    }

    [Fact]
    public void ApplyRules_MinTicketThreshold_IsConfigurable()
    {
        var row = new StockHoldingDto { MarketValue = 8000m, Weight = 0.1m, HasQuote = false };

        StockPortfolioService.ApplyRules(row, 1, false, 5000m);
        Assert.DoesNotContain(row.Alerts, a => a.Contains("最低佣金"));

        var row2 = new StockHoldingDto { MarketValue = 8000m, Weight = 0.1m, HasQuote = false };
        StockPortfolioService.ApplyRules(row2, 1, false, 10000m);
        Assert.Contains(row2.Alerts, a => a.Contains("最低佣金"));
    }

    [Fact]
    public void ApplyRules_MinCommissionHint_UsesConfiguredFee()
    {
        var row = new StockHoldingDto { MarketValue = 8000m, Weight = 0.1m, HasQuote = false };
        StockPortfolioService.ApplyRules(row, 1, false, 10000m, 10m);

        // 市值 8000、最低佣金 10 元 → 0.125%，提示不得再写死 5 元
        var hint = Assert.Single(row.Alerts, a => a.Contains("最低佣金"));
        Assert.Contains("10.00", hint);
        Assert.Contains("0.13%", hint);
    }

    // ---- 盘中补记：持仓/现金相对最近一次快照是否变化（只读库、不拉行情）----

    private static void SeedOneHolding(FamilyDbContext db, decimal shares = 1000m, decimal cash = 0m)
    {
        db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = shares, CostPrice = 10m, Account = "招行",
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        if (cash > 0)
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = cash, UpdatedAt = DateTime.UtcNow });
    }

    private static void SeedMatchingSnapshot(FamilyDbContext db, decimal shares = 1000m, decimal cash = 0m)
    {
        db.StockDailySnapshots.Add(new StockDailySnapshot
        {
            SnapshotDate = DateTime.Today.AddDays(-1), Account = "招行", HoldingCount = 1, CostValue = shares * 10m,
            MarketValue = shares * 10m, Cash = cash, Equity = shares * 10m + cash, Principal = 0m, RealProfit = 0m,
            CreatedAt = DateTime.UtcNow.AddDays(-1)
        });
        db.StockSnapshotHoldings.Add(new StockSnapshotHolding
        {
            SnapshotDate = DateTime.Today.AddDays(-1), Account = "招行", Code = "600036", Name = "招商银行",
            Shares = shares, CostPrice = 10m, Price = 10m, MarketValue = shares * 10m, CreatedAt = DateTime.UtcNow.AddDays(-1)
        });
    }

    [Fact]
    public async Task HasHoldingsChanged_TrueWhenNoSnapshotYet()
    {
        var factory = await NewDbAsync(db => SeedOneHolding(db));
        var svc = NewService(factory);

        Assert.True(await svc.HasHoldingsChangedAsync());
    }

    [Fact]
    public async Task HasHoldingsChanged_FalseWhenMatchesLastSnapshot()
    {
        var factory = await NewDbAsync(db =>
        {
            SeedOneHolding(db, 1000m, 5000m);
            SeedMatchingSnapshot(db, 1000m, 5000m);
        });
        var svc = NewService(factory);

        Assert.False(await svc.HasHoldingsChangedAsync());
    }

    [Fact]
    public async Task HasHoldingsChanged_TrueWhenSharesOrCashDiffer()
    {
        var sharesChanged = await NewDbAsync(db =>
        {
            SeedOneHolding(db, 1200m);
            SeedMatchingSnapshot(db, 1000m, 0m);
        });
        Assert.True(await NewService(sharesChanged).HasHoldingsChangedAsync());

        var cashChanged = await NewDbAsync(db =>
        {
            SeedOneHolding(db, 1000m, 8000m);
            SeedMatchingSnapshot(db, 1000m, 5000m);
        });
        Assert.True(await NewService(cashChanged).HasHoldingsChangedAsync());
    }

    [Fact]
    public async Task GetSnapshotCreatedAt_ReturnsNullBeforeAnySnapshot()
    {
        var factory = await NewDbAsync(db => SeedOneHolding(db));
        var svc = NewService(factory);

        Assert.Null(await svc.GetSnapshotCreatedAtAsync(DateTime.Today));
    }
}
