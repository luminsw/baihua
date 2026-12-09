using System.Globalization;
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
/// 历史快照补录：股数按流水倒推、成本价按流水正推、价格用该日收盘价、现金按「当前现金 − 之后的影响」倒推。
/// 行情用注入的 K 线，保证数字可精确断言。
/// </summary>
public class StockSnapshotBackfillTests
{
    private static readonly DateTime Today = DateTime.Today;
    private static readonly DateTime TargetDay = DateTime.Today.AddDays(-5);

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

    private sealed class KlinePortfolioService : StockPortfolioService
    {
        private readonly Dictionary<string, List<string>> _klines;

        public KlinePortfolioService(IDbContextFactory<FamilyDbContext> factory,
            Dictionary<string, List<string>> klines)
            : base(factory, null!, NullLogger<StockPortfolioService>.Instance)
            => _klines = klines;

        protected override Task<List<string>?> FetchKlineRawAsync(string code, int days, CancellationToken ct)
            => Task.FromResult(_klines.TryGetValue(code, out var rows) ? rows : null);
    }

    private static string Line(DateTime d, decimal close)
        => $"{d:yyyy-MM-dd},0,{close.ToString(CultureInfo.InvariantCulture)},0,0,0,0,0";

    /// <summary>建仓在 10 天前、加仓在 2 天前：补 5 天前那天应回到「只有 1000 股」的状态</summary>
    private static void SeedBuyThenAdd(FamilyDbContext db)
    {
        db.StockCapitalFlows.Add(new StockCapitalFlow
        {
            Account = "招行", Type = "deposit", Amount = 50000m,
            FlowDate = Today.AddDays(-10), CreatedAt = DateTime.UtcNow
        });
        db.StockTrades.Add(new StockTrade
        {
            Code = "600036", Account = "招行", Side = "buy", Shares = 1000m, Price = 10m, Fee = 5m,
            TradeDate = Today.AddDays(-10), CreatedAt = DateTime.UtcNow
        });
        db.StockTrades.Add(new StockTrade
        {
            Code = "600036", Account = "招行", Side = "buy", Shares = 500m, Price = 12m, Fee = 6m,
            TradeDate = Today.AddDays(-2), CreatedAt = DateTime.UtcNow
        });
        db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = 1500m, CostPrice = 10.674m, Account = "招行",
            OpenDate = Today.AddDays(-10), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        // 现金 = 50000 − 10005 − 6006
        db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 33989m, UpdatedAt = DateTime.UtcNow });
    }

    private static Dictionary<string, List<string>> Klines(decimal closeAtTarget, decimal closeToday = 13m)
        => new()
        {
            ["600036"] = new List<string>
            {
                Line(TargetDay.AddDays(-1), 10.5m),
                Line(TargetDay, closeAtTarget),
                Line(Today, closeToday)
            }
        };

    [Fact]
    public async Task Backfill_ReversesTradesAndUsesThatDayClose()
    {
        var factory = await NewDbAsync(SeedBuyThenAdd);
        var svc = new KlinePortfolioService(factory, Klines(11m));

        var r = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = TargetDay });

        Assert.True(r.Success, r.Message);
        var row = Assert.Single(r.Rows);
        Assert.Equal("招行", row.Account);
        Assert.Equal(1, row.HoldingsCount);
        Assert.Equal(11000m, row.MarketValue);      // 1000 股 × 11.00（该日收盘，不是今天的 13）
        Assert.Equal(39995m, row.Cash);             // 33989 + 6006（把 2 天前的加仓回滚）
        Assert.Equal(50995m, row.Equity);
        Assert.Equal(50000m, row.Principal);
        Assert.Equal(995m, row.RealProfit);
        Assert.True(row.CashRecorded);

        using var db = factory.CreateDbContext();
        var snap = Assert.Single(db.StockDailySnapshots);
        Assert.Equal(TargetDay, snap.SnapshotDate);
        var detail = Assert.Single(db.StockSnapshotHoldings);
        Assert.Equal(1000m, detail.Shares);
        Assert.Equal(11m, detail.Price);
        Assert.Equal(10.005m, detail.CostPrice);    // (1000×10 + 5) / 1000，加仓那笔不该摊进来
        Assert.Equal(1, r.Inserted);
        Assert.Equal(0, r.Updated);
    }

    [Fact]
    public async Task Backfill_DryRun_DoesNotWrite()
    {
        var factory = await NewDbAsync(SeedBuyThenAdd);
        var svc = new KlinePortfolioService(factory, Klines(11m));

        var r = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = TargetDay, DryRun = true });

        Assert.True(r.Success, r.Message);
        Assert.Contains("预览", r.Message);
        using var db = factory.CreateDbContext();
        Assert.Empty(db.StockDailySnapshots);
        Assert.Empty(db.StockSnapshotHoldings);
    }

    [Fact]
    public async Task Backfill_RejectsTodayAndFuture()
    {
        var factory = await NewDbAsync(SeedBuyThenAdd);
        var svc = new KlinePortfolioService(factory, Klines(11m));

        var today = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = Today });
        var future = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = Today.AddDays(3) });

        Assert.False(today.Success);
        Assert.Contains("立即记录快照", today.Message);
        Assert.False(future.Success);
        Assert.Contains("未来", future.Message);
        using var db = factory.CreateDbContext();
        Assert.Empty(db.StockDailySnapshots);
    }

    [Fact]
    public async Task Backfill_NegativeAnchor_IsSkippedAndReported()
    {
        var factory = await NewDbAsync(db =>
        {
            // 000001 当前 500 股，但 2 天前「买入 1000 股」——倒推到 5 天前是 −500，说明流水不全
            db.StockHoldings.Add(new StockHolding
            {
                Code = "000001", Name = "平安银行", Shares = 500m, CostPrice = 10m, Account = "招行",
                OpenDate = Today.AddDays(-6), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockTrades.Add(new StockTrade
            {
                Code = "000001", Account = "招行", Side = "buy", Shares = 1000m, Price = 10m, Fee = 0m,
                TradeDate = Today.AddDays(-2), CreatedAt = DateTime.UtcNow
            });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 0m, UpdatedAt = DateTime.UtcNow });
            db.StockCapitalFlows.Add(new StockCapitalFlow
            {
                Account = "招行", Type = "deposit", Amount = 10000m,
                FlowDate = Today.AddDays(-20), CreatedAt = DateTime.UtcNow
            });
            // 同一账户另有一只能可靠倒推的票
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = Today.AddDays(-20), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
        });
        var svc = new KlinePortfolioService(factory, new Dictionary<string, List<string>>
        {
            ["600036"] = new() { Line(TargetDay.AddDays(-1), 10.2m), Line(TargetDay, 11m) },
            ["000001"] = new() { Line(TargetDay.AddDays(-1), 9.2m), Line(TargetDay, 9m) }
        });

        var r = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = TargetDay });

        Assert.True(r.Success, r.Message);
        Assert.Contains("000001", r.SkippedCodes);
        Assert.DoesNotContain("600036", r.SkippedCodes);
        Assert.Contains(r.Warnings, w => w.Contains("000001") && w.Contains("倒推股数为负"));
        var row = Assert.Single(r.Rows);
        Assert.Equal(1, row.HoldingsCount);          // 只剩 600036
        Assert.Equal(11000m, row.MarketValue);
    }

    [Fact]
    public async Task Backfill_SameDayTwice_UpsertsInsteadOfDuplicating()
    {
        var factory = await NewDbAsync(SeedBuyThenAdd);
        var svc = new KlinePortfolioService(factory, Klines(11m));

        var first = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = TargetDay });
        var second = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = TargetDay });

        Assert.Equal(1, first.Inserted);
        Assert.Equal(0, second.Inserted);
        Assert.Equal(1, second.Updated);
        Assert.True(second.Rows.Single().Exists);
        using var db = factory.CreateDbContext();
        Assert.Single(db.StockDailySnapshots);
        Assert.Single(db.StockSnapshotHoldings);
    }

    [Fact]
    public async Task Backfill_WithoutTrades_FallsBackToCurrentCostWithWarning()
    {
        var factory = await NewDbAsync(db =>
        {
            // 持仓是导入的，没有任何买入流水：股数按当前值推断，成本价只能用当前值
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = Today.AddDays(-30), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 5000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = new KlinePortfolioService(factory, Klines(11m));

        var r = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = TargetDay });

        Assert.True(r.Success, r.Message);
        Assert.Contains(r.Warnings, w => w.Contains("成本价无法按流水还原"));
        var row = Assert.Single(r.Rows);
        Assert.Equal(11000m, row.MarketValue);
        Assert.Equal(5000m, row.Cash);               // 没有之后的事件，现金原样
    }

    [Fact]
    public async Task Backfill_AccountFilter_OnlyTouchesThatAccount()    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = Today.AddDays(-30), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockHoldings.Add(new StockHolding
            {
                Code = "000001", Name = "平安银行", Shares = 500m, CostPrice = 12m, Account = "华泰",
                OpenDate = Today.AddDays(-30), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 100m, UpdatedAt = DateTime.UtcNow });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "华泰", Cash = 200m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = new KlinePortfolioService(factory, Klines(11m));

        var r = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = TargetDay, Account = "华泰" });

        Assert.True(r.Success, r.Message);
        Assert.Equal("华泰", Assert.Single(r.Rows).Account);
        using var db = factory.CreateDbContext();
        Assert.Equal("华泰", Assert.Single(db.StockDailySnapshots).Account);
        Assert.Equal("000001", Assert.Single(db.StockSnapshotHoldings).Code);
    }

    [Fact]
    public async Task Backfill_CashOnlyAccount_IsNotInventedIntoHistory()
    {
        // 只有现金、没持仓也没出入金的账户：现金录入没有时间轴，把今天的现金写进过去只会造出假曲线
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = Today.AddDays(-30), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 100m, UpdatedAt = DateTime.UtcNow });
            db.StockAccountCashes.Add(new StockAccountCash { Account = "闲置", Cash = 3000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = new KlinePortfolioService(factory, Klines(11m));

        var r = await svc.BackfillSnapshotAsync(new StockSnapshotBackfillRequest { Date = TargetDay });

        Assert.True(r.Success, r.Message);
        Assert.Equal("招行", Assert.Single(r.Rows).Account);
        Assert.Contains(r.Warnings, w => w.Contains("闲置") && w.Contains("无法推断该日现金"));
        using var db = factory.CreateDbContext();
        Assert.DoesNotContain(db.StockDailySnapshots, s => s.Account == "闲置");
    }
}
