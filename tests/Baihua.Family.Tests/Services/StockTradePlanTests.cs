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
/// 买入交易计划：什么价买、买多少、跌到哪止损。
///
/// 这里断言的都是「算术纪律」，不是「该不该买」：
/// 股数只能是 100 的整数倍且不超预算、止损必须落在 −4% ~ −12%、无样本/无 K 线时不能编一个数出来。
/// K 线通过覆写 <see cref="StockPortfolioService.FetchKlineRawAsync"/> 造，行情服务传 null
/// （参考价因此取最后一根收盘价），保证每次算出的价位完全一致。
/// </summary>
public class StockTradePlanTests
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

    private sealed class FakeBarService : StockPortfolioService
    {
        private readonly Dictionary<string, List<string>> _klines;

        public FakeBarService(PooledDbContextFactory<FamilyDbContext> factory, Dictionary<string, List<string>> klines)
            : base(factory, null!, NullLogger<StockPortfolioService>.Instance)
        {
            _klines = klines;
        }

        protected override Task<List<string>?> FetchKlineRawAsync(string code, int days, CancellationToken ct)
            => Task.FromResult(_klines.TryGetValue(code, out var rows) ? rows : null);
    }

    /// <summary>
    /// 造一段稳定波动的日 K（东财行格式：日期,开,收,高,低）。
    /// 收盘固定 <paramref name="close"/>，最高/最低各偏 <paramref name="halfRange"/>，所以 ATR = 2×halfRange。
    /// </summary>
    private static List<string> MakeBars(DateTime start, int days, decimal close, decimal halfRange)
    {
        var rows = new List<string>(days);
        var date = start;
        for (var i = 0; i < days; i++)
        {
            var high = (close + halfRange).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            var low = (close - halfRange).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            var c = close.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            rows.Add($"{date:yyyy-MM-dd},{c},{c},{high},{low}");
            date = date.AddDays(1);
        }
        return rows;
    }

    /// <summary>把某一天的 K 线改成「深跌一根」：用来让 20 日最低价低于 2×ATR 的止损位</summary>
    private static void SetDip(List<string> rows, int index, decimal low)
    {
        var p = rows[index].Split(',');
        rows[index] = $"{p[0]},{p[2]},{p[2]},{p[3]},{low.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static void SeedCash(FamilyDbContext db, decimal cash)
        => db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = cash, UpdatedAt = DateTime.UtcNow });

    private static void SeedHolding(FamilyDbContext db, string code, decimal shares, decimal cost)
        => db.StockHoldings.Add(new StockHolding
        {
            Code = code, Name = "测试票", Shares = shares, CostPrice = cost,
            OpenDate = DateTime.Today.AddMonths(-1), Account = "招行",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });

    private static DateTime Start => DateTime.Today.AddDays(-40);

    [Fact]
    public async Task Plan_RoundsSharesDownToWholeLots()
    {
        // 现金 10 万、无持仓 → 总资产 10 万，单票上限 10% = 1 万；价格 40 → 理论 250 股，只能买 200 股
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var result = await svc.GetTradePlansAsync(new[] { "600036" });
        var plan = result.Plans.Single();

        Assert.Equal(100_000m, result.TotalAssets);
        Assert.Equal(10m, result.MaxPositionPct);
        Assert.Equal(10_000m, plan.Budget);
        Assert.Equal(200m, plan.Shares);
        Assert.Equal(8_000m, plan.EstAmount);
        Assert.True(plan.CanBuy);
        // 整手约束：100 股的整数倍，且买 300 股会超预算
        Assert.Equal(0m, plan.Shares % 100m);
        Assert.True(plan.EstAmount <= plan.Budget);
        Assert.True(plan.EstAmount + 100m * plan.Price > plan.Budget);
    }

    [Fact]
    public async Task Plan_StopFallsBackToFourPercent_WhenAtrTooSmall()
    {
        // ATR = 1.0 → 2×ATR 止损在 38.0（−5%），但 20 日最低价 39.5 贴着现价，
        // 取「更近的那个」会得到 −1.3%，必须被 −4% 兜底拉回去
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.Equal(1.0m, plan.Atr);
        Assert.Equal(38.40m, plan.StopPrice);
        Assert.Equal(-4.00m, plan.StopPct);
        Assert.Contains(plan.Notes, n => n.Contains("兜底"));
    }

    [Fact]
    public async Task Plan_StopUsesTwentyDayLow_WhenAtrIsWide()
    {
        // 高波动（ATR = 2.2 → 2×ATR 止损在 35.6），但 20 日内有一根跌到 37 的低点：
        // 37 × 0.995 = 36.815 更靠近现价，止损应取它（−7.95%），而不是 2×ATR 的 −11%
        var rows = MakeBars(Start, 30, 40m, 1.1m);
        SetDip(rows, 12, 37m); // 第 13 根在近 20 日内、但不在 ATR14 窗口内
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = rows });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.Equal(2.2m, plan.Atr);
        Assert.Equal(36.82m, plan.StopPrice);
        Assert.Equal(-7.95m, plan.StopPct);
        Assert.DoesNotContain(plan.Notes, n => n.Contains("截断"));
    }

    [Fact]
    public async Task Plan_StopIsCappedAtTwelvePercent_WhenVolatilityHuge()
    {
        // ATR = 8（每日振幅 16 元）→ 2×ATR 止损在 24（−40%），必须截断到 −12% = 35.2
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 8m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.Equal(35.20m, plan.StopPrice);
        Assert.Equal(-12.00m, plan.StopPct);
        Assert.Contains(plan.Notes, n => n.Contains("截断"));
    }

    [Fact]
    public async Task Plan_TargetIsTwoTimesRisk()
    {
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        // 参考价 40、止损 38.4 → 风险 1.6 元/股 → 2R 目标 43.2（+8%）
        Assert.Equal(43.20m, plan.TargetPrice);
        Assert.Equal(8.00m, plan.TargetPct);
        Assert.Equal(2m, (plan.TargetPrice - plan.Price) / (plan.Price - plan.StopPrice));
    }

    [Fact]
    public async Task Plan_RiskUsesStopDistanceTimesShares()
    {
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        // 200 股 × (40 − 38.4) = 320 元，占总资产 10 万的 0.32%
        Assert.Equal(320m, plan.RiskAmount);
        Assert.Equal(0.32m, plan.RiskPctOfAssets);
        Assert.Equal(8.00m, plan.WeightAfterPct);
    }

    [Fact]
    public async Task Plan_ExistingHoldingConsumesBudget()
    {
        // 已持有 100 股 × 40 = 4000 元；上限 1 万 → 只剩 6000 → 只能再买 100 股（4000 元）
        var factory = await NewDbAsync(db =>
        {
            SeedCash(db, 96_000m);
            SeedHolding(db, "600036", 100m, 40m);
        });
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.Equal(100_000m, (await svc.GetTradePlansAsync(new[] { "600036" })).TotalAssets);
        Assert.Equal(6_000m, plan.Budget);
        Assert.Equal(100m, plan.Shares);
        Assert.Equal(8.00m, plan.WeightAfterPct); // (4000 + 4000) / 100000
    }

    [Fact]
    public async Task Plan_RefusesToAdd_WhenPositionAlreadyAtCap()
    {
        // 已持有 500 股 × 40 = 2 万 > 单票上限 1.2 万（总资产 12 万 × 10%）
        var factory = await NewDbAsync(db =>
        {
            SeedCash(db, 100_000m);
            SeedHolding(db, "600036", 500m, 40m);
        });
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.False(plan.CanBuy);
        Assert.Equal(0m, plan.Shares);
        Assert.Equal(0m, plan.Budget);
        Assert.Contains(plan.Notes, n => n.Contains("不再加仓"));
    }

    [Fact]
    public async Task Plan_BudgetLimitedByCash()
    {
        // 总资产 10 万（9.5 万持仓 + 5 千现金）：上限 1 万，但只有 5 千现金 → 预算 5 千，只能买 100 股
        var factory = await NewDbAsync(db =>
        {
            SeedCash(db, 5_000m);
            SeedHolding(db, "601318", 2_500m, 38m);
        });
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.Equal(5_000m, plan.Budget);
        Assert.Equal(100m, plan.Shares);
        Assert.Contains(plan.Notes, n => n.Contains("可用现金"));
    }

    [Fact]
    public async Task Plan_NoCashRecorded_MarksBudgetAsTheoretical()
    {
        // 只录持仓、没录现金：仍按「总资产 × 10%」给预算，但必须明说这是理论上限
        var factory = await NewDbAsync(db => SeedHolding(db, "601318", 2_500m, 40m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var result = await svc.GetTradePlansAsync(new[] { "600036" });
        var plan = result.Plans.Single();

        Assert.False(result.CashRecorded);
        Assert.Equal(0m, result.AvailableCash);
        Assert.Equal(10_000m, plan.Budget);
        Assert.Equal(200m, plan.Shares);
        Assert.Contains(plan.Notes, n => n.Contains("没录账户现金"));
    }

    [Fact]
    public async Task Plan_NotEnoughForOneLot_MarksNotBuyable()
    {
        // 总资产 3000 → 上限 300 元，1 手要 4000 元，买不到
        var factory = await NewDbAsync(db => SeedCash(db, 3_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.False(plan.CanBuy);
        Assert.Equal(0m, plan.Shares);
        Assert.Equal(300m, plan.Budget);
        Assert.Contains(plan.Notes, n => n.Contains("买不到 1 手"));
    }

    [Fact]
    public async Task Plan_MissingKline_OnlyGivesPrice()
    {
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new()); // 没有 600036 的 K 线

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.False(plan.CanBuy);
        Assert.Equal(0m, plan.Shares);
        Assert.Equal(0m, plan.Atr);
        Assert.Contains(plan.Notes, n => n.Contains("没有参考价"));
    }

    [Fact]
    public async Task Plan_TooFewBars_StillGivesPriceButNoStop()
    {
        // 只有 10 根 K 线：算不出 ATR14 与 20 日低点，但参考价照给（收盘价）
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 10, 40m, 0.5m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.Equal(40m, plan.Price);
        Assert.Equal(0m, plan.StopPrice);
        Assert.False(plan.CanBuy);
        Assert.Contains(plan.Notes, n => n.Contains("少于"));
    }

    [Fact]
    public async Task Plan_RespectsCustomMaxPositionPct()
    {
        // 上限改成 5% → 预算 5000 元 → 100 股
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var result = await svc.GetTradePlansAsync(new[] { "600036" }, maxPositionPct: 5m);

        Assert.Equal(5m, result.MaxPositionPct);
        Assert.Equal(5_000m, result.Plans.Single().Budget);
        Assert.Equal(100m, result.Plans.Single().Shares);

        // 非法值（0 / 120）回落到默认 10%
        Assert.Equal(10m, (await svc.GetTradePlansAsync(new[] { "600036" }, 0m)).MaxPositionPct);
        Assert.Equal(10m, (await svc.GetTradePlansAsync(new[] { "600036" }, 120m)).MaxPositionPct);
    }

    [Fact]
    public async Task Plan_FeeUsesMinCommission()
    {
        // 8000 元 × 万 2.5 = 2 元 → 触发 5 元最低佣金；再加过户费 0.08
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var plan = (await svc.GetTradePlansAsync(new[] { "600036" })).Plans.Single();

        Assert.Equal(5.08m, plan.EstFee);
        Assert.Equal(8_005.08m, plan.EstCash);
    }

    [Fact]
    public async Task Plan_EmptyCodes_ReturnsEmptyWithNote()
    {
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new());

        var result = await svc.GetTradePlansAsync(Array.Empty<string>());

        Assert.Empty(result.Plans);
        Assert.Contains(result.Notes, n => n.Contains("没有给股票代码"));
    }

    [Fact]
    public async Task Plan_TruncatesToTenCodes()
    {
        // 每只一次外部 K 线请求，必须设上限；多给的直接截断而不是悄悄慢到超时
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var svc = new FakeBarService(factory, new());
        var codes = Enumerable.Range(0, 15).Select(i => $"60{i:D4}").ToArray();

        var result = await svc.GetTradePlansAsync(codes);

        Assert.Equal(10, result.Plans.Count);
        Assert.Equal(codes[0], result.Plans[0].Code);
        Assert.DoesNotContain(result.Plans, p => p.Code == codes[10]);
    }

    [Fact]
    public async Task Plan_NegativeCash_IsTreatedAsZeroBudget()
    {
        // 现金录成负数（买入金额超过可用现金的典型表现）：预算必须按 0，不能把负数当额度减
        var factory = await NewDbAsync(db => SeedCash(db, -1_000m));
        var svc = new FakeBarService(factory, new() { ["600036"] = MakeBars(Start, 30, 40m, 0.5m) });

        var result = await svc.GetTradePlansAsync(new[] { "600036" });
        var plan = result.Plans.Single();

        Assert.Equal(0m, plan.Budget);
        Assert.False(plan.CanBuy);
        Assert.Contains(result.Notes, n => n.Contains("负数"));
        // 总资产不能把负现金加进去变成 0 以下：持仓 0 + max(0, -1000) = 0
        Assert.Equal(0m, result.TotalAssets);
    }
}
