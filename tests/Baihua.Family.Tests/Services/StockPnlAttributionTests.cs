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
/// 收益归因：真实收益（总资产 − 本金）应当等于「浮动 + 已实现 + 分红」。
/// 对不上就说明有收支没进账——这类差额不会报错，只会让「我到底赚了多少」长期对不准。
/// 测试里行情源为 null，市值按成本价估算（浮动盈亏 = 0），所以直接构造成本与现金即可断言。
/// </summary>
public class StockPnlAttributionTests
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

    private static StockHolding Holding(string code, decimal shares, decimal cost, string account = "招行")
        => new()
        {
            Code = code, Name = "测试股", Shares = shares, CostPrice = cost, Account = account,
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };

    private static StockAccountCash Cash(decimal amount, string account = "招行")
        => new() { Account = account, Cash = amount, UpdatedAt = DateTime.UtcNow };

    private static StockCapitalFlow Flow(decimal amount, string type = "deposit", string account = "招行")
        => new()
        {
            Account = account, Type = type, Amount = amount, FlowDate = DateTime.Today,
            Note = "", CreatedAt = DateTime.UtcNow
        };

    private static StockTrade Trade(string side, decimal shares, decimal price, decimal realized,
        decimal fee = 0m, string account = "招行", string code = "600036")
        => new()
        {
            Code = code, Account = account, Side = side, Shares = shares, Price = price,
            Fee = fee, RealizedPnl = realized, TradeDate = DateTime.Today, CreatedAt = DateTime.UtcNow
        };

    [Fact]
    public async Task NoTrades_NoDividend_VarianceZero_WhenPrincipalMatchesCost()
    {
        // 买入 10000 元（成本价含费），本金 10000，现金 0 → 总资产 10000，真实收益 0，浮动 0
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockAccountCashes.Add(Cash(0m));
            db.StockCapitalFlows.Add(Flow(10000m));
            db.StockTrades.Add(Trade("buy", 1000m, 10m, 0m));
        });
        var svc = NewService(factory);

        var r = await svc.GetPnlAttributionAsync();

        Assert.Equal(0m, r.Unrealized);
        Assert.Equal(0m, r.TotalPnl);
        Assert.Equal(0m, r.RealProfit);
        Assert.Equal(0m, r.Variance);
        Assert.Contains("对得上", r.Summary);
    }

    [Fact]
    public async Task SellRealized_IsCounted_AndKeepsVarianceZero()
    {
        // 买 1000@10，卖 400@12 无费用 → 已实现 800；剩余 600 股 @10，现金 4800
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 600m, 10m));
            db.StockAccountCashes.Add(Cash(4800m));
            db.StockCapitalFlows.Add(Flow(10000m));
            db.StockTrades.Add(Trade("buy", 1000m, 10m, 0m));
            db.StockTrades.Add(Trade("sell", 400m, 12m, 800m));
        });
        var svc = NewService(factory);

        var r = await svc.GetPnlAttributionAsync();

        Assert.Equal(800m, r.Realized);
        Assert.Equal(0m, r.Unrealized);          // 无行情，市值按成本
        // 真实收益 = (6000 + 4800) − 10000 = 800，与已实现一致
        Assert.Equal(800m, r.RealProfit);
        Assert.Equal(0m, r.Variance);
    }

    [Fact]
    public async Task Dividend_CountsSeparately_AndVarianceZero()
    {
        // 分红 200 入现金，成本与股数不变
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockAccountCashes.Add(Cash(200m));
            db.StockCapitalFlows.Add(Flow(10000m));
            db.StockTrades.Add(Trade("buy", 1000m, 10m, 0m));
            db.StockTrades.Add(Trade("dividend", 0m, 0m, 200m));
        });
        var svc = NewService(factory);

        var r = await svc.GetPnlAttributionAsync();

        Assert.Equal(200m, r.Dividend);
        Assert.Equal(200m, r.TotalPnl);
        Assert.Equal(200m, r.RealProfit);
        Assert.Equal(0m, r.Variance);
    }

    [Fact]
    public async Task MissingPrincipal_IsExplained_NotReportedAsBug()
    {
        // 有持仓、有市值（=成本 10000），但没记本金 → 比对无意义：差额记 0、单独说明，且不进汇总
        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 10m)));
        var svc = NewService(factory);

        var r = await svc.GetPnlAttributionAsync();

        Assert.Equal(0m, r.Variance);
        Assert.Equal(0m, r.RealProfit);
        Assert.Equal(0m, r.Principal);
        Assert.Equal(10000m, Assert.Single(r.Items).RealProfit);
        Assert.Contains("没记本金", Assert.Single(r.Items).Note);
        Assert.Contains("未参与差额", r.Summary);
        Assert.Contains("没记本金", r.Summary);
    }

    [Fact]
    public async Task MissingDividend_ShowsAsVariance_WithActionableNote()
    {
        // 现金比成本多 150（其实是分红到账），但分红流水没记 → 差额 150 会被点名
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockAccountCashes.Add(Cash(150m));
            db.StockCapitalFlows.Add(Flow(10000m));
            db.StockTrades.Add(Trade("buy", 1000m, 10m, 0m));
        });
        var svc = NewService(factory);

        var r = await svc.GetPnlAttributionAsync();

        Assert.Equal(-150m, r.Variance);
        Assert.Contains("分红", Assert.Single(r.Items).Note);
        Assert.Equal(1, r.Items.Count);
    }

    [Fact]
    public async Task MultiAccount_IsSplitPerAccount_AndSumsToTotals()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 800m, 10m, "招行"));
            db.StockHoldings.Add(Holding("000001", 500m, 12m, "华泰"));
            db.StockAccountCashes.Add(Cash(3000m, "招行"));
            db.StockAccountCashes.Add(Cash(0m, "华泰"));
            db.StockCapitalFlows.Add(Flow(10000m, "deposit", "招行"));
            db.StockCapitalFlows.Add(Flow(6000m, "deposit", "华泰"));
            db.StockTrades.Add(Trade("buy", 1000m, 10m, 0m, account: "招行"));
            db.StockTrades.Add(Trade("sell", 200m, 15m, 1000m, account: "招行"));
        });
        var svc = NewService(factory);

        var r = await svc.GetPnlAttributionAsync();

        Assert.Equal(2, r.Items.Count);
        var cmb = Assert.Single(r.Items, i => i.Account == "招行");
        // 招行：剩 800 股 @10 = 8000 成本，现金 (10000−10000)+200×15=3000 → 资产 11000，本金 10000，真实收益 1000
        Assert.Equal(8000m + 3000m - 10000m, cmb.RealProfit);
        Assert.Equal(1000m, cmb.Realized);
        Assert.Equal(0m, cmb.Variance);
        // 华泰：无卖出、无分红 → 0
        Assert.Equal(0m, Assert.Single(r.Items, i => i.Account == "华泰").Variance);
        Assert.Equal(r.Items.Sum(i => i.TotalPnl), r.TotalPnl);
        Assert.Equal(r.Items.Sum(i => i.Variance), r.Variance);
    }
}
