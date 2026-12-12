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
/// 同一天可能有多笔等额调拨（A→B 5000、C→D 5000）。删除一条时配对必须唯一，
/// 否则删掉的「反向腿」可能属于另一笔调拨：一边多钱、一边少钱，而且没有提示。
/// </summary>
public class StockCapitalTransferPairingTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            db.StockAccountCashes.Add(new StockAccountCash { Account = "A", Cash = 10000m, UpdatedAt = DateTime.UtcNow });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "B", Cash = 0m, UpdatedAt = DateTime.UtcNow });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "C", Cash = 10000m, UpdatedAt = DateTime.UtcNow });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "D", Cash = 0m, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        return factory;
    }

    private static StockPortfolioService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    [Fact]
    public async Task DeleteTransfer_WithTwoEqualTransfersSameDay_RemovesOnlyItsOwnPair()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var r1 = await svc.TransferCapitalAsync(new StockCapitalTransferRequest
        { FromAccount = "A", ToAccount = "B", Amount = 5000m });
        var r2 = await svc.TransferCapitalAsync(new StockCapitalTransferRequest
        { FromAccount = "C", ToAccount = "D", Amount = 5000m });
        Assert.True(r1.Success, r1.Message);
        Assert.True(r2.Success, r2.Message);

        int outId;
        using (var db = factory.CreateDbContext())
            outId = db.StockCapitalFlows.Single(f => f.Type == "transfer_out" && f.Account == "A").Id;

        var deleted = await svc.DeleteCapitalFlowAsync(outId);
        Assert.True(deleted.Success, deleted.Message);

        using (var db = factory.CreateDbContext())
        {
            // A→B 这一对没了；C→D 必须原样保留
            Assert.DoesNotContain(db.StockCapitalFlows, f => f.Account == "A" || f.Account == "B");
            Assert.Equal(2, db.StockCapitalFlows.Count(f => f.Type.StartsWith("transfer_")));
            Assert.Equal(10000m, db.StockAccountCashes.Single(c => c.Account == "A").Cash);
            Assert.Equal(0m, db.StockAccountCashes.Single(c => c.Account == "B").Cash);
            Assert.Equal(5000m, db.StockAccountCashes.Single(c => c.Account == "C").Cash);
            Assert.Equal(5000m, db.StockAccountCashes.Single(c => c.Account == "D").Cash);
        }
    }
}
