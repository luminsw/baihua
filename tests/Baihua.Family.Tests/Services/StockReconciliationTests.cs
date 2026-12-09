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
/// 持仓 ⇄ 流水对账：流水逐笔重放（买/卖/送股/台账修正）后，股数与移动加权成本应能对上持仓台账。
/// 对账只读，不改数；差异的产生与消除都靠真实写入路径（UpdateAsync/DeleteAsync 记台账修正流水）。
/// </summary>
public class StockReconciliationTests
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

    private static StockHolding Holding(string code, decimal shares, decimal cost, string account = "招行")
        => new()
        {
            Code = code, Name = "测试股", Shares = shares, CostPrice = cost,
            Account = account, OpenDate = DateTime.Today,
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };

    private static StockTrade Trade(string code, string side, decimal shares, decimal price,
        decimal fee = 0m, string account = "招行", int dayOffset = 0)
        => new()
        {
            Code = code, Account = account, Side = side, Shares = shares, Price = price, Fee = fee,
            TradeDate = DateTime.Today.AddDays(dayOffset), CreatedAt = DateTime.UtcNow
        };

    [Fact]
    public async Task BuyOnly_HoldingMatchesLedger()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockTrades.Add(Trade("600036", "buy", 1000m, 10m));
        });
        var svc = NewService(factory);

        var r = await svc.GetReconciliationAsync();

        Assert.Equal(1, r.CheckedCount);
        Assert.Equal(0, r.DiffCount);
        var item = Assert.Single(r.Items);
        Assert.Equal("ok", item.Status);
        Assert.Equal(1000m, item.HoldingShares);
        Assert.Equal(1000m, item.LedgerShares);
        Assert.Equal(0m, item.ShareDiff);
        Assert.Equal(10m, item.LedgerCostPrice!.Value);
    }

    [Fact]
    public async Task PartialSell_KeepsMovingAverageCost_AndMatches()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 600m, 10m));
            db.StockTrades.Add(Trade("600036", "buy", 1000m, 10m, dayOffset: -10));
            db.StockTrades.Add(Trade("600036", "sell", 400m, 11m, dayOffset: -1));
        });
        var svc = NewService(factory);

        var r = await svc.GetReconciliationAsync();

        var item = Assert.Single(r.Items);
        Assert.Equal("ok", item.Status);
        Assert.Equal(600m, item.LedgerShares);
        // 卖出按卖出前的移动加权成本结转，剩余成本价仍是 10，不受卖出价影响
        Assert.Equal(10m, item.LedgerCostPrice!.Value);
    }

    [Fact]
    public async Task Bonus_DilutesCost_AndStillReconciles()
    {
        var expectedCost = (1000m * 10m) / 1300m;   // 送股 300：成本总额不变、股数变 1300
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1300m, expectedCost));
            db.StockTrades.Add(Trade("600036", "buy", 1000m, 10m, dayOffset: -10));
            db.StockTrades.Add(Trade("600036", "bonus", 300m, 0m, dayOffset: -5));
        });
        var svc = NewService(factory);

        var r = await svc.GetReconciliationAsync();

        var item = Assert.Single(r.Items);
        Assert.Equal(1300m, item.LedgerShares);
        Assert.Equal("ok", item.Status);
        Assert.InRange(item.LedgerCostPrice!.Value, expectedCost - 0.01m, expectedCost + 0.01m);
    }

    [Fact]
    public async Task UpdateShares_RecordsAdjustTrade_SoLedgerStaysClosed()
    {
        int id;
        var factory = await NewDbAsync(db =>
        {
            var h = Holding("000001", 1000m, 12m);
            db.StockHoldings.Add(h);
            db.StockTrades.Add(Trade("000001", "buy", 1000m, 12m));
            id = h.Id;
        });
        var svc = NewService(factory);

        // 未修正前：台账 1000 与流水 1000 一致
        var before = await svc.GetReconciliationAsync();
        Assert.Equal(0, before.DiffCount);

        // 按券商快照改成 1200 股：应自动补一条 adjust 流水，而不是让两套账静默漂移
        var ok = await svc.UpdateAsync(GetId(factory), new StockHoldingRequest
        {
            Code = "000001", Shares = 1200m, CostPrice = 12m, Account = "招行"
        });
        Assert.True(ok.Success);

        var after = await svc.GetReconciliationAsync();
        Assert.Equal(0, after.DiffCount);
        var item = Assert.Single(after.Items);
        Assert.Equal(1200m, item.LedgerShares);
        Assert.Equal("ok", item.Status);

        using var db2 = factory.CreateDbContext();
        Assert.Contains(db2.StockTrades, t => t.Side == "adjust" && t.Shares == 200m);
    }

    [Fact]
    public async Task AdjustTrade_WorthLessThanOneShare_StillKeepsCostExact()
    {
        // 1000@10 → 1100@9.5：股数差 100、成本金额差 -500，adjust 单价 -5，重放后成本总额必须精确对齐
        int id;
        var factory = await NewDbAsync(db =>
        {
            var h = Holding("600036", 1000m, 10m);
            db.StockHoldings.Add(h);
            db.StockTrades.Add(Trade("600036", "buy", 1000m, 10m));
            id = h.Id;
        });
        var svc = NewService(factory);

        var ok = await svc.UpdateAsync(GetId(factory), new StockHoldingRequest
        {
            Code = "600036", Shares = 1100m, CostPrice = 9.5m, Account = "招行"
        });
        Assert.True(ok.Success);

        var r = await svc.GetReconciliationAsync();
        var item = Assert.Single(r.Items);
        Assert.Equal(0, r.DiffCount);
        Assert.InRange(item.LedgerCostPrice!.Value, 9.49m, 9.51m);
    }

    [Fact]
    public async Task HoldingWithoutTrades_IsNoLedger()
    {
        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("601318", 300m, 8m)));
        var svc = NewService(factory);

        var r = await svc.GetReconciliationAsync();

        var item = Assert.Single(r.Items);
        Assert.Equal("no_ledger", item.Status);
        Assert.Null(item.LedgerCostPrice);
        Assert.Equal(1, r.DiffCount);
    }

    [Fact]
    public async Task Delete_RecordsReverseAdjust_AndLeavesNothingToCompare()
    {
        int id;
        var factory = await NewDbAsync(db =>
        {
            var h = Holding("600036", 500m, 10m);
            db.StockHoldings.Add(h);
            db.StockTrades.Add(Trade("600036", "buy", 500m, 10m));
            id = h.Id;
        });
        var svc = NewService(factory);

        var del = await svc.DeleteAsync(GetId(factory));
        Assert.True(del.Success);

        var r = await svc.GetReconciliationAsync();
        // 持仓没了、流水重放也归零 → 不产生差异项（否则流水里会永远留一条"有买无卖"）
        Assert.Empty(r.Items);
        Assert.Equal(0, r.DiffCount);

        using var db2 = factory.CreateDbContext();
        Assert.Contains(db2.StockTrades, t => t.Side == "adjust" && t.Shares == -500m);
    }

    private static int GetId(PooledDbContextFactory<FamilyDbContext> factory)
    {
        using var db = factory.CreateDbContext();
        return db.StockHoldings.Select(h => h.Id).First();
    }
}
