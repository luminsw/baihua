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
/// 批量拉 K 线的并发行为：既要真的并发（串行时 10 只票要等 10 个来回），
/// 又不能把外部接口打死（东财会重置连接、腾讯 WAF 会返 501）。
///
/// 断言用「同时在飞的最大值」而不是耗时：耗时受机器和网络影响，
/// 峰值只由限流决定，稳定可复现。
/// </summary>
public class StockKlineConcurrencyTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 100_000m, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return factory;
    }

    private static List<string> MakeBars(int days)
    {
        var rows = new List<string>(days);
        var d = new DateTime(2026, 10, 1);
        for (var i = 0; i < days; i++)
            rows.Add($"{d.AddDays(i):yyyy-MM-dd},40.00,40.00,40.50,39.50");
        return rows;
    }

    /// <summary>统计同时在飞的请求数；用 Delay 拉出重叠窗口，串行实现下峰值恒为 1</summary>
    private sealed class CountingService : StockPortfolioService
    {
        private readonly Dictionary<string, List<string>> _klines;
        private readonly object _peakLock = new();
        private int _current;
        private int _peak;
        private int _calls;

        public CountingService(
            PooledDbContextFactory<FamilyDbContext> factory, Dictionary<string, List<string>> klines)
            : base(factory, null!, NullLogger<StockPortfolioService>.Instance)
            => _klines = klines;

        public int Peak { get { lock (_peakLock) return _peak; } }

        public int Calls => Volatile.Read(ref _calls);

        protected override async Task<List<string>?> FetchKlineRawAsync(string code, int days, CancellationToken ct)
        {
            var current = Interlocked.Increment(ref _current);
            Interlocked.Increment(ref _calls);
            lock (_peakLock)
            {
                if (current > _peak) _peak = current;
            }

            try
            {
                await Task.Delay(80, ct);
                return _klines.TryGetValue(code, out var rows) ? rows : null;
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }
    }

    [Fact]
    public async Task BatchFetch_RunsConcurrently_ButCappedAtSix()
    {
        var codes = Enumerable.Range(0, 10).Select(i => $"6000{i:00}").ToArray();
        var klines = codes.ToDictionary(c => c, _ => MakeBars(60));
        var factory = await NewDbAsync();
        var svc = new CountingService(factory, klines);

        var result = await svc.GetTradePlansAsync(codes);

        Assert.Equal(10, svc.Calls);           // 每只票只打一次，没有重复请求
        Assert.Equal(10, result.Plans.Count);  // 并发没有丢代码
        Assert.True(svc.Peak > 1, $"应当并发拉取，实测峰值 {svc.Peak}");
        Assert.True(svc.Peak <= 6, $"并发数应受限于 6，实测峰值 {svc.Peak}");
    }
}
