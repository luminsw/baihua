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
/// 数据体检：只读账本 + 行情降级（null 行情源），断言「哪些缺口被点名」。
/// 体检不做买卖建议，所以每条都以 Code 断言，避免改文案就挂测试。
/// </summary>
public class StockDiagnosticsTests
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

    private static StockHolding Holding(string code, decimal shares, decimal cost, string account)
        => new()
        {
            Code = code, Name = code, Shares = shares, CostPrice = cost, Account = account,
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };

    [Fact]
    public async Task Diagnostics_EmptyLedger_ReportsOk()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var result = await svc.GetDiagnosticsAsync();

        Assert.Equal(0, result.HoldingCount);
        var ok = Assert.Single(result.Items);
        Assert.Equal("OK", ok.Code);
        Assert.Equal("ok", ok.Level);
        Assert.Equal(0, result.WarnCount);
    }

    [Fact]
    public async Task Diagnostics_FlagsMissingCashAndPrincipal()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.AddRange(
                Holding("600036", 1000m, 10m, "招行"),
                Holding("000001", 500m, 12m, "招行"),
                Holding("601318", 300m, 8m, "招行"));
        });
        var svc = NewService(factory);

        var result = await svc.GetDiagnosticsAsync();

        var codes = result.Items.Select(i => i.Code).ToList();
        Assert.Contains("CASH_MISSING", codes);
        Assert.Contains("PRINCIPAL_MISSING", codes);
        Assert.Contains("TRADE_MISSING", codes);
        Assert.Contains("SNAPSHOT_NONE", codes);
        Assert.DoesNotContain("FEW_HOLDINGS", codes);
        // 未记现金与没快照是「会算错」的两条
        Assert.Equal(2, result.WarnCount);
    }

    [Fact]
    public async Task Diagnostics_FlagsNegativeCashFromBuyDeduction()
    {
        // 负现金只可能来自买入扣款（SetCashAsync 拒绝手动录负数）
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 10m, "招行"));
            db.StockAccountCashes.Add(new StockAccountCash
            {
                Account = "招行", Cash = -2000m, UpdatedAt = DateTime.UtcNow
            });
            db.StockCapitalFlows.Add(new StockCapitalFlow
            {
                Account = "招行", Type = "deposit", Amount = 8000m,
                FlowDate = DateTime.Today, CreatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var result = await svc.GetDiagnosticsAsync();

        var negative = Assert.Single(result.Items.Where(i => i.Code == "CASH_NEGATIVE"));
        Assert.Equal("warn", negative.Level);
        Assert.Contains("2,000.00", negative.Detail);
        Assert.DoesNotContain("CASH_MISSING", result.Items.Select(i => i.Code));
    }

    [Fact]
    public async Task Diagnostics_FlagsInvalidCostAndFewHoldings()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(Holding("600036", 1000m, 0m, "招行"));
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 5000m, UpdatedAt = DateTime.UtcNow });
            db.StockCapitalFlows.Add(new StockCapitalFlow
            {
                Account = "招行", Type = "deposit", Amount = 5000m, FlowDate = DateTime.Today, CreatedAt = DateTime.UtcNow
            });
            db.StockTrades.Add(new StockTrade
            {
                Code = "600036", Account = "招行", Side = "buy", Shares = 1000m, Price = 10m,
                Fee = 0m, RealizedPnl = 0m, TradeDate = DateTime.Today, CreatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var result = await svc.GetDiagnosticsAsync();

        var codes = result.Items.Select(i => i.Code).ToList();
        Assert.Contains("COST_INVALID", codes);
        Assert.Contains("FEW_HOLDINGS", codes);
        Assert.DoesNotContain("CASH_MISSING", codes);
        Assert.DoesNotContain("PRINCIPAL_MISSING", codes);
        Assert.DoesNotContain("TRADE_MISSING", codes);
        Assert.Contains(result.Items, i => i.Code == "COST_INVALID" && i.Level == "warn");
    }

    [Fact]
    public async Task Diagnostics_ReportsSnapshotCoverage()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.AddRange(
                Holding("600036", 1000m, 10m, "招行"),
                Holding("000001", 500m, 12m, "招行"),
                Holding("601318", 300m, 8m, "招行"));
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 5000m, UpdatedAt = DateTime.UtcNow });
            db.StockCapitalFlows.Add(new StockCapitalFlow
            {
                Account = "招行", Type = "deposit", Amount = 5000m, FlowDate = DateTime.Today, CreatedAt = DateTime.UtcNow
            });
            foreach (var code in new[] { "600036", "000001", "601318" })
                db.StockTrades.Add(new StockTrade
                {
                    Code = code, Account = "招行", Side = "buy", Shares = 100m, Price = 10m,
                    Fee = 0m, RealizedPnl = 0m, TradeDate = DateTime.Today, CreatedAt = DateTime.UtcNow
                });
            // 只有 2 天快照 → 稀疏提示，不是「没有快照」
            for (var i = 1; i <= 2; i++)
                db.StockDailySnapshots.Add(new StockDailySnapshot
                {
                    SnapshotDate = DateTime.Today.AddDays(-i), Account = "招行", HoldingCount = 3,
                    CostValue = 15000m, MarketValue = 15000m, Cash = 5000m, Equity = 20000m,
                    Principal = 5000m, RealProfit = 0m, CreatedAt = DateTime.UtcNow
                });
        });
        var svc = NewService(factory);

        var result = await svc.GetDiagnosticsAsync();

        Assert.Equal(2, result.SnapshotDays);
        Assert.Contains(result.Items, i => i.Code == "SNAPSHOT_SPARSE" && i.Level == "info");
        Assert.DoesNotContain(result.Items, i => i.Code == "SNAPSHOT_NONE");
        Assert.Equal(0, result.WarnCount);
    }

    [Fact]
    public async Task Diagnostics_FlagsCrossAccountCode()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.AddRange(
                Holding("600036", 1000m, 10m, "招行"),
                Holding("600036", 400m, 11m, "华泰"));
            db.StockAccountCashes.AddRange(
                new StockAccountCash { Account = "招行", Cash = 0m, UpdatedAt = DateTime.UtcNow },
                new StockAccountCash { Account = "华泰", Cash = 0m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = NewService(factory);

        var result = await svc.GetDiagnosticsAsync();

        Assert.Contains(result.Items, i => i.Code == "CROSS_ACCOUNT");
        Assert.Equal(2, result.AccountCount);
    }
}
