using System.Reflection;
using System.Text;
using System.Text.Json;
using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 流式导出：取数与写 JSON 是同一份 Utf8JsonWriter 实现，外层 15 个属性名是手写的，
/// 最容易出的错是「以后 DTO 加了字段但 writer 没同步」——所以用反射把 DTO 属性全集
/// 和输出顶层属性名逐一比对，而不是拿 GetExportAsync 当对照（它已是流式版的薄包装，
/// 自己比自己没有意义）。
///
/// 另外验证两种口径（HTTP camelCase / 备份 PascalCase）字段集合相同、都能被恢复预检读回去。
/// </summary>
public class StockLedgerExportStreamTests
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

    // 全量 16 条；cutoff = -5 天时增量 9 条（持仓 2 + 现金 2 恒为全量，其余五表各只剩 1 条）
    private static readonly DateTime Old = DateTime.UtcNow.AddDays(-10);
    private static readonly DateTime Recent = DateTime.UtcNow.AddDays(-1);
    private static readonly DateTime Cutoff = DateTime.UtcNow.AddDays(-5);

    private static void SeedLedger(FamilyDbContext db)
    {
        var oldDay = new DateTime(2026, 6, 1);
        var newDay = new DateTime(2026, 7, 1);

        foreach (var (code, name) in new[] { ("600036", "招商银行"), ("000001", "平安银行") })
            db.StockHoldings.Add(new StockHolding
            {
                Code = code, Name = name, Shares = 800m, CostPrice = 10m, Account = "招行",
                OpenDate = oldDay, CreatedAt = Old, UpdatedAt = Old
            });

        foreach (var (i, created) in new[] { (1, Old), (2, Old), (3, Recent) })
            db.StockTrades.Add(new StockTrade
            {
                Code = "600036", Account = "招行", Side = "buy", Shares = 100m * i, Price = 10m,
                TradeDate = oldDay.AddDays(i), CreatedAt = created
            });

        foreach (var (account, cash) in new[] { ("招行", 3000m), ("华泰", 1000m) })
            db.StockAccountCashes.Add(new StockAccountCash { Account = account, Cash = cash, UpdatedAt = Old });

        foreach (var (i, created) in new[] { (1, Old), (2, Old), (3, Recent) })
            db.StockCapitalFlows.Add(new StockCapitalFlow
            {
                Account = "招行", Type = "deposit", Amount = 1000m * i,
                FlowDate = oldDay.AddDays(i), CreatedAt = created
            });

        foreach (var (day, created) in new[] { (oldDay, Old), (newDay, Recent) })
        {
            db.StockDailySnapshots.Add(new StockDailySnapshot
            {
                SnapshotDate = day, Account = "招行", HoldingCount = 1, CostValue = 8000m,
                MarketValue = 9000m, Cash = 3000m, Equity = 12000m, Principal = 10000m,
                RealProfit = 2000m, CreatedAt = created
            });
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = day, Account = "招行", Code = "600036", Name = "招商银行",
                Shares = 800m, CostPrice = 10m, Price = 11.25m, MarketValue = 9000m, CreatedAt = created
            });
            db.StockRuleSignals.Add(new StockRuleSignal
            {
                SignalDate = day, Code = "600036", Name = "招商银行", Account = "招行",
                Weight = 0.75m, Price = 11.25m, Action = "reduce", Alert = created == Old ? "旧信号" : "新信号",
                CreatedAt = created
            });
        }
    }

    private static async Task<(string Text, StockLedgerExportMeta Meta)> WriteAsync(
        StockPortfolioService svc, StockLedgerExportStyle style, DateTime? since = null)
    {
        using var ms = new MemoryStream();
        var meta = await svc.WriteExportAsync(ms, style, since);
        return (Encoding.UTF8.GetString(ms.ToArray()), meta);
    }

    private static StockLedgerExportDto Parse(string text) =>
        JsonSerializer.Deserialize<StockLedgerExportDto>(text,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static string[] DtoPropertyNames() => typeof(StockLedgerExportDto)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Select(p => p.Name).ToArray();

    private static string[] TopLevelNames(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
    }

    [Theory]
    [InlineData(StockLedgerExportStyle.Api)]
    [InlineData(StockLedgerExportStyle.File)]
    public async Task TopLevelProperties_ExactlyMatchDto_NoDrift(StockLedgerExportStyle style)
    {
        var factory = await NewDbAsync(SeedLedger);
        var (text, _) = await WriteAsync(NewService(factory), style);

        var expected = DtoPropertyNames()
            .Select(n => style == StockLedgerExportStyle.Api
                ? JsonNamingPolicy.CamelCase.ConvertName(n)
                : n)
            .OrderBy(n => n, StringComparer.Ordinal).ToArray();

        Assert.Equal(expected, TopLevelNames(text).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal(16, expected.Length);   // DTO 加字段时这条会先红，提醒两处同步（16 = 原 15 + Allocation）
    }

    [Fact]
    public async Task ApiStyle_IsCamelCase_AndCompact()
    {
        var factory = await NewDbAsync(SeedLedger);
        var (text, _) = await WriteAsync(NewService(factory), StockLedgerExportStyle.Api);

        // 用顶层属性名判断命名口径，不用全文 Contains：Counts 字典的 key 恰好是小写 holdings，
        // 全文匹配会把两种口径都判成「既有大写又有小写」。
        Assert.Contains("holdings", TopLevelNames(text));
        Assert.DoesNotContain("Holdings", TopLevelNames(text));
        Assert.DoesNotContain("\n  \"", text);   // 无缩进
        Assert.Contains("招商银行", text);       // UnsafeRelaxedJsonEscaping 生效，中文不转义
    }

    [Fact]
    public async Task FileStyle_IsPascalCase_AndIndented()
    {
        var factory = await NewDbAsync(SeedLedger);
        var (text, _) = await WriteAsync(NewService(factory), StockLedgerExportStyle.File);

        Assert.Contains("Holdings", TopLevelNames(text));
        Assert.DoesNotContain("holdings", TopLevelNames(text));
        Assert.Contains("\n  \"", text);   // 备份是给人读的明文，缩进打开
        Assert.Contains("招商银行", text);
    }

    [Fact]
    public async Task FullExport_CountsMatchEveryArray()
    {
        var factory = await NewDbAsync(SeedLedger);
        var (text, meta) = await WriteAsync(NewService(factory), StockLedgerExportStyle.Api);
        var dto = Parse(text);

        Assert.Equal(ExportModes.Full, dto.Mode);
        Assert.Null(dto.Since);
        Assert.Equal(ExportModes.Full, meta.Mode);
        Assert.Null(meta.Since);
        Assert.Equal(16, meta.Total);
        AssertCountsMatchArrays(dto, meta);
    }

    [Fact]
    public async Task Incremental_FiltersOnlyFlowTables_HoldingsAndCashesStayFull()
    {
        var factory = await NewDbAsync(SeedLedger);
        var (text, meta) = await WriteAsync(NewService(factory), StockLedgerExportStyle.Api, Cutoff);
        var dto = Parse(text);

        Assert.Equal(ExportModes.Incremental, dto.Mode);
        Assert.Equal(ExportModes.Incremental, meta.Mode);
        Assert.NotNull(dto.Since);
        Assert.Equal(DateTimeKind.Utc, dto.Since!.Value.Kind);   // 手写 DateTime 容易丢时区，这里验格式
        Assert.Equal(9, meta.Total);

        Assert.Equal(2, dto.Holdings.Count);          // 当前状态：全量
        Assert.Single(dto.Trades);                   // 流水：只带增量
        Assert.Equal(2, dto.Cashes.Count);            // 当前状态：全量
        Assert.Single(dto.CapitalFlows);
        Assert.Single(dto.Snapshots);
        Assert.Single(dto.SnapshotHoldings);
        Assert.Single(dto.RuleSignals);
        Assert.Equal("新信号", dto.RuleSignals[0].Alert);
        AssertCountsMatchArrays(dto, meta);
    }

    [Fact]
    public async Task Incremental_WarningsExplainMergeOnly()
    {
        var factory = await NewDbAsync(SeedLedger);
        var (_, meta) = await WriteAsync(NewService(factory), StockLedgerExportStyle.File, Cutoff);

        Assert.Contains(meta.Warnings, w => w.Contains("必须用 merge 恢复"));
    }

    [Theory]
    [InlineData(StockLedgerExportStyle.Api)]
    [InlineData(StockLedgerExportStyle.File)]
    public async Task BothStyles_CountsMatchArrays(StockLedgerExportStyle style)
    {
        var factory = await NewDbAsync(SeedLedger);
        var (text, meta) = await WriteAsync(NewService(factory), style);
        AssertCountsMatchArrays(Parse(text), meta);
    }

    private static void AssertCountsMatchArrays(StockLedgerExportDto dto, StockLedgerExportMeta meta)
    {
        Assert.Equal(dto.Holdings.Count, meta.Counts["holdings"]);
        Assert.Equal(dto.Trades.Count, meta.Counts["trades"]);
        Assert.Equal(dto.Cashes.Count, meta.Counts["cashes"]);
        Assert.Equal(dto.CapitalFlows.Count, meta.Counts["capitalFlows"]);
        Assert.Equal(dto.Snapshots.Count, meta.Counts["snapshots"]);
        Assert.Equal(dto.SnapshotHoldings.Count, meta.Counts["snapshotHoldings"]);
        Assert.Equal(dto.RuleSignals.Count, meta.Counts["ruleSignals"]);
        Assert.Equal(dto.Counts.Count, meta.Counts.Count);
        foreach (var key in meta.Counts.Keys)
            Assert.Equal(dto.Counts[key], meta.Counts[key]);   // JSON 里的 Counts 与 meta 必须同源
        Assert.Equal(meta.Total, dto.Counts.Values.Sum());
    }

    [Theory]
    [InlineData(StockLedgerExportStyle.Api)]
    [InlineData(StockLedgerExportStyle.File)]
    public async Task BothStyles_RoundTrip_RestorePreviewAcceptsThem(StockLedgerExportStyle style)
    {
        var factory = await NewDbAsync(SeedLedger);
        var svc = NewService(factory);
        var (text, _) = await WriteAsync(svc, style);
        var dto = Parse(text);

        var preview = await svc.RestoreAsync(new StockLedgerRestoreRequest
        {
            Confirm = false, Mode = "replace", Ledger = dto
        });

        Assert.True(preview.Success, preview.Message);
        Assert.False(preview.Applied);
        Assert.Equal(16, preview.Counts.Values.Sum());
    }

    [Fact]
    public async Task IncrementalFile_ReplaceRestore_IsRejected()
    {
        var factory = await NewDbAsync(SeedLedger);
        var svc = NewService(factory);
        var (text, _) = await WriteAsync(svc, StockLedgerExportStyle.File, Cutoff);

        var replace = await svc.RestoreAsync(new StockLedgerRestoreRequest
        {
            Confirm = false, Mode = "replace", Ledger = Parse(text)
        });
        Assert.False(replace.Success);
        Assert.Contains("增量", replace.Message);

        var merge = await svc.RestoreAsync(new StockLedgerRestoreRequest
        {
            Confirm = false, Mode = "merge", Ledger = Parse(text)
        });
        Assert.True(merge.Success, merge.Message);
    }

    [Fact]
    public async Task BackupService_WritesPascalCase_AndLeavesNoTmp()
    {
        var factory = await NewDbAsync(SeedLedger);
        var dir = Path.Combine(Path.GetTempPath(), "bh-stream-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Stock:BackupDirectory"] = dir,
                ["Stock:BackupKeep"] = "14",
                ["Stock:BackupEnabled"] = "true"
            }).Build();
            var backup = new StockLedgerBackupService(NewService(factory), config,
                NullLogger<StockLedgerBackupService>.Instance);

            var r = await backup.CreateAsync("close");

            Assert.True(r.Success, r.Message);
            Assert.Equal(16, r.Counts.Values.Sum());
            var text = await File.ReadAllTextAsync(r.Path!);
            Assert.Contains("\"Holdings\":", text);   // 备份文件仍是 PascalCase，历史约定不能破
            Assert.Contains("\n  \"", text);
            Assert.False(File.Exists(r.Path + ".tmp"));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            Assert.Single(backup.ListFiles());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// 模拟 ASP.NET Core 的 Response.Body（AllowSynchronousIO=false）。
    /// JsonSerializer.Serialize(Utf8JsonWriter, ...) 内部会调 writer.Flush()（同步），
    /// 若 writer 直接挂在目标流上就会抛 InvalidOperationException——而 MemoryStream 不禁同步 IO，
    /// 普通单测完全测不出来，必须用一个显式拒绝同步写的流来兜住。
    /// </summary>
    private sealed class SyncIoForbiddenStream : Stream
    {
        private readonly MemoryStream _inner = new();
        public bool SyncWriteAttempted { get; private set; }
        public bool SyncFlushAttempted { get; private set; }

        public byte[] ToArray() => _inner.ToArray();

        public override void Write(byte[] buffer, int offset, int count)
        {
            SyncWriteAttempted = true;
            throw new InvalidOperationException("Synchronous operations are disallowed");
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            SyncWriteAttempted = true;
            throw new InvalidOperationException("Synchronous operations are disallowed");
        }
        public override void WriteByte(byte value)
        {
            SyncWriteAttempted = true;
            throw new InvalidOperationException("Synchronous operations are disallowed");
        }
        public override void Flush()
        {
            SyncFlushAttempted = true;
            throw new InvalidOperationException("Synchronous operations are disallowed");
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => _inner.WriteAsync(buffer, offset, count, ct);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
            => _inner.WriteAsync(buffer, ct);
        public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(StockLedgerExportStyle.Api)]
    [InlineData(StockLedgerExportStyle.File)]
    public async Task StreamExport_NeverUsesSynchronousIO(StockLedgerExportStyle style)
    {
        var factory = await NewDbAsync(SeedLedger);
        var sink = new SyncIoForbiddenStream();

        var meta = await NewService(factory).WriteExportAsync(sink, style);

        Assert.Equal(16, meta.Total);
        Assert.False(sink.SyncWriteAttempted);
        Assert.False(sink.SyncFlushAttempted);
        Assert.Equal(16, Parse(Encoding.UTF8.GetString(sink.ToArray())).Counts.Values.Sum());
    }

    [Fact]
    public async Task EmptyLedger_BackupWritesNothing_AndLeavesNoTmp()
    {
        var factory = await NewDbAsync();
        var dir = Path.Combine(Path.GetTempPath(), "bh-stream-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Stock:BackupDirectory"] = dir
            }).Build();
            var backup = new StockLedgerBackupService(NewService(factory), config,
                NullLogger<StockLedgerBackupService>.Instance);

            var r = await backup.CreateAsync("close");

            Assert.False(r.Success);
            Assert.Contains("账本还是空的", r.Message);
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
