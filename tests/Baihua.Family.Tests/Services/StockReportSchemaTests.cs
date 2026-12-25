using Baihua.Data;
using Baihua.Family.Tests.TestDoubles;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 老库补表回归：新报告表必须能由 DatabaseInitializer 在**已存在其它表**的库上自动补齐，
/// 因为本库初始化只补缺失的表、不给已有表加列，且真实账本库不能重建。
/// 做法：先用 EF 的建表脚本剔除新表，造出一个「老库」，再跑一次初始化看表是否出现。
/// </summary>
public class StockReportSchemaTests : IDisposable
{
    private readonly string _tempHome;

    public StockReportSchemaTests()
    {
        _tempHome = Path.Combine(Path.GetTempPath(), "baihua-report-schema-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempHome);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempHome, recursive: true); } catch { }
    }

    [Fact]
    public async Task 老库启动时自动补齐StockAnalysisReports表()
    {
        var dbPath = Path.Combine(_tempHome, "baihua.db");

        // 1) 造老库：执行当前模型建表脚本，但剔除新表的 CREATE TABLE / 索引
        await using (var seed = new FamilyDbContext(
                         new DbContextOptionsBuilder<FamilyDbContext>()
                             .UseSqlite($"Data Source={dbPath}").Options))
        {
            var statements = seed.Database.GenerateCreateScript()
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => s.Length > 0)
                .Where(s => !s.Contains("\"StockAnalysisReports\"", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var sql in statements)
            {
                var escaped = sql.Replace("{", "{{").Replace("}", "}}");
                // EF 生成的建表脚本不是用户输入，标识符无法参数化（同 DatabaseInitializer）
#pragma warning disable EF1003
                await seed.Database.ExecuteSqlRawAsync(escaped + ";");
#pragma warning restore EF1003
            }

            var before = await seed.Database
                .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table'")
                .ToListAsync();
            Assert.DoesNotContain("StockAnalysisReports", before);
            Assert.Contains("StockHoldings", before);   // 确实是「已有表」的老库
        }

        // 2) 走产品初始化路径（与宿主启动时同一段逻辑）
        var services = new ServiceCollection();
        services.AddLogging();
        TestSqliteDb.ConfigureSqlite(services, dbPath, dbPath);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var result = await DatabaseInitializer.InitializeAsync(
            scope.ServiceProvider, NullLogger.Instance);

        Assert.True(result.AllSucceeded, string.Join("；", result.Messages));

        // 3) 新表出现，且原有表还在（没有重建库）
        await using var check = await provider
            .GetRequiredService<IDbContextFactory<FamilyDbContext>>().CreateDbContextAsync();
        var after = await check.Database
            .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table'")
            .ToListAsync();
        Assert.Contains("StockAnalysisReports", after);
        Assert.Contains("StockHoldings", after);
    }
}
