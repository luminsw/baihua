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
/// 规则阈值的本地覆盖（调参面板里点「采用」写下的那几档）。
///
/// 这组用例盯三件事：
/// 1) 库里只存「用户明确采纳过的项」，没存的项回落到 StockRuleThresholds.Default——
///    不能出现「默认值有两份」或者「改过 A 项把 B 项也写进库」；
/// 2) 恢复默认 = 清掉那一项的覆盖（不是「写一个等于默认值的数」），全空就删行；
/// 3) 阈值真的被 ApplyRules 用上：改了止损线，触发边界必须跟着动，
///    文案里的百分比也要跟着动（还写「−15%」就是骗人）。
/// </summary>
public class StockRuleThresholdTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync(Action<FamilyDbContext>? seed = null)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        seed?.Invoke(db);
        await db.SaveChangesAsync();
        return factory;
    }

    private static StockPortfolioService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    private static StockRuleThresholdUpdateRequest Req(string rule, decimal? value)
        => new() { Rule = rule, Value = value };

    private static StockHoldingDto Holding(decimal cost, decimal price, decimal shares = 100m)
        => new()
        {
            Code = "600036", Name = "招商银行", Shares = shares, CostPrice = cost,
            Price = price, MarketValue = price * shares, CostValue = cost * shares,
            HasQuote = true, Action = "hold", OpenDate = DateTime.Today.AddDays(-30)
        };

    [Fact]
    public async Task 没有行时全是默认值()
    {
        var svc = NewService(await NewDbAsync());

        var s = await svc.GetRuleSettingsAsync();

        Assert.Equal(StockRuleThresholds.Default.MaxSingleWeight, s.MaxSingleWeight);
        Assert.Equal(StockRuleThresholds.Default.StopLossRatio, s.StopLossRatio);
        Assert.Equal(StockRuleThresholds.Default.TrailingStopRatio, s.TrailingStopRatio);
        Assert.Equal(StockRuleThresholds.Default.TakeProfitRatio, s.TakeProfitRatio);
        Assert.Equal(StockRuleThresholds.Default.MinHoldingsForConcentration, s.MinHoldingsForConcentration);
        Assert.Empty(s.CustomRules);
        Assert.False(s.Custom);
    }

    [Fact]
    public async Task 采纳一档只写这一项并标成自定义()
    {
        var svc = NewService(await NewDbAsync());

        var r = await svc.SaveRuleThresholdAsync(Req("stoploss", 0.80m));

        Assert.True(r.Success);
        Assert.Equal(new[] { "stoploss" }, r.Settings.CustomRules.ToArray());
        Assert.Equal(0.80m, r.Settings.StopLossRatio);
        // 其余四项没动过，仍然是默认值，也没有被顺手写进库
        Assert.Equal(StockRuleThresholds.Default.MaxSingleWeight, r.Settings.MaxSingleWeight);
    }

    [Fact]
    public async Task 采纳后库里只有这一列有值()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.SaveRuleThresholdAsync(Req("concentration", 0.35m));

        using var db = factory.CreateDbContext();
        var row = await db.StockRuleSettings.SingleAsync();
        Assert.Equal(0.35m, row.MaxSingleWeight);
        Assert.Null(row.StopLossRatio);
        Assert.Null(row.TrailingStopRatio);
        Assert.Null(row.TakeProfitRatio);
        Assert.Null(row.MinHoldingsForConcentration);
    }

    [Fact]
    public async Task 恢复默认是清掉覆盖而不是写一个默认值()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.SaveRuleThresholdAsync(Req("stoploss", 0.80m));
        await svc.SaveRuleThresholdAsync(Req("takeprofit", 0.50m));

        var r = await svc.SaveRuleThresholdAsync(Req("stoploss", null));

        Assert.True(r.Success);
        Assert.Equal(new[] { "takeprofit" }, r.Settings.CustomRules.ToArray());
        Assert.Equal(StockRuleThresholds.Default.StopLossRatio, r.Settings.StopLossRatio);
        using (var db = factory.CreateDbContext())
        {
            var row = await db.StockRuleSettings.SingleAsync();
            Assert.Null(row.StopLossRatio);   // 覆盖被清掉，不是存了一个 0.85
        }
    }

    [Fact]
    public async Task 最后一项恢复默认后整行删掉()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.SaveRuleThresholdAsync(Req("takeprofit", 0.50m));

        var r = await svc.SaveRuleThresholdAsync(Req("takeprofit", null));

        Assert.True(r.Success);
        Assert.Empty(r.Settings.CustomRules);
        using var db = factory.CreateDbContext();
        Assert.False(await db.StockRuleSettings.AnyAsync());
    }

    [Fact]
    public async Task 全部恢复默认清空整行()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.SaveRuleThresholdAsync(Req("stoploss", 0.80m));
        await svc.SaveRuleThresholdAsync(Req("minholdings", 5m));

        var r = await svc.SaveRuleThresholdAsync(Req("all", null));

        Assert.True(r.Success);
        Assert.False(r.Settings.Custom);
        using var db = factory.CreateDbContext();
        Assert.False(await db.StockRuleSettings.AnyAsync());
    }

    [Fact]
    public async Task 越界和非整数被拒且不落库()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var tooLow = await svc.SaveRuleThresholdAsync(Req("stoploss", 0.50m));
        var notInt = await svc.SaveRuleThresholdAsync(Req("minholdings", 2.5m));
        var unknown = await svc.SaveRuleThresholdAsync(Req("volatility", 0.3m));

        Assert.False(tooLow.Success);
        Assert.Contains("止损线", tooLow.Message);
        Assert.False(notInt.Success);
        Assert.Contains("整数", notInt.Message);
        Assert.False(unknown.Success);
        Assert.Contains("未知", unknown.Message);
        using var db = factory.CreateDbContext();
        Assert.False(await db.StockRuleSettings.AnyAsync());
    }

    [Fact]
    public async Task 本来就是默认值时恢复默认也照样成功()
    {
        var svc = NewService(await NewDbAsync());

        var r = await svc.SaveRuleThresholdAsync(Req("stoploss", null));

        Assert.True(r.Success);
        Assert.Contains("默认", r.Message);
    }

    [Fact]
    public void ApplyRules_用传入的止损线而不是代码常量()
    {
        // 成本 100：默认线 85（−15%），改成 80 之后 84 元不再触发、79 元仍然触发
        var custom = new StockRuleThresholds(0.40m, 0.80m, 0.10m, 0.30m, 3, 1m / 3m);

        var at84 = Holding(100m, 84m);
        StockPortfolioService.ApplyRules(at84, 1, true, thresholds: custom);
        Assert.Empty(at84.Alerts.Where(a => a.Contains("止损线")));
        Assert.Equal("hold", at84.Action);

        var at79 = Holding(100m, 79m);
        StockPortfolioService.ApplyRules(at79, 1, true, thresholds: custom);
        Assert.Contains(at79.Alerts, a => a.Contains("−20%") && a.Contains("止损线 80.00"));
        Assert.Equal("review", at79.Action);
    }

    [Fact]
    public void ApplyRules_集中度文案跟着阈值走()
    {
        var t = new StockRuleThresholds(0.30m, 0.85m, 0.10m, 0.30m, 1, 1m / 3m);
        var r = Holding(10m, 10m);
        r.Weight = 0.35m;

        StockPortfolioService.ApplyRules(r, 1, true, thresholds: t);

        Assert.Contains(r.Alerts, a => a.Contains("超过 30% 上限"));
        Assert.Equal("reduce", r.Action);
    }

    [Fact]
    public void 止盈文案跟着阈值走()
    {
        var t = new StockRuleThresholds(0.40m, 0.85m, 0.10m, 0.20m, 3, 1m / 3m);
        var r = Holding(10m, 12.1m, 300m);   // 浮盈 21%，过了 +20% 那条线

        StockPortfolioService.ApplyRules(r, 1, true, thresholds: t);

        Assert.Contains(r.Alerts, a => a.Contains("已过 +20%"));
    }

    [Fact]
    public async Task 回放的阈值不传时跟当前生效值走()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.SaveRuleThresholdAsync(Req("concentration", 0.30m));

        // 没有持仓时会提前返回，但 Threshold 一定已按生效值填好
        var replay = await svc.GetTradeReplayAsync(120, 0m);

        Assert.Equal(0.30m, replay.Threshold);
    }

    [Fact]
    public async Task 移动止损回撤放宽到会与止损线重合时给提醒()
    {
        var svc = NewService(await NewDbAsync());

        var ok = await svc.SaveRuleThresholdAsync(Req("trailing", 0.10m));
        var wide = await svc.SaveRuleThresholdAsync(Req("trailing", 0.30m));

        Assert.Empty(ok.Notes);
        Assert.Contains(wide.Notes, n => n.Contains("重合"));
    }

    [Fact]
    public async Task 减仓目标权重默认三分之一_采纳后只写另一张表()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        Assert.Equal(StockRuleThresholds.Default.ReduceTargetWeight, (await svc.GetRuleSettingsAsync()).ReduceTargetWeight);

        var r = await svc.SaveRuleThresholdAsync(Req("reducetarget", 0.50m));

        Assert.True(r.Success);
        Assert.Equal(0.50m, r.Settings.ReduceTargetWeight);
        Assert.Contains("reducetarget", r.Settings.CustomRules);
        using var db = factory.CreateDbContext();
        Assert.False(await db.StockRuleSettings.AnyAsync());   // 不进调参表
        Assert.Equal(0.50m, (await db.StockRuleKnobSettings.SingleAsync()).ReduceTargetWeight);
    }

    [Fact]
    public async Task 减仓目标权重越界被拒且不落库()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var tooLow = await svc.SaveRuleThresholdAsync(Req("reducetarget", 0.05m));
        var tooHigh = await svc.SaveRuleThresholdAsync(Req("reducetarget", 0.60m));

        Assert.False(tooLow.Success);
        Assert.Contains("减仓目标权重", tooLow.Message);
        Assert.False(tooHigh.Success);
        using var db = factory.CreateDbContext();
        Assert.False(await db.StockRuleKnobSettings.AnyAsync());
    }

    [Fact]
    public async Task 恢复减仓目标默认_不动调参表里的其他项()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.SaveRuleThresholdAsync(Req("stoploss", 0.80m));
        await svc.SaveRuleThresholdAsync(Req("reducetarget", 0.50m));

        var r = await svc.SaveRuleThresholdAsync(Req("reducetarget", null));

        Assert.True(r.Success);
        Assert.Equal(StockRuleThresholds.Default.ReduceTargetWeight, r.Settings.ReduceTargetWeight);
        Assert.Equal(new[] { "stoploss" }, r.Settings.CustomRules.ToArray());
        Assert.Equal(0.80m, r.Settings.StopLossRatio);
        using var db = factory.CreateDbContext();
        Assert.False(await db.StockRuleKnobSettings.AnyAsync());
        Assert.Equal(0.80m, (await db.StockRuleSettings.SingleAsync()).StopLossRatio);
    }

    [Fact]
    public async Task 全部恢复默认两张表都清()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);
        await svc.SaveRuleThresholdAsync(Req("stoploss", 0.80m));
        await svc.SaveRuleThresholdAsync(Req("reducetarget", 0.50m));

        var r = await svc.SaveRuleThresholdAsync(Req("all", null));

        Assert.True(r.Success);
        Assert.False(r.Settings.Custom);
        Assert.Equal(StockRuleThresholds.Default.ReduceTargetWeight, r.Settings.ReduceTargetWeight);
        using var db = factory.CreateDbContext();
        Assert.False(await db.StockRuleSettings.AnyAsync());
        Assert.False(await db.StockRuleKnobSettings.AnyAsync());
    }

    [Fact]
    public async Task 减仓目标不低于单票上限时给提醒()
    {
        var svc = NewService(await NewDbAsync());

        var ok = await svc.SaveRuleThresholdAsync(Req("reducetarget", 0.30m));
        var high = await svc.SaveRuleThresholdAsync(Req("reducetarget", 0.50m));   // 默认单票上限 40%

        Assert.Empty(ok.Notes);
        Assert.Contains(high.Notes, n => n.Contains("不低于单票上限"));
    }
}
