using Baihua.Data;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using System.Data.Common;

namespace Baihua.Family.Tests.Helpers;

/// <summary>
/// 公司记账测试宿主：每个实例一份独立的临时 SQLite 文件（不碰真实库），
/// 通过 IDbContextFactory 提供真实 EF/SQLite 语义，测试结束删除文件。
/// </summary>
internal sealed class CompanyAccountingTestHost : IDisposable
{
    private sealed class TestDbFactory(DbContextOptions<FamilyDbContext> options) : IDbContextFactory<FamilyDbContext>
    {
        public FamilyDbContext CreateDbContext() => new(options);
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);
        public void Reset() => Interlocked.Exchange(ref _count, 0);

        private void CountCommand() => Interlocked.Increment(ref _count);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            CountCommand();
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            CountCommand();
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            CountCommand();
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            CountCommand();
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            CountCommand();
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            CountCommand();
            return ValueTask.FromResult(result);
        }
    }

    private readonly string _dbPath;
    private readonly string _attachmentRoot;
    private readonly TestDbFactory _factory;
    private readonly CommandCounter _commandCounter = new();

    public CompanyAccountingService Service { get; }
    public string AttachmentRoot => _attachmentRoot;
    public int CommandCount => _commandCounter.Count;
    public void ResetCommandCount() => _commandCounter.Reset();

    public CompanyAccountingTestHost()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"baihua-company-test-{Guid.NewGuid():N}.db");
        _attachmentRoot = Path.Combine(Path.GetTempPath(), $"baihua-company-attachments-test-{Guid.NewGuid():N}");
        var options = new DbContextOptionsBuilder<FamilyDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .AddInterceptors(_commandCounter)
            .Options;
        _factory = new TestDbFactory(options);
        using (var db = _factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }
        Service = new CompanyAccountingService(
            _factory, NullLogger<CompanyAccountingService>.Instance, _attachmentRoot);
    }

    /// <summary>直接拿一个 DbContext 读写数据库（用于构造前置数据/核对落库结果）。</summary>
    public FamilyDbContext CreateDb() => _factory.CreateDbContext();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { /* 临时文件清理失败不影响测试 */ }
        }
        try { if (Directory.Exists(_attachmentRoot)) Directory.Delete(_attachmentRoot, recursive: true); } catch { }
    }
}
