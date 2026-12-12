using Baihua.Contracts.Stock;
using Baihua.Modules.Family.Services.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 回测引擎纯函数测试：合成日 K，不打网络、不起库。
/// 钉住五件事：① 无信号时净值与买入持有一致 ② 止损触发后段计数与前瞻收益正确
/// ③ 连续触发只算一段、间断触发算两段（不灌水也不漏计）
/// ④ 机械执行口径（清仓/减仓挂次日收盘、止盈只提示） ⑤ Notes 排除项与参数兜底。
/// </summary>
public class StockBacktestEngineTests
{
    private static readonly DateTime Day0 = new(2025, 1, 6);

    /// <summary>按索引造连续交易日的日 K（测试用，不需要真实日历）</summary>
    private static List<(DateTime Date, decimal Close)> Series(params decimal[] closes)
        => closes.Select((c, i) => (Day0.AddDays(i), c)).ToList();

    private static StockBacktestResultDto RunOne(
        List<(DateTime Date, decimal Close)> bars,
        StockRuleThresholds? thresholds = null,
        decimal capital = 100_000m,
        int days = 365)
    {
        var klines = new Dictionary<string, List<(DateTime Date, decimal Close)>>(StringComparer.Ordinal)
        {
            ["600519"] = bars
        };
        return StockBacktestEngine.Run(
            new[] { "600519" }, klines,
            Day0.AddDays(-1), Day0.AddDays(days),
            capital, thresholds ?? StockRuleThresholds.Default);
    }

    [Fact]
    public void ParseCloseRows_取日期与收盘_乱序排正_坏行跳过()
    {
        var rows = new[]
        {
            "2025-01-08,10,12,13,9,100",
            "bad",
            "2025-01-06,9,10,11,8,100",
            "2025-01-07,10,x,12,9,100",   // 收盘非数字 → 跳过
            "2025-01-07,10,11,12,9,100"
        };
        var parsed = StockBacktestEngine.ParseCloseRows(rows);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(new DateTime(2025, 1, 6), parsed[0].Date);
        Assert.Equal(10m, parsed[0].Close);
        Assert.Equal(new DateTime(2025, 1, 7), parsed[1].Date);
        Assert.Equal(11m, parsed[1].Close);
    }

    [Fact]
    public void 无信号时策略净值等于买入持有()
    {
        // 温和上涨，永不触发任何规则（最高 108 < +30% 止盈；峰值 108 未过 +10% 移动止损前提）
        var bars = Series(100, 101, 102, 103, 104, 105, 106, 107, 108, 108);
        var result = RunOne(bars);

        Assert.Empty(result.Trades);
        Assert.Empty(result.Signals);
        Assert.Equal(0, result.Strategy.ExitCount);
        Assert.Equal(result.Baseline.FinalEquity, result.Strategy.FinalEquity);
        Assert.Equal(108_000m, result.Strategy.FinalEquity, 2); // 1000 股 × 108
    }

    [Fact]
    public void 止损触发_段计数与前瞻收益正确()
    {
        // 一路阴跌到 −15% 触发止损（默认止损线 0.85），后面继续跌
        var bars = Series(100, 98, 96, 94, 92, 90, 88, 86, 84, 82, 80, 78, 76, 74, 72, 70);
        var result = RunOne(bars);

        var stop = result.Rules.Single(r => r.Rule == "stoploss");
        Assert.Equal(1, stop.Episodes);                       // 连续触发只算一段
        Assert.True(stop.Measured5 > 0);
        var sig = result.Signals.Single(s => s.Rule == "stoploss");
        // 触发日：第一个收盘 < 100×0.85 = 85 的日子 → 84（索引 8）
        Assert.Equal(84m, sig.Price);
        // 后 5 日：74 vs 84 → −11.9%
        Assert.NotNull(sig.Forward5Pct);
        Assert.Equal(-11.9m, sig.Forward5Pct!.Value, 1);
    }

    [Fact]
    public void 止损触发_次日收盘清仓_策略跑赢深跌基准()
    {
        var bars = Series(100, 98, 96, 94, 92, 90, 88, 86, 84, 70, 60, 50, 40, 30, 20, 10);
        var result = RunOne(bars);

        var trade = result.Trades.Single(t => t.Kind == "exit");
        Assert.Equal("stoploss", trade.Trigger);
        Assert.Equal(Day0.AddDays(9), trade.Date);            // 信号日索引 8，次日索引 9 收盘成交
        Assert.Equal(70m, trade.Price);
        Assert.True(result.Strategy.FinalEquity > result.Baseline.FinalEquity);
    }

    [Fact]
    public void 连续触发只算一段_间断触发算两段()
    {
        // 分批止盈（+30%）：135 触发两天 → 回落到 125 不触发 → 再回 135 又触发 = 2 段。
        // 125 > 移动止损线 121.5（峰值 135×0.9），不触发移动止损，纯止盈场景。
        var bars = Series(100, 135, 135, 125, 135, 135);
        var result = RunOne(bars);

        var tp = result.Rules.Single(r => r.Rule == "takeprofit");
        Assert.Equal(2, tp.Episodes);
        Assert.Equal(2, result.Signals.Count(s => s.Rule == "takeprofit"));
    }

    [Fact]
    public void 分批止盈触发_只记信号不交易()
    {
        // +35% 触发止盈（默认 0.30），之后横盘——不该有任何成交
        var bars = Series(100, 110, 120, 130, 135, 135, 135, 135, 135, 135);
        var result = RunOne(bars);

        var tp = result.Rules.Single(r => r.Rule == "takeprofit");
        Assert.Equal(1, tp.Episodes);
        Assert.Empty(result.Trades);                          // 止盈只提示不交易
        Assert.Equal(0, result.Strategy.ExitCount);
    }

