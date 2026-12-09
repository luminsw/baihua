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
/// 阈值调参：按历史信号的权重重新判「会不会被点名」，统计点名条数与相对基准的超额。
/// 行情源传 null（拉 K 线降级），所以这里只断言「点名条数 / 阈值规整」，
/// 涨跌统计在无 K 线时必须为空且给出说明。
/// </summary>
public class StockRuleTuningTests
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

    private static void SeedSignals(FamilyDbContext db)
    {
        // 三只票、权重 0.28 / 0.42 / 0.55，日期都在最近几天内
        db.StockRuleSignals.AddRange(
            new StockRuleSignal
            {
                SignalDate = DateTime.Today.AddDays(-5), Code = "600036", Name = "招商银行", Account = "招行",
                Weight = 0.28m, Price = 40m, Action = "hold", Alert = "", CreatedAt = DateTime.UtcNow
            },
            new StockRuleSignal
            {
                SignalDate = DateTime.Today.AddDays(-4), Code = "000001", Name = "平安银行", Account = "华泰",
                Weight = 0.42m, Price = 12m, Action = "reduce", Alert = "权重超 40%", CreatedAt = DateTime.UtcNow
            },
            new StockRuleSignal
            {
                SignalDate = DateTime.Today.AddDays(-3), Code = "601318", Name = "中国平安", Account = "华泰",
                Weight = 0.55m, Price = 50m, Action = "reduce", Alert = "权重超 40%", CreatedAt = DateTime.UtcNow
            });
    }

    [Fact]
    public async Task Tuning_CountsFlaggedByThreshold()
    {
        var factory = await NewDbAsync(SeedSignals);
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180, new[] { 0.30m, 0.40m, 0.50m });

        Assert.Equal(3, result.SignalCount);
        Assert.Equal(3, result.CodeCount);
        Assert.Equal(0.40m, result.CurrentThreshold);
        Assert.Equal(3, result.Candidates.Count);

        // 严格大于：0.28 在任何阈值下都不算
        var at30 = result.Candidates.Single(c => c.Threshold == 0.30m);
        Assert.Equal(2, at30.FlaggedCount);
        var at40 = result.Candidates.Single(c => c.Threshold == 0.40m);
        Assert.Equal(2, at40.FlaggedCount);
        var at50 = result.Candidates.Single(c => c.Threshold == 0.50m);
        Assert.Equal(1, at50.FlaggedCount);

        // 基准 = 全样本 3 条
        Assert.Equal(3, result.Baseline.FlaggedCount);
        Assert.Equal(-1m, result.Baseline.Threshold);

        // 无行情：Measured 为 0，并明确说明原因
        Assert.All(result.Candidates, c => Assert.Equal(0, c.Measured));
        Assert.Contains(result.Notes, n => n.Contains("K 线"));
    }

    [Fact]
    public async Task Tuning_DefaultThresholds_AreNormalised()
    {
        var factory = await NewDbAsync(SeedSignals);
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        Assert.Equal(5, result.Candidates.Count);
        Assert.Equal(new[] { 0.30m, 0.35m, 0.40m, 0.45m, 0.50m }, result.Candidates.Select(c => c.Threshold).ToArray());
    }

    [Fact]
    public async Task Tuning_EmptySignals_ExplainsHowToGetData()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        Assert.Equal(0, result.SignalCount);
        Assert.Empty(result.Candidates);
        Assert.NotEmpty(result.Notes);
        Assert.Contains(result.Notes, n => n.Contains("快照"));
    }

    private static void SeedSnapshotDetails(FamilyDbContext db)
    {
        // 两个快照日，每账户 3 只持仓；总资产（市值+现金）依次为 100 / 50
        var day1 = DateTime.Today.AddDays(-40);
        var day2 = DateTime.Today.AddDays(-10);
        foreach (var (date, equity) in new[] { (day1, 100m), (day2, 50m) })
        {
            db.StockDailySnapshots.Add(new StockDailySnapshot
            {
                SnapshotDate = date, Account = "E2E-H", HoldingCount = 3, CostValue = 100m,
                MarketValue = 100m, Cash = 0m, Equity = equity, Principal = 100m, RealProfit = 0m,
                CreatedAt = DateTime.UtcNow
            });
            // day1：60 / 30 / 10 → 权重 0.6 / 0.3 / 0.1
            // day2：总资产 50，持仓市值 40 / 6 / 4 → 0.8 / 0.12 / 0.08
            var mvs = date == day1 ? new[] { 60m, 30m, 10m } : new[] { 40m, 6m, 4m };
            var codes = new[] { "600036", "000001", "601318" };
            for (var i = 0; i < codes.Length; i++)
            {
                db.StockSnapshotHoldings.Add(new StockSnapshotHolding
                {
                    SnapshotDate = date, Account = "E2E-H", Code = codes[i], Name = codes[i],
                    Shares = mvs[i], CostPrice = 1m, Price = 1m, MarketValue = mvs[i],
                    CreatedAt = DateTime.UtcNow
                });
            }
        }
    }

    [Fact]
    public async Task Tuning_PrefersSnapshotDetails_ForPortfolioReplay()
    {
        var factory = await NewDbAsync(SeedSnapshotDetails);
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180, new[] { 0.30m, 0.40m, 0.60m });

        Assert.Equal("holdings", result.Source);
        Assert.Equal(2, result.SnapshotDateCount);
        Assert.Equal(6, result.SampleCount);   // 2 天 × 3 只
        Assert.Equal(6, result.Baseline.FlaggedCount);

        // 权重 > 0.30 的样本：day1 的 0.6；day2 的 0.8 → 2 条
        Assert.Equal(2, result.Candidates.Single(c => c.Threshold == 0.30m).FlaggedCount);
        // 严格大于 0.60：day1 的 0.60 不算，只剩 day2 的 0.8 → 1 条
        Assert.Equal(1, result.Candidates.Single(c => c.Threshold == 0.60m).FlaggedCount);
        Assert.Equal(2, result.Candidates.Single(c => c.Threshold == 0.40m).FlaggedCount);

        Assert.Contains(result.Notes, n => n.Contains("回放样本"));
    }

    [Fact]
    public async Task Tuning_DetailsWithZeroEquity_ExplainsWhy()
    {
        var factory = await NewDbAsync(db =>
        {
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = DateTime.Today.AddDays(-5), Account = "E2E-H", Code = "600036", Name = "招商银行",
                Shares = 100m, CostPrice = 1m, Price = 0m, MarketValue = 0m, CreatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        Assert.Equal("holdings", result.Source);
        Assert.Equal(0, result.SampleCount);
        Assert.Empty(result.Candidates);
        Assert.Contains(result.Notes, n => n.Contains("总资产为 0"));
    }
}
