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
/// 第十四轮（待办第 8 条）：成本价变更的唯一推演入口。
/// 验收重点是「写入路径写出的流水，被对账重放后必须得到同一个成本状态」，
/// 以及「只改成本价、股数不变」不再让两套账静默漂移。
/// </summary>
public class StockCostLedgerTests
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

    private static int GetId(PooledDbContextFactory<FamilyDbContext> factory)
    {
        using var db = factory.CreateDbContext();
        return db.StockHoldings.Select(h => h.Id).First();
    }

    private static StockHoldingRequest Req(decimal shares, decimal cost)
        => new() { Code = "600036", Name = "招商银行", Shares = shares, CostPrice = cost, Account = "招行" };

    // ---------- 纯函数：写入事件 ↔ 落库流水 ----------

    [Fact]
    public void WrittenEvents_ReplayToExactlyTheSameState_ForEveryKind()
    {
        var pairs = new List<(StockCostLedger.Event Written, StockTrade Persisted)>
        {
            (StockCostLedger.Buy(1000m, 10m, 5m),
                new StockTrade { Side = "buy", Shares = 1000m, Price = 10m, Fee = 5m }),
            (StockCostLedger.Bonus(200m),
                new StockTrade { Side = "bonus", Shares = 200m, Price = 0m }),
            (StockCostLedger.Rights(100m, 8m),
                new StockTrade { Side = "rights", Shares = 100m, Price = 8m }),
            (StockCostLedger.Sell(300m),
                new StockTrade { Side = "sell", Shares = 300m, Price = 12m }),
            (StockCostLedger.Dividend(),
                new StockTrade { Side = "dividend", Shares = 1000m, Price = 0.5m, RealizedPnl = 500m }),
            (StockCostLedger.Adjust(50m, 500m),
                new StockTrade { Side = "adjust", Shares = 50m, Price = 10m }),
            // 纯改成本价：股数增量 0，Price 直接存成本总额增量
            (StockCostLedger.Adjust(0m, 250m),
                new StockTrade { Side = "adjust", Shares = 0m, Price = 250m }),
        };

        var written = StockCostLedger.State.Empty;
        var replayed = StockCostLedger.State.Empty;
        foreach (var (ev, trade) in pairs)
        {
            written = StockCostLedger.Apply(written, ev);
            replayed = StockCostLedger.Apply(replayed, StockCostLedger.FromTrade(trade));
            Assert.Equal(written.Shares, replayed.Shares);
            Assert.Equal(written.TotalCost, replayed.TotalCost);
        }
        Assert.Equal(1050m, replayed.Shares);   // 1000+200+100-300+50
        Assert.True(replayed.TotalCost > 0m);
    }

    [Theory]
    [InlineData(200d, 2000d)]
    [InlineData(-500d, -5000d)]
    [InlineData(0d, 1234.56d)]
    public void AdjustFields_RoundTrip_PreservesCostDelta(double shares, double costDelta)
    {
        var s = (decimal)shares;
        var c = (decimal)costDelta;
        var ev = StockCostLedger.Adjust(s, c);
        var f = StockCostLedger.ToAdjustFields(ev);
        var back = StockCostLedger.FromTrade(new StockTrade { Side = "adjust", Shares = f.Shares, Price = f.Price });

        Assert.Equal(s, back.Shares);
        Assert.InRange(Math.Abs(back.CostDelta - c), 0m, 0.0000001m);
    }

    [Fact]
    public void AdjustTrade_CarriesCostDelta_NotJustShares()
    {
        var t = new StockTrade { Side = "adjust", Shares = 200m, Price = 4.5m };
        var s = StockCostLedger.Apply(new StockCostLedger.State(1000m, 10000m), StockCostLedger.FromTrade(t));

        Assert.Equal(1200m, s.Shares);
        Assert.Equal(10900m, s.TotalCost);   // 10000 + 200×4.5；旧快照补录把 adjust 当「成本不变」，会算成 10000
        Assert.Equal(0m, StockCostLedger.FromTrade(
            new StockTrade { Side = "dividend", Shares = 1000m, Price = 0.5m }).CostDelta);
    }

    // ---------- 真实写入路径：四种事件任意组合 ----------

    [Fact]
    public async Task Buy_Dividend_Bonus_Rights_Combo_HasZeroDiff()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        Assert.True((await svc.AddAsync(Req(1000m, 10m))).Success);
        Assert.True((await svc.RecordDividendAsync(new StockDividendRequest
        { Code = "600036", Account = "招行", Amount = 500m })).Success);
        Assert.True((await svc.RecordBonusAsync(new StockBonusRequest
        { Code = "600036", Account = "招行", Shares = 200m, Price = 0m })).Success);
        Assert.True((await svc.RecordBonusAsync(new StockBonusRequest
        { Code = "600036", Account = "招行", Shares = 100m, Price = 8m })).Success);

        var r = await svc.GetReconciliationAsync();
        Assert.Equal(0, r.DiffCount);
        var item = Assert.Single(r.Items);
        Assert.Equal("ok", item.Status);
        Assert.Equal(1300m, item.LedgerShares);
        Assert.Equal(item.HoldingCostPrice, item.LedgerCostPrice!.Value, 4);
        Assert.Equal(item.HoldingCostValue, item.LedgerCostValue!.Value, 2);

        using var db = factory.CreateDbContext();
        var notes = await db.StockTrades.Select(t => t.Note).ToListAsync();
        Assert.Equal(4, notes.Count);
        Assert.All(notes, n => Assert.Contains("成本价 ", n));
        Assert.All(notes, n => Assert.Contains(" → ", n));
    }

    [Fact]
    public async Task UpdateCostOnly_RecordsZeroShareAdjust_SoLedgerStaysClosed()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockTrades.Add(Trade("600036", "buy", 1000m, 10m, dayOffset: -5));
        });
        var svc = NewService(factory);
        Assert.Equal(0, (await svc.GetReconciliationAsync()).DiffCount);

        var ok = await svc.UpdateAsync(GetId(factory), Req(1000m, 12m));
        Assert.True(ok.Success);

        using (var db = factory.CreateDbContext())
        {
            var adj = Assert.Single(db.StockTrades.Where(t => t.Side == "adjust").ToList());
            Assert.Equal(0m, adj.Shares);
            Assert.Equal(2000m, adj.Price);       // 成本总额增量：1000×(12−10)
            Assert.Contains("成本价 ", adj.Note);
            Assert.Contains(" → ", adj.Note);
        }

        var r = await svc.GetReconciliationAsync();
        Assert.Equal(0, r.DiffCount);
        var item = Assert.Single(r.Items);
        Assert.Equal("ok", item.Status);
        Assert.Equal(12m, item.LedgerCostPrice!.Value);
        Assert.Equal(12000m, item.HoldingCostValue);
        Assert.Equal(12000m, item.LedgerCostValue!.Value);
        Assert.Equal(0m, item.CostValueDiff);
    }

    [Fact]
    public async Task UpdateSharesAndCost_StillClosesTheLedger()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m));
            db.StockTrades.Add(Trade("600036", "buy", 1000m, 10m, dayOffset: -5));
        });
        var svc = NewService(factory);

        Assert.True((await svc.UpdateAsync(GetId(factory), Req(1100m, 9.5m))).Success);

        var r = await svc.GetReconciliationAsync();
        Assert.Equal(0, r.DiffCount);
        var item = Assert.Single(r.Items);
        Assert.Equal(1100m, item.LedgerShares);
        Assert.Equal(10450m, item.LedgerCostValue!.Value);
    }

    // ---------- 成本总额断言：单价看着对、总额差很多 ----------

    [Fact]
    public async Task TinyUnitPriceDiff_OnHugePosition_IsFlaggedByCostValue()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1_000_000m, 10.005m));
            db.StockTrades.Add(Trade("600036", "buy", 1_000_000m, 10m));
        });
        var svc = NewService(factory);

        var r = await svc.GetReconciliationAsync();
        Assert.Equal(1, r.DiffCount);
        var item = Assert.Single(r.Items);
        Assert.Equal("cost", item.Status);
        Assert.InRange(item.CostValueDiff, 4999m, 5001m);
        Assert.Contains("成本总额差", item.Note);
    }

    [Fact]
    public async Task SixDigitRoundingNoise_DoesNotTriggerFalsePositive()
    {
        // 写入会把成本价取整到 6 位，大股数下会带来「≤ 1e-6 × 股数」的成本总额噪声，不能被误判为差异
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1_000_000m, 7.692308m));
            db.StockTrades.Add(Trade("600036", "buy", 1_000_000m, 7.6923076923m));
        });
        var svc = NewService(factory);

        var r = await svc.GetReconciliationAsync();
        Assert.Equal(0, r.DiffCount);
        Assert.Equal("ok", Assert.Single(r.Items).Status);
    }

    // ---------- 流水可追溯 ----------

    [Fact]
    public async Task Dividend_ExplicitlyRecordsThatCostDidNotChange()
    {
        var factory = await NewDbAsync(db => db.StockHoldings.Add(Holding("600036", 1000m, 10m)));
        var svc = NewService(factory);

        Assert.True((await svc.RecordDividendAsync(new StockDividendRequest
        { Code = "600036", Account = "招行", Amount = 300m })).Success);

        using var db = factory.CreateDbContext();
        var t = Assert.Single(await db.StockTrades.ToListAsync());
        Assert.Contains("不摊薄成本", t.Note);
        Assert.Contains("成本价 10.0000 → 10.0000", t.Note);
    }
}
