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
}
