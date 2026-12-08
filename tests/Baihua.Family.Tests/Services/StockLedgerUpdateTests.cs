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
/// 持仓修改的数据库交互回归：零股（导入/送股产生）应可保持原数量编辑，但不能改成新的非整手数量。
/// </summary>
public class StockLedgerUpdateTests
{
    [Fact]
    public async Task Update_ZeroSharesHolding_AllowsSnapshotCorrection()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);

        int id;
        using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            var h = new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 150m, CostPrice = 40m,
                Account = "招行", OpenDate = DateTime.Today,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            };
            db.StockHoldings.Add(h);
            await db.SaveChangesAsync();
            id = h.Id;
        }

        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);

        // 保持 150 股（零股）只改成本/账户：应通过
        var ok = await svc.UpdateAsync(id, new StockHoldingRequest
        {
            Code = "600036", Shares = 150m, CostPrice = 42m, Account = "华泰"
        });
        Assert.True(ok.Success);

        // 修改是「按券商快照修正」：零股改成 250 股（送股后的真实数量）应放行
        var oddLot = await svc.UpdateAsync(id, new StockHoldingRequest
        {
            Code = "600036", Shares = 250m, CostPrice = 42m
        });
        Assert.True(oddLot.Success);

        // 非整数股仍然拦截
        var bad = await svc.UpdateAsync(id, new StockHoldingRequest
        {
            Code = "600036", Shares = 250.5m, CostPrice = 42m
        });
        Assert.False(bad.Success);
        Assert.Contains("整数", bad.Message);

        using (var db = factory.CreateDbContext())
        {
            var persisted = await db.StockHoldings.SingleAsync(h => h.Id == id);
            Assert.Equal(250m, persisted.Shares);   // 快照修正已落库；非整数被拒后保持 250
            Assert.Equal(42m, persisted.CostPrice);
            Assert.Equal("华泰", persisted.Account);
        }
    }
}