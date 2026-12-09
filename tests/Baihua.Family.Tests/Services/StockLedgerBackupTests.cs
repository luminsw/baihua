using Baihua.Contracts;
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
/// 账本导出 / 恢复：七张表必须能一整本带走，再整本灌回来。
/// 恢复是最危险的操作（会先清空），所以必须 Confirm 才落地，未确认只预检；
/// 不认识的 JSON 一律拒绝，不能把别的文件当账本灌进来。
/// </summary>
public class StockLedgerBackupTests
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

    private static void SeedFullLedger(FamilyDbContext db)
    {
        db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = 800m, CostPrice = 10m, Account = "招行",
            OpenDate = new DateTime(2026, 1, 5), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        db.StockTrades.Add(new StockTrade
        {
            Code = "600036", Account = "招行", Side = "sell", Shares = 200m, Price = 15m, Fee = 6.53m,
            RealizedPnl = 993.47m, TradeDate = new DateTime(2026, 3, 2), CreatedAt = DateTime.UtcNow
        });
        db.StockTrades.Add(new StockTrade
        {
            Code = "600036", Account = "招行", Side = "dividend", Shares = 0m, Price = 0m, Fee = 0m,
            RealizedPnl = 500m, TradeDate = new DateTime(2026, 6, 1), CreatedAt = DateTime.UtcNow
        });
        db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 3000m, UpdatedAt = DateTime.UtcNow });
        db.StockCapitalFlows.Add(new StockCapitalFlow
        {
            Account = "招行", Type = "deposit", Amount = 10000m, FlowDate = new DateTime(2026, 1, 4),
            CreatedAt = DateTime.UtcNow
        });
        var day = new DateTime(2026, 6, 30);
        db.StockDailySnapshots.Add(new StockDailySnapshot
        {
            SnapshotDate = day, Account = "招行", HoldingCount = 1, CostValue = 8000m, MarketValue = 9000m,
            Cash = 3000m, Equity = 12000m, Principal = 10000m, RealProfit = 2000m, CreatedAt = DateTime.UtcNow
        });
        db.StockSnapshotHoldings.Add(new StockSnapshotHolding
        {
            SnapshotDate = day, Account = "招行", Code = "600036", Name = "招商银行", Shares = 800m,
            CostPrice = 10m, Price = 11.25m, MarketValue = 9000m, CreatedAt = DateTime.UtcNow
        });
        db.StockRuleSignals.Add(new StockRuleSignal
        {
            SignalDate = day, Code = "600036", Name = "招商银行", Account = "招行", Weight = 0.75m,
            Price = 11.25m, Action = "reduce", Alert = "单票 75%，超过 40%", CreatedAt = DateTime.UtcNow
        });
    }

    [Fact]
    public async Task Export_CoversAllSevenTables_WithCounts()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);

        var e = await svc.GetExportAsync();

        Assert.Equal("baihua-stock-ledger", e.Source);
        Assert.Equal(1, e.Holdings.Count);
        Assert.Equal(2, e.Trades.Count);
        Assert.Equal(1, e.Cashes.Count);
        Assert.Equal(1, e.CapitalFlows.Count);
        Assert.Equal(1, e.Snapshots.Count);
        Assert.Equal(1, e.SnapshotHoldings.Count);
        Assert.Equal(1, e.RuleSignals.Count);
        Assert.Equal(8, e.Counts.Values.Sum());
        Assert.Equal("招商银行", e.Holdings[0].Name);
        Assert.Equal(993.47m, e.Trades.Single(t => t.Side == "sell").RealizedPnl);
        Assert.NotNull(e.Fees);
    }

    [Fact]
    public async Task Restore_WithoutConfirm_IsPreviewOnly_AndChangesNothing()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);
        var exported = await svc.GetExportAsync();

        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = false, Ledger = exported });

        Assert.True(result.Success);
        Assert.False(result.Applied);
        Assert.Equal(8, result.Counts.Values.Sum());
        Assert.Contains("未确认", result.Message);

        // 数据原样还在（预检不落盘）
        using var db = factory.CreateDbContext();
        Assert.Equal(1, db.StockHoldings.Count());
        Assert.Equal(2, db.StockTrades.Count());
    }

    [Fact]
    public async Task Restore_Replace_ClearsOldAndWritesNew()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);
        var exported = await svc.GetExportAsync();

        // 换一本只有持仓和现金的小账本
        var small = new StockLedgerExportDto
        {
            Holdings = new() { new StockHoldingExportRow
            {
                Code = "000001", Name = "平安银行", Shares = 500m, CostPrice = 12m, Account = "华泰",
                OpenDate = new DateTime(2026, 2, 1), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            } },
            Cashes = new() { new StockCashExportRow { Account = "华泰", Cash = 1000m, UpdatedAt = DateTime.UtcNow } }
        };

        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = true, Ledger = small });

        Assert.True(result.Success);
        Assert.True(result.Applied);
        Assert.Equal(8, result.Replaced.Values.Sum());
        using var db = factory.CreateDbContext();
        Assert.Equal(1, db.StockHoldings.Count());
        Assert.Equal("000001", db.StockHoldings.Single().Code);
        Assert.Equal(0, db.StockTrades.Count());
        Assert.Equal(1, db.StockAccountCashes.Count());
        Assert.Equal(0, db.StockRuleSignals.Count());
    }

    [Fact]
    public async Task RoundTrip_ExportAndRestore_KeepsSameCounts()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);
        var exported = await svc.GetExportAsync();

        await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = true, Ledger = exported });

        var again = await svc.GetExportAsync();
        Assert.Equal(exported.Counts.Values.Sum(), again.Counts.Values.Sum());
        Assert.Equal(exported.Holdings[0].Code, again.Holdings[0].Code);
        Assert.Equal(exported.Snapshots[0].SnapshotDate, again.Snapshots[0].SnapshotDate);
        Assert.Equal(exported.RuleSignals[0].Alert, again.RuleSignals[0].Alert);
    }

    [Fact]
    public async Task Restore_RejectsForeignJson()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);
        var foreign = new StockLedgerExportDto { Source = "some-other-app", Version = 1 };

        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = true, Ledger = foreign });

        Assert.False(result.Success);
        Assert.False(result.Applied);
        Assert.Contains("不是本系统的账本备份", result.Message);
        using var db = factory.CreateDbContext();
        Assert.Equal(2, db.StockTrades.Count());
    }

    [Fact]
    public async Task Restore_RejectsUnknownVersion_AndMergeMode()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var badVersion = await svc.RestoreAsync(new StockLedgerRestoreRequest
        {
            Confirm = true, Ledger = new StockLedgerExportDto { Version = 99 }
        });
        Assert.False(badVersion.Success);
        Assert.Contains("不认识", badVersion.Message);

        var merge = await svc.RestoreAsync(new StockLedgerRestoreRequest
        {
            Confirm = true, Mode = "merge", Ledger = new StockLedgerExportDto()
        });
        Assert.False(merge.Success);
        Assert.Contains("replace", merge.Message);
    }

    [Fact]
    public async Task Restore_DedupesDuplicateSnapshotRows_AndWarns()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        var row = new StockHoldingExportRow
        {
            Code = "600519", Name = "贵州茅台", Shares = 100m, CostPrice = 90m, Account = "招行",
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        var day = DateTime.Today;
        var ledger = new StockLedgerExportDto
        {
            Holdings = new() { row },
            Snapshots = new()
            {
                new StockSnapshotExportRow { SnapshotDate = day, Account = "招行", Equity = 100m },
                new StockSnapshotExportRow { SnapshotDate = day, Account = "招行", Equity = 200m }
            },
            Cashes = new()
            {
                new StockCashExportRow { Account = "招行", Cash = 1m, UpdatedAt = DateTime.UtcNow },
                new StockCashExportRow { Account = "招行", Cash = 2m, UpdatedAt = DateTime.UtcNow }
            }
        };

        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = true, Ledger = ledger });

        Assert.True(result.Success);
        Assert.Equal(1, result.Counts["holdings"]);
        Assert.Equal(1, result.Counts["snapshots"]);
        Assert.Equal(1, result.Counts["cashes"]);
        Assert.Contains(result.Warnings, w => w.Contains("重复快照"));
        using var db = factory.CreateDbContext();
        Assert.Equal(200m, db.StockDailySnapshots.Single().Equity);
        Assert.Equal(2m, db.StockAccountCashes.Single().Cash);
    }
}
