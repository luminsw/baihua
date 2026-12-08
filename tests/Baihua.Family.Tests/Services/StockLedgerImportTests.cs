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
/// 粘贴导入的数据库交互回归测试（纯函数 Parse 已另有覆盖，这里补真实 SQLite 行为）。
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
        var holding = await db.StockHoldings.FirstOrDefaultAsync(h => h.Code == "600036");
        Assert.NotNull(holding);                        // 若为 null 说明覆盖导入把行删没了（历史 bug）
        Assert.Equal(2000m, holding!.Shares);
        Assert.Equal(45.00m, holding.CostPrice);
        Assert.Equal("招行", holding.Account);
    }

    [Fact]
    public async Task Import_OtherAccountSameCode_IsSkippedNotStolen()
    {
        // 招行已持 600036；从华泰导入同代码，不得把招行持仓改到华泰（一码一账户）
        var factory = await NewDbWithAsync(db => db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = 1000, CostPrice = 40m,
            Account = "招行", OpenDate = DateTime.Today,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        }));

        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        var text = "证券代码\t证券名称\t股票余额\t可用余额\t冻结数量\t成本价\t市价\n" +
                   "600036\t招商银行\t2000\t2000\t0\t45.00\t46.00";
        var result = await svc.ImportAsync(new StockImportRequest { Text = text, Replace = false, Account = "华泰" });

        Assert.True(result.Success);
        Assert.Equal(0, result.Imported);                    // 被跳过，不计入导入数
        Assert.Contains(result.Errors, e => e.Contains("已属于账户"));

        using var db = factory.CreateDbContext();
        var holding = await db.StockHoldings.SingleAsync(h => h.Code == "600036");
        Assert.Equal("招行", holding.Account);               // 未被串改到华泰
        Assert.Equal(1000m, holding.Shares);
        Assert.Equal(40m, holding.CostPrice);
    }
}