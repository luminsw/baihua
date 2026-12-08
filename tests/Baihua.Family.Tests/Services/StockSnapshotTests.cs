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
}
