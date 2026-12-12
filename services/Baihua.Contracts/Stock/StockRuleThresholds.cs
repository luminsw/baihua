namespace Baihua.Contracts.Stock;

/// <summary>
/// 六个可调的规则参数。
///
/// 前五个进「调参表」，因为只有它们有「回放证据」：调参面板能用日快照回放算出
/// 「换这一档会多抓/少抓几条、抓到之后后市如何」。减仓目标权重（<see cref="ReduceTargetWeight"/>）
/// 也存库、也能改，但刻意不进调参表：面板回放的是「这条规则触发不触发」，
/// 不是「触发后减到多少」，给不出有证据的候选档位。
/// 另外两个参数留成代码常量：时间止损的 730 天（快照窗口通常远短于两年，回放不出来）
/// 与移动止损的前提浮盈 10%（它和回撤比例绑在同一条价格线上，单独调会让两条规则互相打架）。
///
/// 值一律用小数（0.40 = 40%、0.85 = 成本价的 85%），与 DTO 里其它比例字段口径一致。
/// </summary>
public readonly record struct StockRuleThresholds(
    decimal MaxSingleWeight,
    decimal StopLossRatio,
    decimal TrailingStopRatio,
    decimal TakeProfitRatio,
    int MinHoldingsForConcentration,
    decimal ReduceTargetWeight)
{
    /// <summary>代码里的默认值。库里的行只存「用户改过的项」，没存的项回落到这里</summary>
    public static readonly StockRuleThresholds Default = new(
        MaxSingleWeight: 0.40m,
        StopLossRatio: 0.85m,
        TrailingStopRatio: 0.10m,
        TakeProfitRatio: 0.30m,
        MinHoldingsForConcentration: 3,
        ReduceTargetWeight: 1m / 3m);
}
