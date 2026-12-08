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
    public async Task Portfolio_WithoutCash_KeepsLegacyMarketValueWeight()
    {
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
}
