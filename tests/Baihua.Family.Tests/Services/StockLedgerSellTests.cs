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
/// 卖出费用口径的金额级回归：佣金（万2.5 最低 5 元）+ 过户费 0.001% + 印花税 0.05%，
/// 已实现盈亏 =（卖出价 − 成本价）× 数量 − 费用，逐项断言到分。
/// </summary>
public class StockLedgerSellTests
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

    [Fact]
    public async Task Sell_FeeAndRealizedPnl_AmountLevel()
    {
        var factory = await NewDbAsync();
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        await svc.AddAsync(new StockHoldingRequest
        {
            Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 40m, Account = "招行"
        });

        // 卖 500 股 @45：成交额 22500 → 佣金 5.625 + 过户 0.225 + 印花税 11.25 = 费用 17.10
        // 已实现盈亏 = (45 − 40) × 500 − 17.10 = 2482.90
        var sell = await svc.SellAsync(new StockSellRequest
        {
            Code = "600036", Shares = 500m, Price = 45m, Account = "招行"
        });

        Assert.True(sell.Success);

        using var db = factory.CreateDbContext();
        // AddAsync 买入本身也会写一条 buy 流水，这里只核对 sell 那条
        var trade = await db.StockTrades.SingleAsync(t => t.Side == "sell");
        Assert.Equal("sell", trade.Side);
        Assert.Equal("招行", trade.Account);
        Assert.Equal(500m, trade.Shares);
        Assert.Equal(45m, trade.Price);
        Assert.Equal(17.1m, trade.Fee);
        Assert.Equal(2482.9m, trade.RealizedPnl);

        var holding = await db.StockHoldings.SingleAsync();
        Assert.Equal(500m, holding.Shares);
    }

    [Fact]
    public async Task Sell_ExplicitFee_OverridesEstimate()
    {
        var factory = await NewDbAsync();
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        await svc.AddAsync(new StockHoldingRequest
        {
            Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 40m, Account = "招行"
        });

        // 券商对账单给了实际费用：按实际值入账，不用估算
        var sell = await svc.SellAsync(new StockSellRequest
        {
            Code = "600036", Shares = 500m, Price = 45m, Fee = 20m, Account = "招行"
        });

        Assert.True(sell.Success);
        using var db = factory.CreateDbContext();
        var trade = await db.StockTrades.SingleAsync(t => t.Side == "sell");
        Assert.Equal(20m, trade.Fee);
        Assert.Equal(2480m, trade.RealizedPnl);
    }
}
