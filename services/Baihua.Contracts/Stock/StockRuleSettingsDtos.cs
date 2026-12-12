namespace Baihua.Contracts.Stock;

/// <summary>
/// 六条规则参数的阈值设置：库里的覆盖项 + 代码默认，合成为「当前生效值」。
///
/// 界面要回答两个问题，所以除了数值还带 <see cref="CustomRules"/>：
/// 「现在用的是多少」与「这是我改过的、还是系统默认」。只说数值的话，
/// 用户没法判断自己是不是半年前把止损线调松过。
/// </summary>
public class StockRuleSettingsDto
{
    /// <summary>单票权重上限（0.40 = 40%）</summary>
    public decimal MaxSingleWeight { get; set; } = StockRuleThresholds.Default.MaxSingleWeight;

    /// <summary>止损线（0.85 = 成本的 85%）</summary>
    public decimal StopLossRatio { get; set; } = StockRuleThresholds.Default.StopLossRatio;

    /// <summary>移动止损回撤（0.10 = 从最高价回落 10%）</summary>
    public decimal TrailingStopRatio { get; set; } = StockRuleThresholds.Default.TrailingStopRatio;

    /// <summary>分批止盈线（0.30 = 浮盈 30%）</summary>
    public decimal TakeProfitRatio { get; set; } = StockRuleThresholds.Default.TakeProfitRatio;

    /// <summary>集中度规则的最小持仓数</summary>
    public int MinHoldingsForConcentration { get; set; } = StockRuleThresholds.Default.MinHoldingsForConcentration;

    /// <summary>集中度触发减仓后要减到的权重（默认 1/3 ≈ 33.3%）</summary>
    public decimal ReduceTargetWeight { get; set; } = StockRuleThresholds.Default.ReduceTargetWeight;

    /// <summary>用户明确改过的项（concentration / stoploss / trailing / takeprofit / minholdings / reducetarget）</summary>
    public List<string> CustomRules { get; set; } = new();

    /// <summary>改过至少一项：false 时界面显示「全部为默认值」</summary>
    public bool Custom => CustomRules.Count > 0;

    public DateTime? UpdatedAt { get; set; }

    public StockRuleThresholds ToThresholds() => new(
        MaxSingleWeight, StopLossRatio, TrailingStopRatio, TakeProfitRatio,
        MinHoldingsForConcentration, ReduceTargetWeight);
}

/// <summary>
/// 采纳某一档阈值（调参表里点「采用」）或恢复默认。
/// 一次只改一项：调参是逐条规则的判断，不是一张要一次填完的表。
/// </summary>
public class StockRuleThresholdUpdateRequest
{
    /// <summary>concentration / stoploss / trailing / takeprofit / minholdings / reducetarget；all = 全部恢复默认（此时 Value 忽略）</summary>
    public string Rule { get; set; } = "";

    /// <summary>新的阈值（小数口径）；null = 把这一项恢复成代码默认</summary>
    public decimal? Value { get; set; }
}

/// <summary>采纳结果；校验不过时带原因，不改库也不抛异常</summary>
public class StockRuleThresholdUpdateResult
{
    public bool Success { get; set; }

    public string Message { get; set; } = "";

    /// <summary>改完之后的完整设置（界面直接用它刷新，不必再请求一次）</summary>
    public StockRuleSettingsDto Settings { get; set; } = new();

    /// <summary>不算错误但值得说一句的情况（例如移动止损回撤 ≥ 前提浮盈，会和 S1 完全重合）</summary>
    public List<string> Notes { get; set; } = new();
}
