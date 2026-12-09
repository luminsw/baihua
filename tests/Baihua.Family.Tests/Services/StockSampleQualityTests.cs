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
/// 样本可信度分层（第 9 条）：同一批样本里，「快照分母 + 股数被校验过」的最可信，
/// 「市值分母 + 倒推股数对不上」的几乎不可信。这里断言三档样本数、high 档筛选后的命中数与均值，
/// 以及「只用 high 样本」的对照列不会用 0 冒充「没有样本」。
/// </summary>
public class StockSampleQualityTests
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

    /// <summary>注入固定 K 线，让 20 日涨跌可断言</summary>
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
        for (var d = DateTime.Today.AddDays(-120); d <= DateTime.Today.AddDays(30); d = d.AddDays(1))
        {
            var close = d >= changeDate ? after : before;
            rows.Add($"{d:yyyy-MM-dd},0,{close.ToString(CultureInfo.InvariantCulture)},0,0,0,0,0");
        }
        return rows;
    }

    /// <summary>多段收盘价：每个 (起始日, 收盘价) 生效到下一个起始日之前</summary>
    private static List<string> KlinePhases(params (DateTime From, decimal Close)[] phases)
    {
        var ordered = phases.OrderBy(p => p.From).ToList();
        var rows = new List<string>();
        for (var d = DateTime.Today.AddDays(-130); d <= DateTime.Today.AddDays(40); d = d.AddDays(1))
        {
            var close = ordered[0].Close;
            foreach (var p in ordered)
                if (d >= p.From) close = p.Close;
            rows.Add($"{d:yyyy-MM-dd},0,{close.ToString(CultureInfo.InvariantCulture)},0,0,0,0,0");
        }
        return rows;
    }

    private static void AddSnapshotDay(FamilyDbContext db, DateTime date, string account,
        decimal cash, decimal equity, params (string Code, decimal Mv, decimal CostPrice, decimal Price)[] rows)
    {
        db.StockDailySnapshots.Add(new StockDailySnapshot
        {
            SnapshotDate = date, Account = account, HoldingCount = rows.Length,
            CostValue = equity, MarketValue = equity - cash, Cash = cash, Equity = equity,
            Principal = equity, RealProfit = 0m, CreatedAt = DateTime.UtcNow
        });
        foreach (var (code, mv, cost, price) in rows)
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = date, Account = account, Code = code, Name = code,
                Shares = price > 0 ? mv / price : mv, CostPrice = cost, Price = price, MarketValue = mv,
                CreatedAt = DateTime.UtcNow
            });
    }

    // ---------- 分档规则本身 ----------

    [Theory]
    // 快照分母：股数校验过 → high；没校验过 → medium
    [InlineData(StockWeightBase.Snapshot, true, true, StockSampleQuality.High)]
    [InlineData(StockWeightBase.Snapshot, false, true, StockSampleQuality.Medium)]
    // 缺现金：校验过 → medium；没校验过 → low（分母与股数都不可靠）
    [InlineData(StockWeightBase.CashMissing, true, true, StockSampleQuality.Medium)]
    [InlineData(StockWeightBase.CashMissing, false, true, StockSampleQuality.Low)]
    // 现金为负 / 早期信号：一律 low
    [InlineData(StockWeightBase.CashNegative, true, true, StockSampleQuality.Low)]
    [InlineData(StockWeightBase.Signal, true, true, StockSampleQuality.Low)]
    // 锚点不可信压倒一切
    [InlineData(StockWeightBase.Snapshot, true, false, StockSampleQuality.Low)]
    public void Quality_Of_GradesByDenominatorAndVerification(
        string weightBase, bool verified, bool anchorReliable, string expected)
        => Assert.Equal(expected, StockSampleQuality.Of(weightBase, verified, anchorReliable));

    // ---------- 调参：三档样本 + high 档对照 ----------

    [Fact]
    public async Task Tuning_GradesSamples_AndHighOnlyColumnUsesCleanSamples()
    {
        // 三个快照日各 1 只，权重都 > 30%：
        // d1 有快照、现金 0 → snapshot → high；后 20 日 +10%
        // d2 无聚合快照 → cashMissing → medium；后 20 日 -20%
        // d3 快照现金为负 → cashNegative → low；后 20 日 +10%
        // 全样本 20 日均值 = (10 - 20 + 10) / 3 = 0%；high 档只有 d1 → +10%。
        var d1 = DateTime.Today.AddDays(-60);
        var d2 = DateTime.Today.AddDays(-50);
        var d3 = DateTime.Today.AddDays(-40);
        var factory = await NewDbAsync(db =>
        {
            AddSnapshotDay(db, d1, "E2E-Q", 0m, 100m, ("600001", 100m, 1m, 1m));
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = d2, Account = "E2E-Q", Code = "600002", Name = "600002",
                Shares = 100m, CostPrice = 1m, Price = 1m, MarketValue = 100m, CreatedAt = DateTime.UtcNow
            });
            AddSnapshotDay(db, d3, "E2E-Q", -50m, 50m, ("600003", 100m, 1m, 1m));
        });
        var klines = new Dictionary<string, List<string>>
        {
            ["600001"] = KlineSeries(10m, d1.AddDays(20), 11m),
            ["600002"] = KlineSeries(10m, d2.AddDays(20), 8m),
            ["600003"] = KlineSeries(10m, d3.AddDays(20), 11m)
        };
        var svc = new KlinePortfolioService(factory, klines);

        var result = await svc.GetRuleTuningAsync(180, new[] { 0.30m });

        // 三档各 1 条
        Assert.Equal(1, result.QualityCounts[StockSampleQuality.High]);
        Assert.Equal(1, result.QualityCounts[StockSampleQuality.Medium]);
        Assert.Equal(1, result.QualityCounts[StockSampleQuality.Low]);
        Assert.Contains(result.Notes, n => n.Contains("样本可信度分档"));

        var conc = result.Groups.Single(g => g.Rule == "concentration");
        var at30 = conc.Candidates.Single(c => c.Threshold == 0.30m);
        // 全样本：3 条都被点名，均值 0%
        Assert.Equal(3, at30.FlaggedCount);
        Assert.Equal(0m, at30.AvgForward20Pct);
        // high 档对照：只有 d1 被点名，均值 +10%，且相对 high 档基准的超额为 0（它就是 high 档全集）
        Assert.NotNull(at30.HighOnly);
        Assert.Equal(1, at30.HighOnly!.FlaggedCount);
        Assert.Equal(10m, at30.HighOnly.AvgForward20Pct);
        Assert.Equal(0m, at30.HighOnly.Edge20Pct);
        // 只嵌一层，避免序列化无限递归
        Assert.Null(at30.HighOnly.HighOnly);
    }

    [Fact]
    public async Task Tuning_HighOnly_EmptyWhenNoHighSample_AndEdgeStaysNull()
    {
        // 只有早期信号样本（分母不可考）→ 全部 low，high 档一条都没有：
        // HighOnly 的计数必须是 0、超额必须是 null（显示「—」），不能用 0 冒充「超额恰好为 0」
        var factory = await NewDbAsync(db =>
        {
            db.StockRuleSignals.Add(new StockRuleSignal
            {
                SignalDate = DateTime.Today.AddDays(-5), Code = "600036", Name = "招商银行", Account = "招行",
                Weight = 0.55m, Price = 40m, Action = "reduce", Alert = "", CreatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var result = await svc.GetRuleTuningAsync(180, new[] { 0.30m });

        Assert.Equal(0, result.QualityCounts[StockSampleQuality.High]);
        Assert.Equal(1, result.QualityCounts[StockSampleQuality.Low]);
        Assert.Contains(result.Notes, n => n.Contains("high 档一条样本都没有"));

        var conc = result.Groups.Single(g => g.Rule == "concentration");
        var at30 = conc.Candidates.Single(c => c.Threshold == 0.30m);
        Assert.Equal(1, at30.FlaggedCount);
        Assert.NotNull(at30.HighOnly);
        Assert.Equal(0, at30.HighOnly!.FlaggedCount);
        Assert.Equal(0, at30.HighOnly.Measured);
        Assert.Null(at30.HighOnly.Edge20Pct);
        // 基准行同样带 high 档对照
        Assert.NotNull(conc.Baseline.HighOnly);
        Assert.Equal(0, conc.Baseline.HighOnly!.FlaggedCount);
    }

    [Fact]
    public async Task Tuning_HighOnlyEdge_ComparesAgainstHighBaseline()
    {
        // d1（快照分母 → high）：A 权重 0.6（后 20 日 +10%）、B 权重 0.4（后 20 日 -20%）
        // d2（现金为负 → low）：C 权重 0.9（后 20 日 +30%）
        // 阈值 0.50：全样本点名 A + C → 均值 20%；全样本基准 (10 - 20 + 30)/3 = 6.67% → Edge 13.33%
        // high 档只有 d1 的 A、B：high 基准 (10 - 20)/2 = -5%；点名只有 A → 10% → high Edge = 15%。
        // 若 high Edge 错用全样本基准（6.67%），会得到 3.33%——这里就能把两种实现区分开。
        var d1 = DateTime.Today.AddDays(-60);
        var d2 = DateTime.Today.AddDays(-50);
        var factory = await NewDbAsync(db =>
        {
            AddSnapshotDay(db, d1, "E2E-Q", 0m, 100m, ("600001", 60m, 1m, 1m), ("600002", 40m, 1m, 1m));
            AddSnapshotDay(db, d2, "E2E-Q", -100m, 100m, ("600003", 90m, 1m, 1m));
        });
        var klines = new Dictionary<string, List<string>>
        {
            ["600001"] = KlineSeries(10m, d1.AddDays(20), 11m),
            ["600002"] = KlineSeries(10m, d1.AddDays(20), 8m),
            ["600003"] = KlineSeries(10m, d2.AddDays(20), 13m)
        };
        var svc = new KlinePortfolioService(factory, klines);

        var result = await svc.GetRuleTuningAsync(180, new[] { 0.50m });

        Assert.Equal(2, result.QualityCounts[StockSampleQuality.High]);
        Assert.Equal(1, result.QualityCounts[StockSampleQuality.Low]);

        var conc = result.Groups.Single(g => g.Rule == "concentration");
        var at50 = conc.Candidates.Single(c => c.Threshold == 0.50m);
        Assert.Equal(2, at50.FlaggedCount);
        Assert.Equal(20m, at50.AvgForward20Pct);
        // 全样本 Edge = 20 - 6.67 ≈ 13.33
        Assert.NotNull(at50.Edge20Pct);
        Assert.InRange(at50.Edge20Pct!.Value, 13m, 14m);

        Assert.Equal(1, at50.HighOnly!.FlaggedCount);
        Assert.Equal(10m, at50.HighOnly.AvgForward20Pct);
        // high Edge 必须减 high 基准（-5%），不是全样本基准（6.67%）
        Assert.Equal(15m, at50.HighOnly.Edge20Pct);
    }

    // ---------- 回放：三档样本 + high 档结论 ----------

    [Fact]
    public async Task Replay_GradesSamples_ByVerificationAndDenominator()
    {
        // 三个回放日，权重都 > 40%：
        // d1 有聚合快照 + 明细股数与倒推一致 → high
        // d2 有聚合快照但当天没有明细（股数没被校验过）→ medium
        // d3 有聚合快照 + 明细股数与倒推对不上 → low
        // 注意：回放日历 = 成交日 ∪ 快照明细日 ∪ K 线日，d2 没有明细，
        // 必须靠一笔不改变股数的 dividend 成交才进得了日历。
        var d1 = DateTime.Today.AddDays(-20);
        var d2 = DateTime.Today.AddDays(-15);
        var d3 = DateTime.Today.AddDays(-10);
        var buyDay = DateTime.Today.AddDays(-80);   // 窗口外，倒推起点 = 当前持仓
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "测试股", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = buyDay, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockTrades.Add(new StockTrade
            {
                Code = "600036", Account = "招行", Side = "buy", Shares = 1000m, Price = 10m, Fee = 0m,
                RealizedPnl = 0m, TradeDate = buyDay, CreatedAt = DateTime.UtcNow
            });
            // d2 的 dividend：只影响现金、不动股数，作用是把 d2 带进回放日历
            db.StockTrades.Add(new StockTrade
            {
                Code = "600036", Account = "招行", Side = "dividend", Shares = 1000m, Price = 0m, Fee = 0m,
                RealizedPnl = 500m, TradeDate = d2, CreatedAt = DateTime.UtcNow
            });
            foreach (var d in new[] { d1, d2, d3 })
                db.StockDailySnapshots.Add(new StockDailySnapshot
                {
                    SnapshotDate = d, Account = "招行", HoldingCount = 1, CostValue = 10000m,
                    MarketValue = 10000m, Cash = 0m, Equity = 10000m, Principal = 10000m, RealProfit = 0m,
                    CreatedAt = DateTime.UtcNow
                });
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = d1, Account = "招行", Code = "600036", Name = "测试股", Shares = 1000m,
                CostPrice = 10m, Price = 10m, MarketValue = 10000m, CreatedAt = DateTime.UtcNow
            });
            // d3 明细 500 股，与倒推 1000 对不上 → mismatch
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = d3, Account = "招行", Code = "600036", Name = "测试股", Shares = 500m,
                CostPrice = 10m, Price = 10m, MarketValue = 5000m, CreatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 60, threshold: 0.40m);

        Assert.Equal(1, r.QualityCounts[StockSampleQuality.High]);     // d1
        Assert.Equal(1, r.QualityCounts[StockSampleQuality.Medium]);   // d2
        Assert.Equal(1, r.QualityCounts[StockSampleQuality.Low]);      // d3
        Assert.Contains(r.Notes, n => n.Contains("样本可信度分档"));

        // 逐日 Quality：d1 high、d2 medium、d3 low
        Assert.Equal(StockSampleQuality.High, r.RecentDays.Single(d => d.Date == d1).Quality);
        Assert.Equal(StockSampleQuality.Medium, r.RecentDays.Single(d => d.Date == d2).Quality);
        Assert.Equal(StockSampleQuality.Low, r.RecentDays.Single(d => d.Date == d3).Quality);

        // Drift 统计口径不变：2 条校验过、1 条对不上
        Assert.Equal(2, r.DriftChecked);
        Assert.Equal(1, r.DriftMismatch);

        // high 档只有 d1：样本 1 条、被点名 1 条（权重 100% > 40%）
        Assert.Equal(1, r.HighSampleCount);
        Assert.Equal(1, r.HighFlaggedCount);
        // 没有 K 线 → high 档 20 日结论必须是 null，不是 0
        Assert.Null(r.HighAvgForward20Pct);
        Assert.Null(r.HighBaselineAvgForward20Pct);
    }

    [Fact]
    public async Task Replay_HighOnlyConclusion_WarnsWhenDirectionFlips()
    {
        // snapshot 锚点模式：日历只剩有明细的两天，样本数确定。
        // d1 明细与倒推一致 → high，后 20 日 +30%；d2 明细对不上 → low，后 20 日 -50%。
        // 全样本被点名均值 = (30 - 50)/2 = -10%，high 档 = +30% → 方向相反，必须给出警示。
        var d1 = DateTime.Today.AddDays(-40);
        var d2 = DateTime.Today.AddDays(-20);
        var buyDay = DateTime.Today.AddDays(-100);
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "测试股", Shares = 1000m, CostPrice = 10m, Account = "招行",
                OpenDate = buyDay, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockTrades.Add(new StockTrade
            {
                Code = "600036", Account = "招行", Side = "buy", Shares = 1000m, Price = 10m, Fee = 0m,
                RealizedPnl = 0m, TradeDate = buyDay, CreatedAt = DateTime.UtcNow
            });
            db.StockDailySnapshots.Add(new StockDailySnapshot
            {
                SnapshotDate = d1, Account = "招行", HoldingCount = 1, CostValue = 10000m,
                MarketValue = 10000m, Cash = 0m, Equity = 10000m, Principal = 10000m, RealProfit = 0m,
                CreatedAt = DateTime.UtcNow
            });
            // d2 锚点后股数 400 → 市值 400 × 13 = 5200，总资产给 5200 → 权重仍 100%
            db.StockDailySnapshots.Add(new StockDailySnapshot
            {
                SnapshotDate = d2, Account = "招行", HoldingCount = 1, CostValue = 5200m,
                MarketValue = 5200m, Cash = 0m, Equity = 5200m, Principal = 10000m, RealProfit = 0m,
                CreatedAt = DateTime.UtcNow
            });
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = d1, Account = "招行", Code = "600036", Name = "测试股", Shares = 1000m,
                CostPrice = 10m, Price = 10m, MarketValue = 10000m, CreatedAt = DateTime.UtcNow
            });
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = d2, Account = "招行", Code = "600036", Name = "测试股", Shares = 400m,
                CostPrice = 10m, Price = 13m, MarketValue = 5200m, CreatedAt = DateTime.UtcNow
            });
        });
        var klines = new Dictionary<string, List<string>>
        {
            ["600036"] = KlinePhases(
                (DateTime.Today.AddDays(-120), 10m),
                (d1.AddDays(10), 13m),    // d1 之后 20 日落在 13 → +30%
                (d2.AddDays(10), 6.5m))   // d2 之后 20 日落在 6.5 → -50%
        };
        var svc = new KlinePortfolioService(factory, klines);

        var r = await svc.GetTradeReplayAsync(days: 120, threshold: 0.40m, windowAnchor: "snapshot");

        Assert.Equal(1, r.QualityCounts[StockSampleQuality.High]);
        Assert.Equal(1, r.QualityCounts[StockSampleQuality.Low]);
        Assert.Equal(1, r.HighSampleCount);
        Assert.Equal(1, r.HighFlaggedCount);
        Assert.Equal(1, r.HighMeasured20);
        Assert.Equal(30m, r.HighAvgForward20Pct);
        // 全样本被点名均值 -10%，与 high 档 +30% 方向相反
        Assert.Equal(-10m, r.AvgForward20Pct);
        Assert.Contains(r.Notes, n => n.Contains("方向相反"));
    }

    [Fact]
    public async Task Replay_AnchorUnreliableCode_ForcesLow()
    {
        // 窗口内净买入 1000 > 当前持仓 500 → 起点反推为负，且没有快照明细可修复 → 该代码样本一律 low
        var factory = await NewDbAsync(db =>
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "测试股", Shares = 500m, CostPrice = 10m, Account = "招行",
                OpenDate = DateTime.Today.AddDays(-100), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            db.StockTrades.Add(new StockTrade
            {
                Code = "600036", Account = "招行", Side = "buy", Shares = 1000m, Price = 10m, Fee = 0m,
                RealizedPnl = 0m, TradeDate = DateTime.Today.AddDays(-20), CreatedAt = DateTime.UtcNow
            });
            db.StockDailySnapshots.Add(new StockDailySnapshot
            {
                SnapshotDate = DateTime.Today.AddDays(-5), Account = "招行", HoldingCount = 1, CostValue = 5000m,
                MarketValue = 5000m, Cash = 0m, Equity = 5000m, Principal = 5000m, RealProfit = 0m,
                CreatedAt = DateTime.UtcNow
            });
        });
        var svc = NewService(factory);

        var r = await svc.GetTradeReplayAsync(days: 60, threshold: 0.40m);

        Assert.Contains("600036", r.AnchorUnreliableCodes);
        // 分母是快照（本来够 high），但锚点不可信必须压到 low
        Assert.Equal(0, r.QualityCounts[StockSampleQuality.High]);
        Assert.Equal(0, r.QualityCounts[StockSampleQuality.Medium]);
        Assert.True(r.QualityCounts[StockSampleQuality.Low] > 0);
        Assert.Equal(0, r.HighSampleCount);
        Assert.Contains(r.Notes, n => n.Contains("high 档一条样本都没有"));
    }
}
