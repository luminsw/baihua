using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.Globalization;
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

        var conc = result.Groups.Single(g => g.Rule == "concentration");
        Assert.Equal(0.40m, conc.CurrentValue);
        Assert.Equal(3, conc.Candidates.Count);

        // 严格大于：0.28 在任何阈值下都不算
        var at30 = conc.Candidates.Single(c => c.Threshold == 0.30m);
        Assert.Equal(2, at30.FlaggedCount);
        var at40 = conc.Candidates.Single(c => c.Threshold == 0.40m);
        Assert.Equal(2, at40.FlaggedCount);
        var at50 = conc.Candidates.Single(c => c.Threshold == 0.50m);
        Assert.Equal(1, at50.FlaggedCount);

        // 基准 = 全样本 3 条
        Assert.Equal(3, conc.Baseline.FlaggedCount);
        Assert.Equal(-1m, conc.Baseline.Threshold);

        // 无行情：Measured 为 0，超额必须是「—」而不是 0（0 会被误读成「和基准持平」）
        Assert.All(conc.Candidates, c =>
        {
            Assert.Equal(0, c.Measured);
            Assert.Equal(0, c.Measured5);   // 5 日列也要能判空，否则同样显示成 0.00%
            Assert.Null(c.Edge20Pct);
        });
        Assert.Equal(0, conc.Baseline.Measured5);
        Assert.Contains(result.Notes, n => n.Contains("K 线"));
    }

    [Fact]
    public async Task Tuning_DefaultThresholds_AreNormalised()
    {
        var factory = await NewDbAsync(SeedSignals);
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        var conc = result.Groups.Single(g => g.Rule == "concentration");
        Assert.Equal(5, conc.Candidates.Count);
        Assert.Equal(new[] { 0.30m, 0.35m, 0.40m, 0.45m, 0.50m }, conc.Candidates.Select(c => c.Threshold).ToArray());
        // 信号模式没有成本价，止损线分组不出现
        Assert.DoesNotContain(result.Groups, g => g.Rule == "stoploss");
    }

    [Fact]
    public async Task Tuning_EmptySignals_ExplainsHowToGetData()
    {
        var factory = await NewDbAsync();
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        Assert.Equal(0, result.SignalCount);
        Assert.Empty(result.Groups);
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

        var conc = result.Groups.Single(g => g.Rule == "concentration");
        Assert.Equal(6, conc.Baseline.FlaggedCount);

        // 权重 > 0.30 的样本：day1 的 0.6；day2 的 0.8 → 2 条
        Assert.Equal(2, conc.Candidates.Single(c => c.Threshold == 0.30m).FlaggedCount);
        // 严格大于 0.60：day1 的 0.60 不算，只剩 day2 的 0.8 → 1 条
        Assert.Equal(1, conc.Candidates.Single(c => c.Threshold == 0.60m).FlaggedCount);
        Assert.Equal(2, conc.Candidates.Single(c => c.Threshold == 0.40m).FlaggedCount);

        Assert.Contains(result.Notes, n => n.Contains("回放样本"));
    }

    [Fact]
    public async Task Tuning_MinHoldingsGroup_ShowsHowThresholdGetsStricter()
    {
        var factory = await NewDbAsync(SeedSnapshotDetails);   // 2 个快照日，每天 3 只
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180, new[] { 0.30m, 0.40m, 0.60m });

        var min = result.Groups.Single(g => g.Rule == "minholdings");
        Assert.Equal("minholdings", min.Rule);
        Assert.Equal(3m, min.CurrentValue);        // 规则常量 MinHoldingsForConcentration
        // 历史最大持仓 3 只 → 门槛候选 1/2/3/4
        Assert.Equal(new[] { 1m, 2m, 3m, 4m }, min.Candidates.Select(c => c.Threshold).ToArray());
        // 门槛 1/2/3：两天都算，超 40% 的仍是 0.6 和 0.8 → 2 条
        Assert.Equal(2, min.Candidates.Single(c => c.Threshold == 1m).FlaggedCount);
        Assert.Equal(2, min.Candidates.Single(c => c.Threshold == 3m).FlaggedCount);
        // 门槛 4：没有任何一天持仓 ≥4，一条都不判
        Assert.Equal(0, min.Candidates.Single(c => c.Threshold == 4m).FlaggedCount);
        Assert.Contains(result.Notes, n => n.Contains("最小持仓数"));
    }

    [Fact]
    public async Task Tuning_MinHoldingsFilter_EmptySelection_Explains()
    {
        var factory = await NewDbAsync(SeedSnapshotDetails);
        var svc = NewService(factory);

        var ok = await svc.GetRuleTuningAsync(180, minHoldings: 3);
        Assert.Equal(6, ok.SampleCount);                       // 每天 3 只，全保留
        Assert.Contains(ok.Notes, n => n.Contains("至少 3 只持仓"));

        var none = await svc.GetRuleTuningAsync(180, minHoldings: 4);
        Assert.Equal(0, none.SampleCount);
        Assert.Empty(none.Groups);
        Assert.Contains(none.Notes, n => n.Contains("一条样本都不剩"));
    }

    [Fact]
    public async Task Tuning_MinHoldingsCandidates_CappedByHistory()
    {
        // 历史最多 2 只：只需给到 1/2/3（3 = 最大+1 的「永久关闭」对照档），不再给永远 0 命中的 4
        var factory = await NewDbAsync(db =>
            AddSnapshotDay(db, DateTime.Today.AddDays(-20), ("600001", 60m), ("600002", 40m)));
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        var min = result.Groups.Single(g => g.Rule == "minholdings");
        Assert.Equal(new[] { 1m, 2m, 3m }, min.Candidates.Select(c => c.Threshold).ToArray());
    }

    [Fact]
    public async Task Tuning_MinHoldingsCandidates_AlwaysIncludeCurrentValue()
    {
        // 历史最多 1 只：按「最大持仓 + 1」只给到门槛 2，算不出当前值 3。
        // 当前值必须补进来，否则标题写「当前 3 只」而表里没有这一行，等于看不到当前设置的效果
        var factory = await NewDbAsync(db =>
            AddSnapshotDay(db, DateTime.Today.AddDays(-15), ("600001", 100m)));
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        var min = result.Groups.Single(g => g.Rule == "minholdings");
        Assert.Equal(new[] { 1m, 2m, 3m }, min.Candidates.Select(c => c.Threshold).ToArray());
        // 门槛 3 > 历史最大持仓 1 → 一条都不判（这是真实结论，不是缺陷）
        Assert.Equal(0, min.Candidates.Single(c => c.Threshold == 3m).FlaggedCount);
    }

    [Fact]
    public async Task Tuning_StopLossGroup_UsesPriceOverCost()
    {
        // 6 个样本，Price/Cost 分别为 0.75 / 0.82 / 0.95 / 1.05 / 0.90 / 1.20
        var ratios = new[] { 0.75m, 0.82m, 0.95m, 1.05m, 0.90m, 1.20m };
        var factory = await NewDbAsync(db =>
        {
            var date = DateTime.Today.AddDays(-30);
            db.StockDailySnapshots.Add(new StockDailySnapshot
            {
                SnapshotDate = date, Account = "E2E-S", HoldingCount = ratios.Length, CostValue = 600m,
                MarketValue = 600m, Cash = 0m, Equity = 600m, Principal = 600m, RealProfit = 0m,
                CreatedAt = DateTime.UtcNow
            });
            for (var i = 0; i < ratios.Length; i++)
            {
                db.StockSnapshotHoldings.Add(new StockSnapshotHolding
                {
                    SnapshotDate = date, Account = "E2E-S", Code = $"60000{i}", Name = $"标的{i}",
                    Shares = 100m, CostPrice = 1m, Price = ratios[i], MarketValue = 100m,
                    CreatedAt = DateTime.UtcNow
                });
            }
        });
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        var stop = result.Groups.Single(g => g.Rule == "stoploss");
        Assert.Equal(0.85m, stop.CurrentValue);
        // 0.70：无人跌破；0.75：仅 0.75；0.80：仍只有 0.75；0.85：0.75 + 0.82；0.90：再加 0.90
        Assert.Equal(0, stop.Candidates.Single(c => c.Threshold == 0.70m).FlaggedCount);
        Assert.Equal(1, stop.Candidates.Single(c => c.Threshold == 0.75m).FlaggedCount);
        Assert.Equal(1, stop.Candidates.Single(c => c.Threshold == 0.80m).FlaggedCount);
        Assert.Equal(2, stop.Candidates.Single(c => c.Threshold == 0.85m).FlaggedCount);
        Assert.Equal(3, stop.Candidates.Single(c => c.Threshold == 0.90m).FlaggedCount);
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
        Assert.Empty(result.Groups);
        Assert.Contains(result.Notes, n => n.Contains("总资产为 0"));
    }

    /// <summary>用注入的 K 线替掉真实行情，验证 Edge20 的样本口径</summary>
    private sealed class KlinePortfolioService : StockPortfolioService
    {
        private readonly Dictionary<string, List<string>> _klines;

        public KlinePortfolioService(IDbContextFactory<FamilyDbContext> factory,
            Dictionary<string, List<string>> klines)
            : base(factory, null!, NullLogger<StockPortfolioService>.Instance)
            => _klines = klines;

        protected override Task<List<string>?> FetchKlineRawAsync(string code, int days, CancellationToken ct)
            => Task.FromResult(_klines.TryGetValue(code, out var rows) ? rows : null);
    }

    private static List<string> KlineSeries(decimal before, DateTime changeDate, decimal after)
    {
        var rows = new List<string>();
        for (var d = DateTime.Today.AddDays(-80); d <= DateTime.Today.AddDays(30); d = d.AddDays(1))
        {
            var close = d >= changeDate ? after : before;
            rows.Add($"{d:yyyy-MM-dd},0,{close.ToString(CultureInfo.InvariantCulture)},0,0,0,0,0");
        }
        return rows;
    }

    private static void AddSnapshotDay(FamilyDbContext db, DateTime date, params (string Code, decimal Mv)[] rows)
    {
        db.StockDailySnapshots.Add(new StockDailySnapshot
        {
            SnapshotDate = date, Account = "E2E-H", HoldingCount = rows.Length,
            CostValue = 100m, MarketValue = 100m, Cash = 0m, Equity = 100m,
            Principal = 100m, RealProfit = 0m, CreatedAt = DateTime.UtcNow
        });
        foreach (var (code, mv) in rows)
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = date, Account = "E2E-H", Code = code, Name = code,
                Shares = mv, CostPrice = 1m, Price = 1m, MarketValue = mv, CreatedAt = DateTime.UtcNow
            });
    }

    [Fact]
    public async Task Tuning_MinHoldingsGroup_UsesSameSampleSetAsBaseline()
    {
        // d1：4 只（A 权重 0.5），后 20 日 +10%；d2：2 只（E 0.6 / F 0.4），后 20 日 -20%；
        // d3：4 只（E/F/G/H 各 0.25），E/F -20%、G/H +10%。
        // minHoldings=3 后 d2 被滤掉：基准 = (4×10 - 2×20 + 2×10)/8 = 2.5%。
        // 门槛 1 的候选：同源样本中点名的只有 A（+10%），Edge 应为 +7.5%；
        // 旧实现用未筛选全集，候选会混入 d2 的 E(-20%)，得到 -5% - 2.5% = -7.5%。
        var d1 = DateTime.Today.AddDays(-60);
        var d2 = DateTime.Today.AddDays(-50);
        var d3 = DateTime.Today.AddDays(-45);
        var factory = await NewDbAsync(db =>
        {
            AddSnapshotDay(db, d1, ("600001", 50m), ("600002", 20m), ("600003", 20m), ("600004", 10m));
            AddSnapshotDay(db, d2, ("600005", 60m), ("600006", 40m));
            AddSnapshotDay(db, d3, ("600005", 25m), ("600006", 25m), ("600007", 25m), ("600008", 25m));
        });
        var klines = new Dictionary<string, List<string>>();
        foreach (var c in new[] { "600001", "600002", "600003", "600004" })
            klines[c] = KlineSeries(10m, d1.AddDays(20), 11m);
        foreach (var c in new[] { "600005", "600006" })
            klines[c] = KlineSeries(10m, d2.AddDays(20), 8m);
        foreach (var c in new[] { "600007", "600008" })
            klines[c] = KlineSeries(10m, d3.AddDays(20), 11m);
        var svc = new KlinePortfolioService(factory, klines);

        var result = await svc.GetRuleTuningAsync(180, new[] { 0.30m }, minHoldings: 3);

        var min = result.Groups.Single(g => g.Rule == "minholdings");
        Assert.Equal(2.5m, min.Baseline.AvgForward20Pct);
        var m1 = min.Candidates.Single(c => c.Threshold == 1m);
        Assert.Equal(10m, m1.AvgForward20Pct);
        Assert.Equal(7.5m, m1.Edge20Pct);
        // 集中度组也用同一筛选集：只有 A 被点名
        var conc = result.Groups.Single(g => g.Rule == "concentration");
        Assert.Equal(10m, conc.Candidates.Single(c => c.Threshold == 0.30m).AvgForward20Pct);
    }

    [Fact]
    public async Task Tuning_CountsWeightBasesAndWarnsOnIncompleteDenominator()
    {
        // 三个快照日各 1 只：d1 有快照且现金 0 → snapshot；d2 无快照 → cashMissing；
        // d3 有快照但现金 -50（市值 100、总资产 50）→ cashNegative，权重 200% 不截断
        var d1 = DateTime.Today.AddDays(-60);
        var d2 = DateTime.Today.AddDays(-50);
        var d3 = DateTime.Today.AddDays(-40);
        var factory = await NewDbAsync(db =>
        {
            AddSnapshotDay(db, d1, ("600001", 100m));
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = d2, Account = "E2E-H", Code = "600002", Name = "600002",
                Shares = 100m, CostPrice = 1m, Price = 1m, MarketValue = 100m, CreatedAt = DateTime.UtcNow
            });
            AddSnapshotDay(db, d3, ("600003", 100m));
            var neg = db.StockDailySnapshots.Local.Single(s => s.SnapshotDate == d3);
            neg.Cash = -50m;
            neg.Equity = 50m;
        });
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180, new[] { 0.30m });

        Assert.Equal("holdings", result.Source);
        Assert.Equal(3, result.SampleCount);
        Assert.Equal(1, result.WeightBaseCounts[StockWeightBase.Snapshot]);
        Assert.Equal(1, result.WeightBaseCounts[StockWeightBase.CashMissing]);
        Assert.Equal(1, result.WeightBaseCounts[StockWeightBase.CashNegative]);
        Assert.Contains(result.Notes, n => n.Contains("上限值") && n.Contains("无现金记录"));
    }

    /// <summary>造一天带真实成本价/价格的快照：移动止损和止盈都靠这两项，不能用「价格恒为 1」的简化数据</summary>
    private static void AddPriceDay(FamilyDbContext db, DateTime date, string account,
        params (string Code, decimal Cost, decimal Price)[] rows)
    {
        db.StockDailySnapshots.Add(new StockDailySnapshot
        {
            SnapshotDate = date, Account = account, HoldingCount = rows.Length,
            CostValue = rows.Sum(r => r.Cost * 100m), MarketValue = rows.Sum(r => r.Price * 100m),
            Cash = 0m, Equity = 100m, Principal = 100m, RealProfit = 0m,
            CreatedAt = DateTime.UtcNow
        });
        foreach (var (code, cost, price) in rows)
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = date, Account = account, Code = code, Name = code,
                Shares = 100m, CostPrice = cost, Price = price, MarketValue = price * 100m,
                CreatedAt = DateTime.UtcNow
            });
    }

    [Fact]
    public async Task Tuning_TrailingGroup_FlagsByDrawdownFromRecordedPeak()
    {
        // A：10 → 20 → 17（回撤 15%）；D：10 → 20 → 18.5（回撤 7.5%）；
        // B：峰值 10（从没赚过）→ 归 S1 管，移动止损不该再报一次；
        // B2：峰值 11，恰好 = 成本 ×1.1 → 边界上「高点浮盈 ≥10%」要求严格大于，同样跳过
        var d1 = DateTime.Today.AddDays(-12);
        var d2 = DateTime.Today.AddDays(-6);
        var factory = await NewDbAsync(db =>
        {
            AddPriceDay(db, d1, "E2E-T", ("600001", 10m, 20m), ("600004", 10m, 20m),
                ("600002", 10m, 10m), ("600009", 10m, 11m));
            AddPriceDay(db, d2, "E2E-T", ("600001", 10m, 17m), ("600004", 10m, 18.5m),
                ("600002", 10m, 9m), ("600009", 10m, 8m));
        });
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        var trailing = result.Groups.Single(g => g.Rule == "trailing");
        Assert.Equal(0.10m, trailing.CurrentValue);
        Assert.Equal(new[] { 0.05m, 0.08m, 0.10m, 0.15m, 0.20m },
            trailing.Candidates.Select(c => c.Threshold).ToArray());

        // t=5%：A（17 ≤ 19）+ D（18.5 ≤ 19）
        Assert.Equal(2, trailing.Candidates.Single(c => c.Threshold == 0.05m).FlaggedCount);
        // t=8%：线 18.4，只剩 A
        Assert.Equal(1, trailing.Candidates.Single(c => c.Threshold == 0.08m).FlaggedCount);
        // t=10%：线 18，仍只有 A（D 的 18.5 在线之上）
        Assert.Equal(1, trailing.Candidates.Single(c => c.Threshold == 0.10m).FlaggedCount);
        // t=20%：线 16，A 的 17 也在线之上 → 一条都不判。
        // B2 此刻价格 8 ≤ 线 8.8，但它高点只赚了 10%（不严格大于）已被排除；
        // 若这条边界写错，这一档会变成 1
        Assert.Equal(0, trailing.Candidates.Single(c => c.Threshold == 0.20m).FlaggedCount);

        Assert.Contains(result.Notes, n => n.Contains("移动止损") && n.Contains("最高价"));
    }

    [Fact]
    public async Task Tuning_TrailingGroup_PeakNeverBorrowsFutureHigh()
    {
        // d1 价 10（成本 10），d2 冲到 20，d3 回到 17。
        // d1 那天的「截至当日最高价」必须是 10，不能是后面才出现的 20：
        // 否则 d1 会被算成「从 20 回撤 50%」，凭空多一条假信号
        var d1 = DateTime.Today.AddDays(-20);
        var d2 = DateTime.Today.AddDays(-12);
        var d3 = DateTime.Today.AddDays(-5);
        var factory = await NewDbAsync(db =>
        {
            AddPriceDay(db, d1, "E2E-T", ("600001", 10m, 10m));
            AddPriceDay(db, d2, "E2E-T", ("600001", 10m, 20m));
            AddPriceDay(db, d3, "E2E-T", ("600001", 10m, 17m));
        });
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        var trailing = result.Groups.Single(g => g.Rule == "trailing");
        // 只有 d3 那条：d1 峰值 10（没赚过、跳过），d2 价格就在峰值上（回撤 0）
        Assert.Equal(1, trailing.Candidates.Single(c => c.Threshold == 0.10m).FlaggedCount);
    }

    [Fact]
    public async Task Tuning_TakeProfitGroup_FlagsByGainOverCost()
    {
        // 成本 1，价格 0.75 / 0.82 / 0.95 / 1.05 / 0.90 / 1.20 → 浮盈 +20% 的只有一条
        var ratios = new[] { 0.75m, 0.82m, 0.95m, 1.05m, 0.90m, 1.20m };
        var date = DateTime.Today.AddDays(-30);
        var factory = await NewDbAsync(db =>
        {
            db.StockDailySnapshots.Add(new StockDailySnapshot
            {
                SnapshotDate = date, Account = "E2E-P", HoldingCount = ratios.Length, CostValue = 600m,
                MarketValue = 600m, Cash = 0m, Equity = 600m, Principal = 600m, RealProfit = 0m,
                CreatedAt = DateTime.UtcNow
            });
            for (var i = 0; i < ratios.Length; i++)
                db.StockSnapshotHoldings.Add(new StockSnapshotHolding
                {
                    SnapshotDate = date, Account = "E2E-P", Code = $"60001{i}", Name = $"标的{i}",
                    Shares = 100m, CostPrice = 1m, Price = ratios[i], MarketValue = ratios[i] * 100m,
                    CreatedAt = DateTime.UtcNow
                });
        });
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        var tp = result.Groups.Single(g => g.Rule == "takeprofit");
        Assert.Equal(0.30m, tp.CurrentValue);
        Assert.Equal(new[] { 0.15m, 0.20m, 0.30m, 0.40m, 0.50m },
            tp.Candidates.Select(c => c.Threshold).ToArray());
        // 判定用「≥」：+20% 在 15% 与 20% 两档都算
        Assert.Equal(1, tp.Candidates.Single(c => c.Threshold == 0.15m).FlaggedCount);
        Assert.Equal(1, tp.Candidates.Single(c => c.Threshold == 0.20m).FlaggedCount);
        Assert.Equal(0, tp.Candidates.Single(c => c.Threshold == 0.30m).FlaggedCount);
        Assert.Contains(result.Notes, n => n.Contains("止盈表") && n.Contains("强势"));
    }

    [Fact]
    public async Task Tuning_SignalOnlySamples_SkipPriceBasedGroups()
    {
        // 早期信号只有权重、没有价格与成本：止损 / 移动止损 / 止盈三组都该缺席，
        // 而不是给出一张「所有阈值都 0 条」的空表（那会让人以为阈值太松）
        var factory = await NewDbAsync(SeedSignals);
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        Assert.Equal("signals", result.Source);
        Assert.DoesNotContain(result.Groups, g => g.Rule == "trailing");
        Assert.DoesNotContain(result.Groups, g => g.Rule == "takeprofit");
        Assert.DoesNotContain(result.Groups, g => g.Rule == "stoploss");
    }

    [Fact]
    public async Task Tuning_EveryGroupCarriesReadingHint()
    {
        var factory = await NewDbAsync(db =>
            AddPriceDay(db, DateTime.Today.AddDays(-10), "E2E-R",
                ("600001", 10m, 17m), ("600002", 10m, 9m), ("600003", 10m, 21m)));
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180);

        Assert.NotEmpty(result.Groups);
        Assert.All(result.Groups, g => Assert.False(string.IsNullOrWhiteSpace(g.Reading)));
        // 止盈表的「超额为正」是「卖早了」，不能跟止损表共用一句「误伤」的说法
        Assert.Contains(result.Groups, g => g.Rule == "takeprofit" && g.Reading.Contains("卖早"));
    }
}
