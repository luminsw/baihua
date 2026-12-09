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
        // 这份种子是有卖无买的台账，自体检应提示「台账比流水多」，但不阻断导出
        Assert.Contains(e.Warnings, w => w.Contains("导出自体检") && w.Contains("台账比流水多"));
    }

    [Fact]
    public async Task Export_SelfCheck_WarnsWhenHoldingsDoNotMatchTrades()
    {
        // 只有台账持仓、没有流水：重放会判 no_ledger，备份应自带提醒而不是静默导出
        var factory = await NewDbAsync(db => db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = 800m, CostPrice = 10m, Account = "招行",
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        }));
        var svc = NewService(factory);

        var e = await svc.GetExportAsync();

        Assert.Contains(e.Warnings, w => w.Contains("导出自体检") && w.Contains("没有任何流水"));
        Assert.Equal(1, e.Holdings.Count);   // 提醒不阻断导出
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
    public async Task Restore_RejectsUnknownVersion()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var badVersion = await svc.RestoreAsync(new StockLedgerRestoreRequest
        {
            Confirm = true, Ledger = new StockLedgerExportDto { Version = 99 }
        });
        Assert.False(badVersion.Success);
        Assert.Contains("不认识", badVersion.Message);
    }

    [Fact]
    public async Task Restore_Merge_KeepsExistingRows_AndSkipsDuplicates()
    {
        // 库里已有一整本账；再合并一本「部分重复 + 部分新增」的备份
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);
        var today = DateTime.Today;
        var oldDay = new DateTime(2026, 6, 30);   // 与库里快照同一天

        var mergeLedger = new StockLedgerExportDto
        {
            Holdings = new()
            {
                new StockHoldingExportRow   // 同代码同账户 → 跳过（库里 800 股/成本 10 保留）
                { Code = "600036", Name = "招商银行", Shares = 900m, CostPrice = 12m, Account = "招行", CreatedAt = DateTime.UtcNow },
                new StockHoldingExportRow   // 新账户新代码 → 写入
                { Code = "000001", Name = "平安银行", Shares = 500m, CostPrice = 12m, Account = "华泰", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow }
            },
            Trades = new()
            {
                new StockTradeExportRow     // 与库里那笔卖出逐字段相同 → 跳过
                { Code = "600036", Account = "招行", Side = "sell", Shares = 200m, Price = 15m, Fee = 6.53m,
                  RealizedPnl = 993.47m, TradeDate = new DateTime(2026, 3, 2) },
                new StockTradeExportRow     // 新的一笔 → 写入
                { Code = "600036", Account = "招行", Side = "dividend", Shares = 0m, Price = 0m, Fee = 0m,
                  RealizedPnl = 300m, TradeDate = new DateTime(2026, 7, 1) }
            },
            Cashes = new()
            {
                new StockCashExportRow { Account = "招行", Cash = 9999m, UpdatedAt = DateTime.UtcNow },  // 跳过，库里 3000 优先
                new StockCashExportRow { Account = "华泰", Cash = 1000m, UpdatedAt = DateTime.UtcNow }    // 写入
            },
            CapitalFlows = new()
            {
                new StockCapitalFlowExportRow  // 与库里同签名 → 跳过
                { Account = "招行", Type = "deposit", Amount = 10000m, FlowDate = new DateTime(2026, 1, 4) },
                new StockCapitalFlowExportRow  // 新的出金 → 写入
                { Account = "招行", Type = "withdraw", Amount = 2000m, FlowDate = today }
            },
            Snapshots = new()
            {
                new StockSnapshotExportRow { SnapshotDate = oldDay, Account = "招行", Equity = 99999m },  // 同日期同账户 → 跳过
                new StockSnapshotExportRow { SnapshotDate = today, Account = "招行", Equity = 13000m }    // 写入
            },
            SnapshotHoldings = new()
            {
                new StockSnapshotHoldingExportRow { SnapshotDate = oldDay, Account = "招行", Code = "600036", Shares = 800m, Price = 11.25m, CostPrice = 10m, MarketValue = 9000m },
                new StockSnapshotHoldingExportRow { SnapshotDate = today, Account = "招行", Code = "600036", Shares = 800m, Price = 16m, CostPrice = 10m, MarketValue = 12800m }
            },
            RuleSignals = new()
            {
                new StockRuleSignalExportRow { SignalDate = oldDay, Code = "600036", Account = "招行", Weight = 0.75m, Price = 11.25m, Action = "reduce", Alert = "旧的" },
                new StockRuleSignalExportRow { SignalDate = today, Code = "600036", Account = "招行", Weight = 0.98m, Price = 16m, Action = "reduce", Alert = "新的" }
            }
        };
        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = true, Mode = "merge", Ledger = mergeLedger });

        Assert.True(result.Success);
        Assert.True(result.Applied);
        Assert.Equal("merge", result.Mode);
        Assert.Equal(1, result.Counts["holdings"]);            // 只写 000001
        Assert.Equal(1, result.Counts["trades"]);              // 只写新分红
        Assert.Equal(1, result.Counts["cashes"]);              // 只写华泰
        Assert.Equal(1, result.Counts["capitalFlows"]);        // 只写新出金
        Assert.Equal(1, result.Counts["snapshots"]);           // 只写今天
        Assert.Equal(1, result.Counts["snapshotHoldings"]);    // 只写今天
        Assert.Equal(1, result.Counts["ruleSignals"]);         // 只写今天
        Assert.Equal(1, result.Skipped["holdings"]);
        Assert.Equal(1, result.Skipped["trades"]);
        Assert.Equal(1, result.Skipped["cashes"]);
        Assert.Equal(1, result.Skipped["capitalFlows"]);
        Assert.Equal(1, result.Skipped["snapshots"]);
        Assert.Equal(1, result.Skipped["snapshotHoldings"]);
        Assert.Equal(1, result.Skipped["ruleSignals"]);
        Assert.Contains(result.Warnings, w => w.Contains("合并时跳过"));
        Assert.Contains("已合并", result.Message);

        using var db = factory.CreateDbContext();
        Assert.Equal(2, db.StockHoldings.Count());                       // 原 600036 保留，另加 000001
        Assert.Equal(800m, db.StockHoldings.Single(h => h.Code == "600036").Shares);  // 库里的股数没被备份改写
        Assert.Equal(3, db.StockTrades.Count());                         // 原 2 笔 + 新分红
        Assert.Equal(3000m, db.StockAccountCashes.Single(c => c.Account == "招行").Cash); // 现金库里优先，没有被 9999 覆盖
        Assert.Equal(2, db.StockCapitalFlows.Count());
        Assert.Equal(2, db.StockDailySnapshots.Count());
        Assert.Equal(12000m, db.StockDailySnapshots.Single(s => s.SnapshotDate == oldDay).Equity);  // 旧快照未被 99999 覆盖
        Assert.Equal(2, db.StockSnapshotHoldings.Count());
        Assert.Equal("单票 75%，超过 40%", db.StockRuleSignals.Single(s => s.SignalDate == oldDay).Alert);  // 旧信号未被覆盖
    }

    [Fact]
    public async Task Restore_Merge_WithoutConfirm_IsPreviewOnly()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);
        var ledger = new StockLedgerExportDto
        {
            Holdings = new()
            {
                new StockHoldingExportRow { Code = "600036", Name = "招商银行", Shares = 800m, CostPrice = 10m, Account = "招行" },
                new StockHoldingExportRow { Code = "000001", Name = "平安银行", Shares = 500m, CostPrice = 12m, Account = "华泰" }
            }
        };

        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest { Confirm = false, Mode = "merge", Ledger = ledger });

        Assert.True(result.Success);
        Assert.False(result.Applied);
        Assert.Equal(1, result.Counts["holdings"]);
        Assert.Equal(1, result.Skipped["holdings"]);
        Assert.Contains("合并", result.Message);
        Assert.Contains("未确认", result.Message);
        using var db = factory.CreateDbContext();
        Assert.Equal(1, db.StockHoldings.Count());   // 预检不落盘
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

    private static StockLedgerExportDto ConflictLedger()
    {
        var day = new DateTime(2026, 6, 30);
        return new StockLedgerExportDto
        {
            Holdings = new()
            {
                new StockHoldingExportRow { Code = "600036", Account = "招行", Name = "招商银行", Shares = 900m, CostPrice = 12m, CreatedAt = DateTime.UtcNow }
            },
            Cashes = new()
            {
                new StockCashExportRow { Account = "招行", Cash = 9999m, UpdatedAt = DateTime.UtcNow }
            },
            Snapshots = new()
            {
                new StockSnapshotExportRow { SnapshotDate = day, Account = "招行", Equity = 99999m }
            }
        };
    }

    [Fact]
    public async Task Restore_MergePreview_ListsConflicts_WithoutWriting()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);

        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest
        { Confirm = false, Mode = "merge", Ledger = ConflictLedger() });

        Assert.True(result.Success);
        Assert.False(result.Applied);
        Assert.Equal("keep", result.OnConflict);
        Assert.Equal(4, result.Conflicts.Count);   // Shares + CostPrice + Cash + Equity
        Assert.Contains(result.Conflicts, c => c.Table == "holdings" && c.Field == "Shares" && c.DbValue == "800" && c.BackupValue == "900" && c.Suggestion == "keep");
        Assert.Contains(result.Conflicts, c => c.Table == "holdings" && c.Field == "CostPrice" && c.DbValue == "10" && c.BackupValue == "12");
        Assert.Contains(result.Conflicts, c => c.Table == "cashes" && c.Field == "Cash" && c.DbValue == "3000" && c.BackupValue == "9999");
        Assert.Contains(result.Conflicts, c => c.Table == "snapshots" && c.Field == "Equity" && c.DbValue == "12000" && c.BackupValue == "99999");
        Assert.Contains("4 处同键不同值", result.Message);
        using var db = factory.CreateDbContext();
        Assert.Equal(800m, db.StockHoldings.Single().Shares);   // 预检没改库
    }

    [Fact]
    public async Task Restore_MergeKeep_DoesNotOverwriteConflictingValues()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);

        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest
        { Confirm = true, Mode = "merge", OnConflict = "keep", Ledger = ConflictLedger() });

        Assert.True(result.Success);
        Assert.Equal(4, result.Conflicts.Count);
        Assert.Equal(0, result.Overwritten.Values.Sum());
        Assert.Equal(3, result.Skipped.Values.Sum());  // 三张表各一行冲突，keep 下整行跳过
        using var db = factory.CreateDbContext();
        Assert.Equal(800m, db.StockHoldings.Single().Shares);
        Assert.Equal(10m, db.StockHoldings.Single().CostPrice);
        Assert.Equal(3000m, db.StockAccountCashes.Single().Cash);
        Assert.Equal(12000m, db.StockDailySnapshots.Single().Equity);
    }

    [Fact]
    public async Task Restore_MergeOverwrite_UpdatesOnlyNonKeyFields()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);

        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest
        { Confirm = true, Mode = "merge", OnConflict = "overwrite", Ledger = ConflictLedger() });

        Assert.True(result.Success);
        Assert.Equal("overwrite", result.OnConflict);
        Assert.Equal(4, result.Conflicts.Count);
        Assert.All(result.Conflicts, c => Assert.Equal("overwrite", c.Suggestion));
        Assert.Equal(1, result.Overwritten["holdings"]);
        Assert.Equal(1, result.Overwritten["cashes"]);
        Assert.Equal(1, result.Overwritten["snapshots"]);
        Assert.Contains("覆盖 3 处", result.Message);
        using var db = factory.CreateDbContext();
        var h = db.StockHoldings.Single();
        Assert.Equal(900m, h.Shares);
        Assert.Equal(12m, h.CostPrice);
        Assert.Equal("600036", h.Code);   // 唯一键不变，没有重复插入
        Assert.Equal("招行", h.Account);
        Assert.Equal(1, db.StockHoldings.Count());
        Assert.Equal(9999m, db.StockAccountCashes.Single().Cash);
        Assert.Equal(99999m, db.StockDailySnapshots.Single().Equity);
        Assert.Equal(2, db.StockTrades.Count());   // 流水不动
    }

    [Fact]
    public async Task Restore_RejectsUnknownConflictPolicy()
    {
        var factory = await NewDbAsync(SeedFullLedger);
        var svc = NewService(factory);

        var result = await svc.RestoreAsync(new StockLedgerRestoreRequest
        { Confirm = false, Mode = "merge", OnConflict = "bogus", Ledger = ConflictLedger() });

        Assert.False(result.Success);
        Assert.Contains("不认识冲突策略", result.Message);
    }
}
