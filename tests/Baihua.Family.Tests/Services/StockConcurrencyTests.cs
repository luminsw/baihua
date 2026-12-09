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
/// 并发写入不丢更新。
///
/// 背景（真实接口压测暴露）：所有写操作都是「读持仓 → 内存里改 → SaveChanges 写绝对值」，
/// 且读发生在事务开始之前。20 路并发导入各买 100 股时，每个请求都读到 1000、各自算出 1100、
/// 最后一个提交覆盖前面 —— 服务 20 次全返回 success，最终持仓只多了 100 股。
/// 修复方式是进程内写闸门把「读-改-写」整体串行。
/// </summary>
public class StockConcurrencyTests
{
    private const string Code = "600036";

    /// <summary>
    /// 用临时文件而不是 :memory:——后者每个连接是独立的库，
    /// 且共享单连接在并发下会抛「connection busy」，测不出现实里的 lost update。
    /// </summary>
    private static (PooledDbContextFactory<FamilyDbContext> Factory, string Path) NewFileDb()
    {
        var path = Path.Combine(Path.GetTempPath(), $"baihua-conc-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<FamilyDbContext>()
            .UseSqlite($"Data Source={path}")
            .Options;
        return (new PooledDbContextFactory<FamilyDbContext>(options), path);
    }

    private static StockPortfolioService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    private static async Task SeedAsync(PooledDbContextFactory<FamilyDbContext> factory, decimal shares, decimal cash)
    {
        using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.StockHoldings.Add(new StockHolding
        {
            Code = Code, Name = "招商银行", Shares = shares, CostPrice = 38.5m,
            OpenDate = new DateTime(2026, 11, 25), Account = "E2E-C", Note = "种子",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        db.StockTrades.Add(new StockTrade
        {
            Code = Code, Account = "E2E-C", Side = "buy", Shares = shares, Price = 38.5m,
            Fee = 5m, RealizedPnl = 0m, TradeDate = new DateTime(2026, 11, 25),
            Note = "种子", CreatedAt = DateTime.UtcNow
        });
        db.StockAccountCashes.Add(new StockAccountCash
        {
            Account = "E2E-C", Cash = cash, UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ConcurrentImports_DoNotLoseShareUpdates()
    {
        var (factory, path) = NewFileDb();
        try
        {
            const int writers = 20;
            const decimal perTrade = 100m;
            await SeedAsync(factory, 1000m, 500000m);
            var svc = NewService(factory);

            // 每路用不同价格，避免「同一天同价同量」被去重签名判成重复粘贴。
            // 必须 Task.Run：Microsoft.Data.Sqlite 的异步 API 是同步实现，直接 await 会让 20 个
            // 「并发」调用在线程上串行跑完，测不出竞争（无锁时也会假通过）。
            var tasks = Enumerable.Range(0, writers).Select(i =>
                Task.Run(async () => await svc.ImportTradesAsync(new StockTradeImportRequest
                {
                    Text = $"2026-11-26\t{Code}\t招商银行\t买入\t{38.5m + i * 0.01m:F2}\t{perTrade}\t0",
                    Account = "E2E-C",
                    DryRun = false
                }))).ToList();

            var results = await Task.WhenAll(tasks);

            Assert.All(results, r => Assert.True(r.Success, r.Message));
            Assert.Equal(writers, results.Sum(r => r.Applied));

            using var db = factory.CreateDbContext();
            var holding = await db.StockHoldings.AsNoTracking().SingleAsync(h => h.Code == Code);
            var buyShares = await db.StockTrades.AsNoTracking()
                .Where(t => t.Code == Code && t.Side == "buy")
                .SumAsync(t => t.Shares);
            var tradeCount = await db.StockTrades.AsNoTracking().CountAsync();

            // 丢更新的表现就是这里只有 1100（只加上最后一次），而不是 3000
            Assert.Equal(1000m + writers * perTrade, holding.Shares);
            Assert.Equal(holding.Shares, buyShares);
            Assert.Equal(writers + 1, tradeCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task ConcurrentCashUpdates_DoNotLoseBalance()
    {
        var (factory, path) = NewFileDb();
        try
        {
            await SeedAsync(factory, 1000m, 0m);
            var svc = NewService(factory);

            // 20 路各自入金 1000 元：最终本金与现金都必须累加到 20000
            var tasks = Enumerable.Range(0, 20).Select(_ =>
                Task.Run(async () => await svc.RecordCapitalFlowAsync(new StockCapitalFlowRequest
                {
                    Account = "E2E-C",
                    Amount = 1000m,
                    Type = "deposit",
                    FlowDate = new DateTime(2026, 11, 20)
                }))).ToList();

            await Task.WhenAll(tasks);

            using var db = factory.CreateDbContext();
            var cash = await db.StockAccountCashes.AsNoTracking().SingleAsync(c => c.Account == "E2E-C");
            var flows = await db.StockCapitalFlows.AsNoTracking().CountAsync();

            Assert.Equal(20000m, cash.Cash);
            Assert.Equal(20, flows);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
