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
/// 第二轮 review P0 的回归：零股卖出、覆盖导入保留建仓日、跨账户导入告警。
/// </summary>
public class StockLedgerZeroLotAndReplaceTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbWithAsync(Action<FamilyDbContext> seed)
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

    private static StockHolding Holding(string code, decimal shares, decimal cost, string account, DateTime openDate)
        => new()
        {
            Code = code, Name = "招商银行", Shares = shares, CostPrice = cost, Account = account,
            OpenDate = openDate, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };

    private const string Header = "证券代码\t证券名称\t股票余额\t可用余额\t冻结数量\t成本价\t市价";

    [Fact]
    public async Task Sell_ZeroLotShares_IsAllowed()
    {
        // 导入/送股会带来零股（1037 股），以前被「100 整数倍」拦住，永远卖不掉
        var factory = await NewDbWithAsync(db =>
            db.StockHoldings.Add(Holding("600036", 1037m, 40m, "招行", DateTime.Today)));
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);

        var sell = await svc.SellAsync(new StockSellRequest
        {
            Code = "600036", Account = "招行", Shares = 37m, Price = 45m
        });

        Assert.True(sell.Success);
        using var verify = factory.CreateDbContext();
        Assert.Equal(1000m, (await verify.StockHoldings.SingleAsync()).Shares);
        var trade = await verify.StockTrades.SingleAsync(t => t.Side == "sell");
        Assert.Equal(37m, trade.Shares);
    }

    [Fact]
    public async Task Sell_ZeroLotHolding_CanBeFullyCleared()
    {
        var factory = await NewDbWithAsync(db =>
            db.StockHoldings.Add(Holding("600036", 137m, 40m, "招行", DateTime.Today)));
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);

        var sell = await svc.SellAsync(new StockSellRequest
        {
            Code = "600036", Account = "招行", Shares = 137m, Price = 45m
        });

        Assert.True(sell.Success);
        using var verify = factory.CreateDbContext();
        Assert.Empty(await verify.StockHoldings.ToListAsync());
    }

    [Fact]
    public async Task Import_Replace_KeepsOpenDate()
    {
        // 长期持仓反复覆盖导入，建仓日不能被重置成导入当天
        var openDate = new DateTime(2024, 1, 5);
        var factory = await NewDbWithAsync(db =>
            db.StockHoldings.Add(Holding("600036", 1000m, 40m, "招行", openDate)));
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);

        var text = Header + "\n600036\t招商银行\t2000\t2000\t0\t45.00\t46.00";
        var result = await svc.ImportAsync(new StockImportRequest { Text = text, Replace = true, Account = "招行" });

        Assert.True(result.Success);
        using var verify = factory.CreateDbContext();
        var holding = await verify.StockHoldings.SingleAsync();
        Assert.Equal(2000m, holding.Shares);
        Assert.Equal(45.00m, holding.CostPrice);
        Assert.Equal(openDate, holding.OpenDate);
    }

    [Fact]
    public async Task Import_Replace_StillRemovesCodesAbsentFromSnapshot()
    {
        var factory = await NewDbWithAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 40m, "招行", new DateTime(2024, 1, 5)));
            db.StockHoldings.Add(Holding("000858", 100m, 30m, "招行", new DateTime(2024, 2, 5)));
        });
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);

        var text = Header + "\n600036\t招商银行\t2000\t2000\t0\t45.00\t46.00";
        await svc.ImportAsync(new StockImportRequest { Text = text, Replace = true, Account = "招行" });

        using var verify = factory.CreateDbContext();
        var rows = await verify.StockHoldings.ToListAsync();
        Assert.Single(rows);
        Assert.Equal("600036", rows[0].Code);
    }

    [Fact]
    public async Task Import_SameCodeOtherAccount_EmitsWarning()
    {
        // 招行已有 600036，再以华泰导入：合法但要提示「会多出一条、敞口翻倍」
        var factory = await NewDbWithAsync(db =>
            db.StockHoldings.Add(Holding("600036", 1000m, 40m, "招行", DateTime.Today)));
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);

        var text = Header + "\n600036\t招商银行\t2000\t2000\t0\t45.00\t46.00";
        var result = await svc.ImportAsync(new StockImportRequest { Text = text, Account = "华泰" });

        Assert.True(result.Success);
        Assert.Contains(result.Warnings, w => w.Contains("600036") && w.Contains("招行"));
        using var verify = factory.CreateDbContext();
        Assert.Equal(2, (await verify.StockHoldings.ToListAsync()).Count);
    }

    [Fact]
    public async Task Import_ZeroLot_GoesToWarningsNotErrors()
    {
        var factory = await NewDbWithAsync(_ => { });
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);

        var text = Header + "\n600036\t招商银行\t1037\t1037\t0\t45.00\t46.00";
        var result = await svc.ImportAsync(new StockImportRequest { Text = text, Account = "招行" });

        Assert.True(result.Success);
        Assert.Empty(result.Errors);
        Assert.Contains(result.Warnings, w => w.Contains("零股"));
        using var verify = factory.CreateDbContext();
        Assert.Equal(1037m, (await verify.StockHoldings.SingleAsync()).Shares);
    }
}