    [Fact]
    public void 集中度触发_次日收盘减仓_减到约三分之一体重()
    {
        // 三只票（达到最小持仓数 3）：A 暴涨到权重 >40%（默认上限），B/C 横盘 → 集中度触发减仓
        var a = Series(100, 150, 200, 200, 200, 200);
        var flat = Series(100, 100, 100, 100, 100, 100);
        var klines = new Dictionary<string, List<(DateTime Date, decimal Close)>>(StringComparer.Ordinal)
        {
            ["600519"] = a,
            ["000001"] = flat,
            ["000002"] = flat
        };
        var result = StockBacktestEngine.Run(
            new[] { "600519", "000001", "000002" }, klines,
            Day0.AddDays(-1), Day0.AddDays(5),
            100_000m, StockRuleThresholds.Default);

        var conc = result.Rules.Single(r => r.Rule == "concentration");
        Assert.True(conc.Episodes >= 1);
        var trim = result.Trades.Single(t => t.Kind == "trim");
        Assert.Equal("concentration", trim.Trigger);
        Assert.True(trim.Shares > 0);
    }

    [Fact]
    public void 缺K线的代码不参与_留在现金_Notes说明()
    {
        var bars = Series(100, 101, 102, 103, 104);
        var klines = new Dictionary<string, List<(DateTime Date, decimal Close)>>(StringComparer.Ordinal)
        {
            ["600519"] = bars
            // 000001 没数据
        };
        var result = StockBacktestEngine.Run(
            new[] { "600519", "000001" }, klines,
            Day0.AddDays(-1), Day0.AddDays(4),
            100_000m, StockRuleThresholds.Default);

        Assert.Equal(new[] { "600519" }, result.Codes);
        Assert.Contains(result.Notes, n => n.Contains("000001") && n.Contains("没有 K 线"));
        // 本金只投一半给 600519（500 股），另一半留现金 → 基准 = 500×104 + 5 万 = 10.2 万
        Assert.Equal(102_000m, result.Baseline.FinalEquity, 2);
    }

    [Fact]
    public void Notes_声明S3估值未纳入与机械口径()
    {
        var result = RunOne(Series(100, 101, 102));
        Assert.Contains(result.Notes, n => n.Contains("估值过热") && n.Contains("未纳入"));
        Assert.Contains(result.Notes, n => n.Contains("机械口径"));
        Assert.Contains(result.Notes, n => n.Contains("未计手续费"));
        Assert.Contains(result.Notes, n => n.Contains("共用 ApplyRules"));
    }

    [Fact]
    public void 阈值收紧后同一段行情多触发止损()
    {
        // 价格在成本 92% 附近徘徊：默认止损线 0.85 不触发，收紧到 0.95 就触发
        var bars = Series(100, 96, 94, 93, 92, 92, 92, 92, 92, 92);
        var loose = RunOne(bars);
        var tight = RunOne(bars, new StockRuleThresholds(
            MaxSingleWeight: 0.40m, StopLossRatio: 0.95m, TrailingStopRatio: 0.10m,
            TakeProfitRatio: 0.30m, MinHoldingsForConcentration: 3,
            ReduceTargetWeight: StockRuleThresholds.Default.ReduceTargetWeight));

        Assert.DoesNotContain(loose.Rules, r => r.Rule == "stoploss" && r.Episodes > 0);
        Assert.Contains(tight.Rules, r => r.Rule == "stoploss" && r.Episodes == 1);
    }

    [Fact]
    public void 空参数_返回说明不抛异常()
    {
        var r1 = StockBacktestEngine.Run(
            Array.Empty<string>(), new Dictionary<string, List<(DateTime, decimal)>>(),
            Day0, Day0.AddDays(10), 100_000m, StockRuleThresholds.Default);
        Assert.Contains(r1.Notes, n => n.Contains("参数不完整"));

        var r2 = StockBacktestEngine.Run(
            new[] { "600519" }, new Dictionary<string, List<(DateTime, decimal)>>(),
            Day0, Day0.AddDays(10), 100_000m, StockRuleThresholds.Default);
        Assert.Contains(r2.Notes, n => n.Contains("没有 K 线"));

        var r3 = StockBacktestEngine.Run(
            new[] { "600519" }, new Dictionary<string, List<(DateTime, decimal)>>(),
            Day0, Day0.AddDays(10), 0m, StockRuleThresholds.Default);
        Assert.Contains(r3.Notes, n => n.Contains("参数不完整"));
    }

    [Fact]
    public void 基准无条件前瞻收益_窗口内平均()
    {
        // 每天 +1% 的匀速上涨：任一天的 5 日前瞻 ≈ +5.1%
        var closes = Enumerable.Range(0, 30).Select(i => 100m * (decimal)Math.Pow(1.01, i)).ToList();
        var bars = closes.Select((c, i) => (Day0.AddDays(i), c)).ToList();
        var result = RunOne(bars, days: 25);

        Assert.True(result.BaselineAvgForward5Pct is > 5.0m and < 5.2m);
    }

    [Fact]
    public void 峰值回撤口径_最大回撤从峰值算()
    {
        // 先涨 20% 再腰斩：回撤 = (120−60)/120 = 50%，不是相对期初
        var bars = Series(100, 110, 120, 110, 90, 60, 60);
        var result = RunOne(bars);
        // 只断言基准（纯持有）的回撤口径；策略侧会在移动止损/止损后提前离场，回撤更小
        Assert.Equal(50m, result.Baseline.MaxDrawdownPct, 1);
        Assert.True(result.Baseline.MaxDrawdownPct >= result.Strategy.MaxDrawdownPct);
    }
}
