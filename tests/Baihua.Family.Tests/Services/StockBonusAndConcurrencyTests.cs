using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 第九轮：送股/转增/配股登记 + 卖出并发防护。
/// </summary>
public class StockBonusAndConcurrencyTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync(Action<FamilyDbContext> seed)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            seed(db);
            await db.SaveChangesAsync();
        }
        return factory;
    }

    private static StockPortfolioService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    private static StockHolding Holding(string code, decimal shares, decimal cost, string account = "招行")
        => new()
        {
            Code = code, Name = code, Shares = shares, CostPrice = cost, Account = account,
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };

    // ---------- 送股 / 转增 ----------

    [Fact]
    public async Task Bonus_Gift_KeepsTotalCostAndDilutesUnitCost()
    {
        // 1000 股 @ 10 元（总额 1 万），送 100 股 → 1100 股，成本价 9.09，总额仍 1 万
        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 10m)));
        var svc = NewService(factory);

        var result = await svc.RecordBonusAsync(new StockBonusRequest { Code = "600036", Account = "招行", Shares = 100m, Price = 0m });

        Assert.True(result.Success);
        using var verify = factory.CreateDbContext();
        var h = await verify.StockHoldings.SingleAsync();
        Assert.Equal(1100m, h.Shares);
        Assert.Equal(9.090909m, h.CostPrice);
        Assert.Equal(10000m, decimal.Round(h.CostPrice * h.Shares, 2));
        // 送股写 bonus 流水，不花钱
        var trade = await verify.StockTrades.SingleAsync();
        Assert.Equal("bonus", trade.Side);
        Assert.Equal(100m, trade.Shares);
        Assert.Equal(0m, trade.Price);
        // 现金不动
        Assert.Empty(await verify.StockAccountCashes.ToListAsync());
    }

    [Fact]
    public async Task Bonus_OddShares_Allowed()
    {
        // 送股可能产生零股：33 股必须能登记
        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 10m)));
        var svc = NewService(factory);

        var result = await svc.RecordBonusAsync(new StockBonusRequest { Code = "600036", Account = "招行", Shares = 33m });

        Assert.True(result.Success);
        using var verify = factory.CreateDbContext();
        Assert.Equal(1033m, (await verify.StockHoldings.SingleAsync()).Shares);
    }

    [Fact]
    public async Task Bonus_NoHolding_Fails()
    {
        var factory = await NewDbAsync(_ => { });
        var svc = NewService(factory);

        var result = await svc.RecordBonusAsync(new StockBonusRequest { Code = "600036", Account = "招行", Shares = 100m });

        Assert.False(result.Success);
        Assert.Contains("先录入持仓", result.Message);
    }

    // ---------- 配股 ----------

    [Fact]
    public async Task Rights_CostIncludesPayment_AndCashIsDeducted()
    {
        // 1000 股 @ 10 元 + 现金 5 万，配股 100 股 @ 8 元 → 花费 800 计入成本，现金 -800
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 50000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = NewService(factory);

        var result = await svc.RecordBonusAsync(new StockBonusRequest { Code = "600036", Account = "招行", Shares = 100m, Price = 8m });

        Assert.True(result.Success);
        Assert.Contains("配股", result.Message);
        using var verify = factory.CreateDbContext();
        var h = await verify.StockHoldings.SingleAsync();
        Assert.Equal(1100m, h.Shares);
        // (1000×10 + 100×8) / 1100 = 9.8182
        Assert.Equal(10800m, decimal.Round(h.CostPrice * h.Shares, 2));
        Assert.Equal(49200m, (await verify.StockAccountCashes.SingleAsync()).Cash);
        Assert.Equal("rights", (await verify.StockTrades.SingleAsync()).Side);
    }

    [Fact]
    public async Task Rights_WithoutCashRecord_DoesNotCreateNegativeCash()
    {
        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 10m, "华泰")));
        var svc = NewService(factory);

        var result = await svc.RecordBonusAsync(new StockBonusRequest { Code = "600036", Account = "华泰", Shares = 100m, Price = 8m });

        Assert.True(result.Success);
        using var verify = factory.CreateDbContext();
        Assert.Equal(1100m, (await verify.StockHoldings.SingleAsync()).Shares);
        Assert.Empty(await verify.StockAccountCashes.ToListAsync());   // 没记现金的账户不动
    }

    // ---------- 卖出并发 ----------

    [Fact]
    public async Task Sell_TwiceConcurrently_OnlyOneSucceeds()
    {
        // 文件库（多个连接）+ 1000 股，两个请求同时各卖 600：必须只有一个成功，不能超卖
        var path = Path.Combine(Path.GetTempPath(), $"bh-stock-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<FamilyDbContext>()
            .UseSqlite($"Data Source={path}")
            .Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        try
        {
            using (var db = factory.CreateDbContext())
            {
                await db.Database.EnsureCreatedAsync();
                db.StockHoldings.Add(Holding("600036", 1000m, 10m));
                await db.SaveChangesAsync();
            }

            var svc1 = NewService(factory);
            var svc2 = NewService(factory);
            var task1 = svc1.SellAsync(new StockSellRequest { Code = "600036", Account = "招行", Shares = 600m, Price = 12m });
            var task2 = svc2.SellAsync(new StockSellRequest { Code = "600036", Account = "招行", Shares = 600m, Price = 12m });
            var results = await Task.WhenAll(task1, task2);

            Assert.Equal(1, results.Count(r => r.Success));
            Assert.Equal(1, results.Count(r => !r.Success));

            using var verify = factory.CreateDbContext();
            var h = await verify.StockHoldings.FirstOrDefaultAsync(x => x.Code == "600036");
            Assert.NotNull(h);
            Assert.Equal(400m, h!.Shares);
            // 只有一笔 sell 流水
            Assert.Single(await verify.StockTrades.ToListAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { /* 忽略 */ }
        }
    }

    [Fact]
    public async Task Sell_ToZero_DeletesRow_AndSecondSellFails()
    {
        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 10m)));
        var svc = NewService(factory);

        var first = await svc.SellAsync(new StockSellRequest { Code = "600036", Account = "招行", Shares = 1000m, Price = 12m });
        Assert.True(first.Success);

        var second = await svc.SellAsync(new StockSellRequest { Code = "600036", Account = "招行", Shares = 1000m, Price = 12m });
        Assert.False(second.Success);

        using var verify = factory.CreateDbContext();
        Assert.Empty(await verify.StockHoldings.ToListAsync());
        Assert.Single(await verify.StockTrades.ToListAsync());
    }
}
