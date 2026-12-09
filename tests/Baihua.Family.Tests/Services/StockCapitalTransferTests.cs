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
/// 账户间资金调拨：一次写两条配对流水，两边现金一减一加；
/// 组合本金不变（两条腿抵消），账户层面的本金跟着调拨走，所以谁都不会凭空多出收益。
/// </summary>
public class StockCapitalTransferTests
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

    /// <summary>招行入金 2 万、买 1000 股 @10，现金剩 1 万；华泰空账户</summary>
    private static void SeedTwoAccounts(FamilyDbContext db)
    {
        db.StockCapitalFlows.Add(new StockCapitalFlow
        {
            Account = "招行", Type = "deposit", Amount = 20000m,
            FlowDate = DateTime.Today.AddDays(-10), CreatedAt = DateTime.UtcNow
        });
        db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
            OpenDate = DateTime.Today.AddDays(-10), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 10000m, UpdatedAt = DateTime.UtcNow });
        db.StockAccountCashes.Add(new StockAccountCash { Account = "华泰", Cash = 0m, UpdatedAt = DateTime.UtcNow });
    }

    [Fact]
    public async Task Transfer_MovesCashAndKeepsProfitAtZero()
    {
        var factory = await NewDbAsync(SeedTwoAccounts);
        var svc = NewService(factory);

        var r = await svc.TransferCapitalAsync(new StockCapitalTransferRequest
        {
            FromAccount = "招行", ToAccount = "华泰", Amount = 4000m
        });
        Assert.True(r.Success, r.Message);

        using (var db = factory.CreateDbContext())
        {
            Assert.Equal(6000m, db.StockAccountCashes.Single(c => c.Account == "招行").Cash);
            Assert.Equal(4000m, db.StockAccountCashes.Single(c => c.Account == "华泰").Cash);
            Assert.Equal(2, db.StockCapitalFlows.Count(f => f.Type.StartsWith("transfer_")));
        }

        var p = await svc.GetPortfolioAsync();
        var zhaohang = p.Accounts.Single(a => a.Account == "招行");
        var huatai = p.Accounts.Single(a => a.Account == "华泰");

        // 招行：市值 10000 + 现金 6000 = 16000；本金 = 20000 − 4000（转出）
        Assert.Equal(16000m, zhaohang.Equity);
        Assert.Equal(16000m, zhaohang.Principal);
        Assert.Equal(0m, zhaohang.RealProfit);
        // 华泰：现金 4000；本金 = 4000（转入），真实收益同样是 0，不能凭空赚 4000
        Assert.Equal(4000m, huatai.Equity);
        Assert.Equal(4000m, huatai.Principal);
        Assert.Equal(0m, huatai.RealProfit);

        // 组合层面：调拨两条腿抵消，本金仍是最初的 2 万
        Assert.Equal(20000m, p.TotalPrincipal);
        Assert.Equal(20000m, p.TotalAssets);
        Assert.Equal(0m, p.RealProfit);
    }

    [Fact]
    public async Task Transfer_RejectsSameAccountAndInsufficientCash()
    {
        var factory = await NewDbAsync(SeedTwoAccounts);
        var svc = NewService(factory);

        var same = await svc.TransferCapitalAsync(new StockCapitalTransferRequest
        {
            FromAccount = "招行", ToAccount = "招行", Amount = 100m
        });
        var tooMuch = await svc.TransferCapitalAsync(new StockCapitalTransferRequest
        {
            FromAccount = "招行", ToAccount = "华泰", Amount = 999999m
        });
        var negative = await svc.TransferCapitalAsync(new StockCapitalTransferRequest
        {
            FromAccount = "招行", ToAccount = "华泰", Amount = -1m
        });

        Assert.False(same.Success);
        Assert.Contains("同一个账户", same.Message);
        Assert.False(tooMuch.Success);
        Assert.Contains("可用现金不足", tooMuch.Message);
        Assert.False(negative.Success);
        using var db = factory.CreateDbContext();
        Assert.Equal(10000m, db.StockAccountCashes.Single(c => c.Account == "招行").Cash);
        Assert.Empty(db.StockCapitalFlows.Where(f => f.Type.StartsWith("transfer_")));
    }

    [Fact]
    public async Task DeleteTransferFlow_RemovesBothLegsAndRestoresCash()
    {
        var factory = await NewDbAsync(SeedTwoAccounts);
        var svc = NewService(factory);

        await svc.TransferCapitalAsync(new StockCapitalTransferRequest
        {
            FromAccount = "招行", ToAccount = "华泰", Amount = 4000m
        });
        int outId;
        using (var db = factory.CreateDbContext())
            outId = db.StockCapitalFlows.Single(f => f.Type == "transfer_out").Id;

        var r = await svc.DeleteCapitalFlowAsync(outId);
        Assert.True(r.Success, r.Message);

        using (var db = factory.CreateDbContext())
        {
            Assert.Empty(db.StockCapitalFlows.Where(f => f.Type.StartsWith("transfer_")));
            Assert.Equal(10000m, db.StockAccountCashes.Single(c => c.Account == "招行").Cash);
            Assert.Equal(0m, db.StockAccountCashes.Single(c => c.Account == "华泰").Cash);
        }
    }

    [Fact]
    public async Task Transfer_DoesNotChangeDepositTotals()
    {
        var factory = await NewDbAsync(SeedTwoAccounts);
        var svc = NewService(factory);

        await svc.TransferCapitalAsync(new StockCapitalTransferRequest
        {
            FromAccount = "招行", ToAccount = "华泰", Amount = 4000m
        });
        var p = await svc.GetPortfolioAsync();

        // 累计入金/出金只认外部现金流，调拨不该混进来
        Assert.Equal(20000m, p.TotalDeposit);
        Assert.Equal(0m, p.TotalWithdraw);
    }

    [Fact]
    public async Task RecordFlow_RejectsTransferType()
    {
        var factory = await NewDbAsync(SeedTwoAccounts);
        var svc = NewService(factory);

        var r = await svc.RecordCapitalFlowAsync(new StockCapitalFlowRequest
        {
            Account = "招行", Type = "transfer_out", Amount = 100m
        });

        Assert.False(r.Success);
        Assert.Contains("账户调拨", r.Message);
    }
}
