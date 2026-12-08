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
/// 粘贴导入的数据库交互回归（纯函数 Parse 已另有覆盖，这里补真实 SQLite 行为）。
/// 关键回归：Replace 覆盖同一账户同一代码时，导入行应被更新而非删除。
/// </summary>
public class StockLedgerImportTests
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

    [Fact]
    public async Task Import_Replace_SameAccountSameCode_UpdatesInsteadOfDeleting()
    {
        // 真实 SQLite（内存）：覆盖导入路径依赖 EF 的跟踪状态，纯函数测不出。
        var factory = await NewDbWithAsync(db => db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = 1000, CostPrice = 40m,
            Account = "招行", OpenDate = DateTime.Today,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        }));

        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        var text = "证券代码\t证券名称\t股票余额\t可用余额\t冻结数量\t成本价\t市价\n" +
                   "600036\t招商银行\t2000\t2000\t0\t45.00\t46.00";
        var result = await svc.ImportAsync(new StockImportRequest { Text = text, Replace = true, Account = "招行" });

        Assert.True(result.Success);
        Assert.Equal(1, result.Imported);

        using var db = factory.CreateDbContext();
        var holding = await db.StockHoldings.SingleAsync(h => h.Code == "600036");
        Assert.Equal(2000m, holding.Shares);
        Assert.Equal(45.00m, holding.CostPrice);
        Assert.Equal("招行", holding.Account);
    }

    [Fact]
    public async Task Import_Replace_MultiAccountMultiCode_ReplacesOnlyThatAccount()
    {
        // 组合场景：覆盖导入招行账户时，招行其它代码被删、同代码跨账户（华泰）不受影响、新代码追加。
        var factory = await NewDbWithAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000, CostPrice = 40m,
                Account = "招行", OpenDate = DateTime.Today,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockHoldings.Add(new StockHolding
            {
                Code = "000858", Name = "五粮液", Shares = 100, CostPrice = 30m,
                Account = "招行", OpenDate = DateTime.Today,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 500, CostPrice = 42m,
                Account = "华泰", OpenDate = DateTime.Today,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
        });

        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        var text = "证券代码\t证券名称\t股票余额\t可用余额\t冻结数量\t成本价\t市价\n" +
                   "600036\t招商银行\t2000\t2000\t0\t45.00\t46.00\n" +
                   "601318\t中国平安\t100\t100\t0\t50.00\t52.00";
        var result = await svc.ImportAsync(new StockImportRequest { Text = text, Replace = true, Account = "招行" });

        Assert.True(result.Success);
        Assert.Equal(2, result.Imported);

        using var db = factory.CreateDbContext();
        var rows = await db.StockHoldings.ToListAsync();
        Assert.Equal(3, rows.Count);
        var cibc = rows.Single(h => h.Code == "600036" && h.Account == "招行");
        Assert.Equal(2000m, cibc.Shares);
        Assert.Equal(45.00m, cibc.CostPrice);
        var pingan = rows.Single(h => h.Code == "601318");
        Assert.Equal("招行", pingan.Account);
        Assert.Equal(100m, pingan.Shares);
        var ht = rows.Single(h => h.Account == "华泰");
        Assert.Equal(500m, ht.Shares);
        Assert.Equal(42m, ht.CostPrice);
        Assert.DoesNotContain(rows, h => h.Code == "000858"); // 招行的旧持仓被覆盖删除
    }

    [Fact]
    public async Task Import_Replace_MidwayFailure_RollsBackDeletion()
    {
        // 失败注入：导入中途（删除已保存、插入被触发器 ABORT）异常时，事务回滚，不留半份账本。
        var factory = await NewDbWithAsync(db => db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = 1000, CostPrice = 40m,
            Account = "招行", OpenDate = DateTime.Today,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        }));
        using (var db = factory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER stock_fail_inject BEFORE INSERT ON StockHoldings " +
                "WHEN NEW.Code = '601318' BEGIN SELECT RAISE(ABORT, 'inject'); END;");
        }

        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        var text = "证券代码\t证券名称\t股票余额\t可用余额\t冻结数量\t成本价\t市价\n" +
                   "600036\t招商银行\t2000\t2000\t0\t45.00\t46.00\n" +
                   "601318\t中国平安\t100\t100\t0\t50.00\t52.00";

        await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
            svc.ImportAsync(new StockImportRequest { Text = text, Replace = true, Account = "招行" }));

        // 回滚后：被「覆盖删除」的招行持仓原样保留，新导入的行一条都没有
        using var verify = factory.CreateDbContext();
        var rows = await verify.StockHoldings.ToListAsync();
        var holding = Assert.Single(rows);
        Assert.Equal("600036", holding.Code);
        Assert.Equal(1000m, holding.Shares);
        Assert.Equal(40m, holding.CostPrice);
    }
}