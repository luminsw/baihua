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
/// 账户可用现金（权重分母 = 持仓市值 + 现金）：录入/清除 + 组合口径回归。
/// 行情源传 null（拉取会抛异常并被服务降级为成本口径），因此市值 = 数量 × 成本价，结果可精确断言。
/// </summary>
public class StockLedgerCashTests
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

    [Fact]
    public async Task SetCash_UpsertsThenOverwrites()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        Assert.True((await svc.SetCashAsync(new StockCashRequest { Account = "招行", Cash = 50000m })).Success);
        Assert.True((await svc.SetCashAsync(new StockCashRequest { Account = "招行", Cash = 20000m })).Success);

        using var db = factory.CreateDbContext();
        var row = await db.StockAccountCashes.SingleAsync();
        Assert.Equal(20000m, row.Cash);
        Assert.Equal("招行", row.Account);
    }

    [Fact]
    public async Task SetCash_Zero_ClearsRecord()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.SetCashAsync(new StockCashRequest { Account = "招行", Cash = 50000m });

        var result = await svc.SetCashAsync(new StockCashRequest { Account = "招行", Cash = 0m });

        Assert.True(result.Success);
        Assert.Empty(await svc.GetCashesAsync());
        using var db = factory.CreateDbContext();
        Assert.Empty(await db.StockAccountCashes.ToListAsync());
    }

    [Fact]
    public async Task SetCash_Negative_IsRejected()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var result = await svc.SetCashAsync(new StockCashRequest { Account = "招行", Cash = -1m });

        Assert.False(result.Success);
        Assert.Empty(await svc.GetCashesAsync());
    }

    [Fact]
    public async Task Portfolio_WithCash_WeightsAgainstTotalAssets()
    {
        // 5 万本金场景：1 万股票 + 4 万现金 → 权重 20%，不判超配
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 40000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = NewService(factory);

        var portfolio = await svc.GetPortfolioAsync();

        Assert.True(portfolio.CashRecorded);
        Assert.Equal(40000m, portfolio.TotalCash);
        Assert.Equal(10000m, portfolio.TotalMarketValue);
        Assert.Equal(50000m, portfolio.TotalAssets);
        Assert.Equal(0.2m, portfolio.PositionRatio);
        var row = Assert.Single(portfolio.Holdings);
        Assert.Equal(0.2m, row.Weight);
        Assert.Equal("hold", row.Action);
    }

    [Fact]
    public async Task Portfolio_WithCash_SingleHoldingOverWeight_TriggersReduce()
    {
        // 现金只留 1000、持仓 10000 → 权重 90.9%，即使只有 1 只也应判超配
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

        var portfolio = await svc.GetPortfolioAsync();

        var row = Assert.Single(portfolio.Holdings);
        Assert.Equal(0.9091m, Math.Round(row.Weight, 4));
        Assert.Equal("reduce", row.Action);
        Assert.Equal(11000m, portfolio.TotalAssets);
        Assert.Contains(portfolio.Warnings, w => w.Contains("仓位"));
    }

    [Fact]
    public async Task Portfolio_WithoutCash_KeepsLegacyMarketValueWeight()    {
        // 没有现金记录：单只权重仍是 100%，但走 ≥3 只前置 → 不误报
        var factory = await NewDbAsync(db =>
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            }));
        var svc = NewService(factory);

        var portfolio = await svc.GetPortfolioAsync();

        Assert.False(portfolio.CashRecorded);
        Assert.Equal(10000m, portfolio.TotalAssets);
        var row = Assert.Single(portfolio.Holdings);
        Assert.Equal(1m, row.Weight);
        Assert.Equal("hold", row.Action);
    }

    [Fact]
    public async Task Portfolio_MultipleAccounts_WeightsArePerAccount()
    {
        // 招行：1 万股票 + 4 万现金 → 20%；华泰：1 万股票、没记现金 → 100%（但只有 1 只，走前置不报）
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockHoldings.Add(new StockHolding
            {
                Code = "000858", Name = "五粮液", Shares = 100m, CostPrice = 100m, Account = "华泰",
                OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 40000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = NewService(factory);

        var portfolio = await svc.GetPortfolioAsync();

        Assert.Equal(2, portfolio.Accounts.Count);
        var cmb = portfolio.Accounts.Single(a => a.Account == "招行");
        Assert.Equal(0.2m, cmb.PositionRatio);
        Assert.Equal(50000m, cmb.Equity);
        var ht = portfolio.Accounts.Single(a => a.Account == "华泰");
        Assert.Equal(1m, ht.PositionRatio);
        Assert.False(ht.CashRecorded);

        Assert.Equal(0.2m, portfolio.Holdings.Single(h => h.Account == "招行").Weight);
        Assert.Equal(1m, portfolio.Holdings.Single(h => h.Account == "华泰").Weight);
        Assert.Equal(60000m, portfolio.TotalAssets);
    }

    [Fact]
    public async Task Dividend_AddsCashAndTrade()
    {
        var factory = await NewDbAsync(db =>
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 40m, Account = "招行",
                OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            }));
        var svc = NewService(factory);

        var result = await svc.RecordDividendAsync(new StockDividendRequest { Code = "600036", Account = "招行", Amount = 2000m });

        Assert.True(result.Success);
        using var db = factory.CreateDbContext();
        var trade = await db.StockTrades.SingleAsync();
        Assert.Equal("dividend", trade.Side);
        Assert.Equal(2000m, trade.RealizedPnl);
        Assert.Equal(2m, trade.Price); // 每股分红 = 2000 / 1000
        var cash = await db.StockAccountCashes.SingleAsync();
        Assert.Equal(2000m, cash.Cash);
    }

    [Fact]
    public async Task Dividend_AccumulatesIntoExistingCash()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 40m, Account = "招行",
                OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 30000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = NewService(factory);

        await svc.RecordDividendAsync(new StockDividendRequest { Code = "600036", Account = "招行", Amount = 1500m });
        await svc.RecordDividendAsync(new StockDividendRequest { Code = "600036", Account = "招行", Amount = 500m });

        using var db = factory.CreateDbContext();
        Assert.Equal(32000m, (await db.StockAccountCashes.SingleAsync()).Cash);
        Assert.Equal(2, (await db.StockTrades.ToListAsync()).Count);
    }

    [Fact]
    public async Task Dividend_InvalidAmount_Rejected()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var result = await svc.RecordDividendAsync(new StockDividendRequest { Code = "600036", Account = "招行", Amount = 0m });

        Assert.False(result.Success);
        using var db = factory.CreateDbContext();
        Assert.Empty(await db.StockTrades.ToListAsync());
        Assert.Empty(await db.StockAccountCashes.ToListAsync());
    }
}
