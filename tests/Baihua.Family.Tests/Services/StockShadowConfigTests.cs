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
/// 影子盘的配置、成交校验与规则判定必须和实盘同源：
/// 改本金不能抹掉已实现盈亏，规则信号必须跟着当前阈值走（否则验证的是一套旧规则），
/// 买入申报数量按板块校验（卖出零股放行）。
/// </summary>
public class StockShadowConfigTests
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

    private static Task<StockShadowResult> Buy(StockShadowService svc, string code, decimal shares, decimal price)
        => svc.RecordTradeAsync(new StockShadowTradeRequest { Code = code, Side = "buy", Shares = shares, Price = price });

    private static Task<StockShadowResult> Sell(StockShadowService svc, string code, decimal shares, decimal price)
        => svc.RecordTradeAsync(new StockShadowTradeRequest { Code = code, Side = "sell", Shares = shares, Price = price });

    [Fact]
    public async Task 未成交时改本金_现金对齐新本金()
    {
        var svc = NewService(await NewDbAsync());

        var result = await svc.UpdateConfigAsync(200_000m);

        Assert.True(result.Ok, result.Error);
        var config = await svc.GetConfigAsync();
        Assert.Equal(200_000m, config.InitialCapital);
        Assert.Equal(200_000m, config.Cash);
    }

    [Fact]
    public async Task 清仓后改本金_不动现金_保住已实现盈亏()
    {
        var svc = NewService(await NewDbAsync());
        await Buy(svc, "600036", 100m, 10m);
        await Sell(svc, "600036", 100m, 11m);
        var cashAfterLiquidation = (await svc.GetConfigAsync()).Cash;

        var result = await svc.UpdateConfigAsync(200_000m);

        Assert.True(result.Ok, result.Error);
        // 现金里含已实现盈亏，重置成新本金等于把历史盈亏抹掉、NAV 曲线当场断掉
        Assert.Equal(cashAfterLiquidation, (await svc.GetConfigAsync()).Cash);
        Assert.Equal(200_000m, (await svc.GetConfigAsync()).InitialCapital);
    }

    [Fact]
    public async Task 规则判定_跟随库里当前阈值()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        // 6 万市值 / 约 10 万总资产 ≈ 60%，超过默认 40% 单票上限
        await Buy(svc, "600036", 6000m, 10m);

        var withDefault = await svc.GetPortfolioAsync();
        Assert.Equal("reduce", withDefault.Holdings.Single().Action);

        using (var db = factory.CreateDbContext())
        {
            db.StockRuleSettings.Add(new StockRuleSetting { Id = 1, MaxSingleWeight = 0.90m });
            await db.SaveChangesAsync();
        }

        var withCustom = await svc.GetPortfolioAsync();
        Assert.Equal("hold", withCustom.Holdings.Single().Action);
    }

    [Fact]
    public async Task 买入按板块校验申报数量()
    {
        var svc = NewService(await NewDbAsync());

        var result = await Buy(svc, "600036", 150m, 10m);

        Assert.False(result.Ok);
        Assert.Contains("100", result.Error);
        Assert.Equal(100_000m, (await svc.GetConfigAsync()).Cash);
    }

    [Fact]
    public async Task 卖出零股不受整手限制()
    {
        var svc = NewService(await NewDbAsync());
        await Buy(svc, "600036", 100m, 10m);

        var result = await Sell(svc, "600036", 37m, 11m);

        Assert.True(result.Ok, result.Error);
    }
}
