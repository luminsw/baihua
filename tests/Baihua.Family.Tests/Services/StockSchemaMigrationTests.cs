using Baihua.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 股票 schema 迁移（DatabaseInitializer.MigrateStockSchemaAsync）幂等回归：
/// 老库唯一索引 Code → (Code, Account)，缺 Account 列时补列；重复执行不报错。
/// </summary>
public class StockSchemaMigrationTests
{
    [Fact]
    public async Task Migrate_LegacySchema_RebuildsIndexAndAddsColumn_Idempotent()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        // 模拟老库：StockHoldings 唯一索引在 Code；StockTrades 无 Account 列
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "CREATE TABLE StockHoldings (Id INTEGER PRIMARY KEY, Code TEXT, Account TEXT);" +
                "CREATE UNIQUE INDEX IX_StockHoldings_Code ON StockHoldings(Code);" +
                "CREATE TABLE StockTrades (Id INTEGER PRIMARY KEY, Code TEXT);";
            await cmd.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        using var db = new FamilyDbContext(options);

        await DatabaseInitializer.MigrateStockSchemaAsync(db, NullLogger.Instance);
        await DatabaseInitializer.MigrateStockSchemaAsync(db, NullLogger.Instance); // 幂等

        long Scalar(string sql)
        {
            using var c = conn.CreateCommand();
            c.CommandText = sql;
            return Convert.ToInt64(c.ExecuteScalar());
        }

        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name='IX_StockHoldings_Code';"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name='IX_StockHoldings_Code_Account';"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM pragma_table_info('StockTrades') WHERE name='Account';"));
    }
}