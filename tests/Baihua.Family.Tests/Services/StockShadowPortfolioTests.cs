using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 空仓的影子盘（刚建、或清仓后）也是有效组合：总资产 = 现金，收益 = 现金 − 本金。
/// 以前空仓分支提前 return，TotalEquity 留在 0，面板显示「总资产 0、现金 10 万」，
/// 快照还会把 0 资产写进 NAV。
/// </summary>
public class StockShadowPortfolioTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        return factory;
    }

    private static StockShadowService NewService(PooledDbContextFactory<FamilyDbContext> f)
        => new(f, null!, NullLogger<StockShadowService>.Instance, fees: null);

    [Fact]
    public async Task EmptyPortfolio_EquityEqualsCash_NotZero()
    {
        var svc = NewService(await NewDbAsync());

        var p = await svc.GetPortfolioAsync();

        Assert.Empty(p.Holdings);
        Assert.Equal(100_000m, p.TotalCash);
        Assert.Equal(p.TotalCash, p.TotalEquity);
        Assert.Equal(0m, p.TotalPnl);
        Assert.Equal(0m, p.TotalPnlPct);
    }

    [Fact]
    public async Task AfterSellingEverything_EquityStillEqualsCash()
    {
        var svc = NewService(await NewDbAsync());

        var buy = await svc.RecordTradeAsync(new StockShadowTradeRequest
        { Code = "600036", Side = "buy", Shares = 100m, Price = 10m });
        Assert.True(buy.Ok, buy.Error);

        var sell = await svc.RecordTradeAsync(new StockShadowTradeRequest
        { Code = "600036", Side = "sell", Shares = 100m, Price = 11m });
        Assert.True(sell.Ok, sell.Error);

        var p = await svc.GetPortfolioAsync();

        Assert.Empty(p.Holdings);
        Assert.Equal(p.TotalCash, p.TotalEquity);
        Assert.Equal(p.TotalEquity - p.InitialCapital, p.TotalPnl);
    }
}
