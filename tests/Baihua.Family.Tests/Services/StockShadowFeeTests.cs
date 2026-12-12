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
/// 影子盘必须按真实费率扣费：不扣费的影子盘会让每个策略都跑赢真实账本，
/// 「零风险前向验证策略」这个唯一用途就失效了。
/// 费用体现在现金与已实现盈亏里（影子盘成交表没有单独的 Fee 列）。
/// </summary>
public class StockShadowFeeTests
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

    /// <summary>
    /// 费率服务传 null → 回落 <see cref="StockFeeSettings"/> 默认口径
    /// （万 2.5 / 最低 5 元 / 过户费 0.001% / 卖出印花税 0.05%），
    /// 避免单测去读本机 stock-fees.json、与用户设置耦合。
    /// </summary>
    private static StockShadowService NewService(PooledDbContextFactory<FamilyDbContext> f)
        => new(f, null!, NullLogger<StockShadowService>.Instance, fees: null);

    private static async Task<decimal> CashAsync(StockShadowService svc)
        => (await svc.GetConfigAsync()).Cash;

    private static Task<StockShadowResult> Buy(StockShadowService svc, string code, decimal shares, decimal price)
        => svc.RecordTradeAsync(new StockShadowTradeRequest { Code = code, Side = "buy", Shares = shares, Price = price });

    private static Task<StockShadowResult> Sell(StockShadowService svc, string code, decimal shares, decimal price)
        => svc.RecordTradeAsync(new StockShadowTradeRequest { Code = code, Side = "sell", Shares = shares, Price = price });

    [Fact]
    public async Task A股买入_扣佣金与过户费()
    {
        var svc = NewService(await NewDbAsync());

        var result = await Buy(svc, "600036", 100m, 10m);

        Assert.True(result.Ok, result.Error);
        // 1000 元：佣金 max(5, 1000×0.025%) = 5 元 + 过户费 1000×0.001% = 0.01 元
        Assert.Equal(100_000m - 1000m - 5.01m, await CashAsync(svc));
    }

    [Fact]
    public async Task A股卖出_扣印花税与佣金_并计入已实现盈亏()
    {
        var svc = NewService(await NewDbAsync());
        await Buy(svc, "600036", 100m, 10m);

        var result = await Sell(svc, "600036", 100m, 11m);

        Assert.True(result.Ok, result.Error);
        // 1100 元：佣金 max(5, 0.275)=5 + 过户费 0.011 + 印花税 0.55 = 5.561
        var sellFee = 5m + 0.011m + 0.55m;
        Assert.Equal(100_000m - 1005.01m + 1100m - sellFee, await CashAsync(svc));

        var trade = (await svc.GetTradesAsync()).First(t => t.Side == "sell");
        // 价差 100 元 − 买入费（已进货价）− 卖出费；不扣费时这里会是 100，比真实账本虚高
        Assert.Equal(100m - 5.01m - sellFee, trade.RealizedPnl);
    }

    [Fact]
    public async Task ETF_免印花税与过户费_只扣佣金()
    {
        var svc = NewService(await NewDbAsync());

        await Buy(svc, "510300", 1000m, 4m);
        // 4000 元：佣金 5 元，ETF 无过户费无印花税
        Assert.Equal(100_000m - 4000m - 5m, await CashAsync(svc));

        await Sell(svc, "510300", 1000m, 4.1m);
        // 4100 元：佣金 max(5, 1.025)=5，仍无印花税
        Assert.Equal(100_000m - 4000m - 5m + 4100m - 5m, await CashAsync(svc));

        var trade = (await svc.GetTradesAsync()).First(t => t.Side == "sell");
        // 买入费 5 元已进摊薄成本，卖出费 5 元从已实现盈亏里扣
        Assert.Equal(100m - 5m - 5m, trade.RealizedPnl);
    }

    [Fact]
    public async Task 现金不足时按含费用金额拒绝()
    {
        var svc = NewService(await NewDbAsync());

        // 10 万本金正好买 10 万：不含费用时刚好够，含 26 元费用就不够了
        var result = await Buy(svc, "600036", 10_000m, 10m);

        Assert.False(result.Ok);
        Assert.Contains("现金不足", result.Error);
        Assert.Equal(100_000m, await CashAsync(svc));   // 未改动
    }
}
