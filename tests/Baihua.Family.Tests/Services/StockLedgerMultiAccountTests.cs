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
/// 多账户数据库交互回归：同一代码可在不同账户分别持有，录入/导入共存、卖出按账户定位。
/// </summary>
public class StockLedgerMultiAccountTests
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

    private static StockHoldingRequest Buy(string account, decimal shares, decimal cost) => new()
    {
        Code = "600036", Name = "招商银行", Shares = shares, CostPrice = cost, Account = account
    };

    [Fact]
    public async Task Add_SameCodeDifferentAccount_Coexists()
    {
        var factory = await NewDbAsync();
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);

        Assert.True((await svc.AddAsync(Buy("招行", 1000m, 40m))).Success);
        Assert.True((await svc.AddAsync(Buy("华泰", 500m, 42m))).Success);

        using var db = factory.CreateDbContext();
        var rows = await db.StockHoldings.Where(h => h.Code == "600036").ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(1000m, rows.Single(h => h.Account == "招行").Shares);
        Assert.Equal(500m, rows.Single(h => h.Account == "华泰").Shares);
    }

    [Fact]
    public async Task Sell_ByAccount_OnlyReducesThatAccount()
    {
        var factory = await NewDbAsync();
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        await svc.AddAsync(Buy("招行", 1000m, 40m));
        await svc.AddAsync(Buy("华泰", 500m, 42m));

        var sell = await svc.SellAsync(new StockSellRequest
        {
            Code = "600036", Shares = 500m, Price = 45m, Account = "华泰"
        });
        Assert.True(sell.Success);

        using var db = factory.CreateDbContext();
        var rows = await db.StockHoldings.Where(h => h.Code == "600036").ToListAsync();
        Assert.Single(rows);                       // 华泰清仓删除，招行仍在
        Assert.Equal("招行", rows[0].Account);
        Assert.Equal(1000m, rows[0].Shares);
    }

    [Fact]
    public async Task Import_SameCodeDifferentAccount_Coexists()
    {
        var factory = await NewDbAsync();
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        await svc.AddAsync(Buy("招行", 1000m, 40m));

        var text = "证券代码\t证券名称\t股票余额\t可用余额\t冻结数量\t成本价\t市价\n" +
                   "600036\t招商银行\t2000\t2000\t0\t45.00\t46.00";
        var result = await svc.ImportAsync(new StockImportRequest { Text = text, Account = "华泰" });
        Assert.True(result.Success);
        Assert.Equal(1, result.Imported);

        using var db = factory.CreateDbContext();
        var rows = await db.StockHoldings.Where(h => h.Code == "600036").ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(1000m, rows.Single(h => h.Account == "招行").Shares);
        Assert.Equal(2000m, rows.Single(h => h.Account == "华泰").Shares);
    }
}