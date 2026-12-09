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
/// 账本自动备份：收盘快照后自动落一份 JSON 到备份目录，并按保留份数轮转。
/// 这里用临时目录 + 内存配置（Stock:BackupDirectory / Stock:BackupKeep）验证，
/// 不碰真实 $BAIHUA_HOME。
/// </summary>
public class StockLedgerBackupServiceTests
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

    private static StockPortfolioService NewPortfolio(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    private static IConfiguration Config(string dir, int keep = 14) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stock:BackupDirectory"] = dir,
            ["Stock:BackupKeep"] = keep.ToString(),
            ["Stock:BackupEnabled"] = "true"
        }).Build();

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bh-backup-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SeedOneHolding(FamilyDbContext db)
    {
        db.StockHoldings.Add(new StockHolding
        {
            Code = "600036", Name = "招商银行", Shares = 1000m, CostPrice = 10m, Account = "招行",
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
    }

    [Fact]
    public async Task Create_WithData_WritesJson_WithCounts()
    {
        var factory = await NewDbAsync(SeedOneHolding);
        var dir = TempDir();
        var svc = new StockLedgerBackupService(NewPortfolio(factory), Config(dir),
            NullLogger<StockLedgerBackupService>.Instance);

        var r = await svc.CreateAsync("close");

        Assert.True(r.Success);
        Assert.True(File.Exists(r.Path));
        Assert.Equal(1, r.Counts["holdings"]);
        Assert.Equal(1, r.KeptCount);
        Assert.Contains("close", r.FileName);

        var text = await File.ReadAllTextAsync(r.Path);
        var parsed = System.Text.Json.JsonSerializer.Deserialize<StockLedgerExportDto>(text)!;
        Assert.Equal("baihua-stock-ledger", parsed.Source);
        Assert.Equal("600036", parsed.Holdings[0].Code);
        Assert.Equal(1, parsed.Counts.Values.Sum());
    }

    [Fact]
    public async Task Create_EmptyLedger_WritesNothing()
    {
        var factory = await NewDbAsync();
        var dir = TempDir();
        var svc = new StockLedgerBackupService(NewPortfolio(factory), Config(dir),
            NullLogger<StockLedgerBackupService>.Instance);

        var r = await svc.CreateAsync("close");

        Assert.False(r.Success);
        Assert.Contains("空", r.Message);
        Assert.Empty(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task Prune_KeepsOnlyLatestN()
    {
        var dir = TempDir();
        for (var i = 1; i <= 6; i++)
        {
            var path = Path.Combine(dir, $"baihua-stock-ledger-2026120{i}-120000-close.json");
            await File.WriteAllTextAsync(path, "{}");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-(6 - i)));
        }
        var svc = new StockLedgerBackupService(NewPortfolio(await NewDbAsync()), Config(dir, 3),
            NullLogger<StockLedgerBackupService>.Instance);

        var removed = svc.Prune();

        Assert.Equal(3, removed.Count);
        var left = svc.ListFiles();
        Assert.Equal(3, left.Count);
        // 新的在前，留下的都是后写的三份
        Assert.StartsWith("baihua-stock-ledger-20261206", left[0].FileName);
        Assert.StartsWith("baihua-stock-ledger-20261204", left[2].FileName);
        Assert.All(left, f => Assert.True(File.Exists(Path.Combine(dir, f.FileName))));
    }

    [Fact]
    public async Task Create_Rotates_SoTotalNeverExceedsKeep()
    {
        var factory = await NewDbAsync(SeedOneHolding);
        var dir = TempDir();
        var svc = new StockLedgerBackupService(NewPortfolio(factory), Config(dir, 2),
            NullLogger<StockLedgerBackupService>.Instance);

        // 预置 2 份旧备份（时间更早），再写一份新备份，应当只剩 2 份
        for (var i = 1; i <= 2; i++)
        {
            var path = Path.Combine(dir, $"baihua-stock-ledger-2026110{i}-120000-close.json");
            await File.WriteAllTextAsync(path, "{}");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-i));
        }

        var r = await svc.CreateAsync("manual");

        Assert.True(r.Success);
        Assert.Equal(1, r.Removed.Count);
        Assert.Equal(2, r.KeptCount);
        Assert.Equal(2, svc.ListFiles().Count);
    }
}
