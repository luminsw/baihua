using Baihua.Contracts.Stock;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 估值分位进决策的口径（S3 估值过热提醒 + 提示词事实文本），纯函数、便于单测。
///
/// 证据纪律（docs/HANDOFF_2026-12-10.md「估值分位要不要进决策」）：
/// 只做两件不需要前瞻收益证据的事——
/// ① 「贵 → 提醒复核」：这是风险控制方向（STOCK_V2_DESIGN S3：估值过热 &gt; 80% → 减半），
///    不是「便宜 → 会涨」的加分；先按 review 级提醒，不自动给减仓动作。
/// ② 「把可核对的事实交出去」：AI 提示词里的估值不再靠模型猜，而是带上真实分位数字。
/// 「便宜」方向的加分 / 评分权重（V 因子）在规则复盘面板攒出前瞻收益证据之前一律不动。
///
/// 过热提醒会随每日快照落 <c>StockRuleSignals</c>，规则复盘面板自动积累
/// 「过热提醒后 5/20 日真实涨跌」的证据——这正是证据的来源，不是绕过它。
/// </summary>
public static class StockValuationDecision
{
    /// <summary>
    /// 估值过热阈值：5 年分位 &gt; 80 视为「贵」。
    /// 口径与 STOCK_V2_DESIGN 的 S3（V 分位 &gt; 80% → 减半）一致；
    /// 展示档位在 Web 端 StockUiText.ValuationBand（&gt;80 = 贵），改阈值时两处一起看。
    /// 0~100 刻度、越低越便宜（见 StockValuationDto.PePct5y）。
    /// </summary>
    public const decimal OverheatPct = 80m;

    /// <summary>
    /// 单行事实文本：PE/PB/PS 的 5 年分位（0~100，越低越便宜），如
    /// 「PE 5 年分位 85%、PB 5 年分位 72%」。一个分位都没有（亏损 / 样本不足 / 取数失败）时返回 null。
    /// </summary>
    public static string? FactLine(StockValuationDto v)
    {
        if (v.Error != null) return null;
        var parts = new List<string>(3);
        if (v.PePct5y.HasValue) parts.Add($"PE 5 年分位 {v.PePct5y.Value:F0}%");
        if (v.PbPct5y.HasValue) parts.Add($"PB 5 年分位 {v.PbPct5y.Value:F0}%");
        if (v.PsPct5y.HasValue) parts.Add($"PS 5 年分位 {v.PsPct5y.Value:F0}%");
        return parts.Count == 0 ? null : string.Join("、", parts);
    }

    /// <summary>
    /// S3 过热提醒：PE 5 年分位 &gt; <see cref="OverheatPct"/> 触发；
    /// PE 算不出来（亏损股）时退回 PB 分位。都没值 / 取数失败 / 未超阈值返回 null。
    /// </summary>
    public static string? OverheatAlert(StockValuationDto? v)
    {
        if (v == null || v.Error != null) return null;
        if (v.PePct5y > OverheatPct)
            return $"估值过热：PE 5 年分位 {v.PePct5y.Value:F0}%（阈值 {OverheatPct:F0}%），按卖出规则 S3 复核是否减半";
        if (!v.PePct5y.HasValue && v.PbPct5y > OverheatPct)
            return $"估值过热：PE 不可算，PB 5 年分位 {v.PbPct5y.Value:F0}%（阈值 {OverheatPct:F0}%），按卖出规则 S3 复核是否减半";
        return null;
    }

    /// <summary>
    /// 给持仓批量打 S3 提醒：触发的 hold 提升为 review（review / reduce 不动、不重复升级）。
    /// 估值缺失或出错的持仓静默跳过——估值取数失败不该让快照 / 组合总览跟着失败。
    /// </summary>
    public static void ApplyOverheatAlerts(IEnumerable<StockHoldingDto> holdings, IEnumerable<StockValuationDto> valuations)
    {
        var byCode = new Dictionary<string, StockValuationDto>(StringComparer.Ordinal);
        foreach (var v in valuations)
            if (!string.IsNullOrEmpty(v.Code) && v.Error == null)
                byCode[v.Code] = v;

        foreach (var h in holdings)
        {
            if (!byCode.TryGetValue(h.Code, out var v)) continue;
            var alert = OverheatAlert(v);
            if (alert == null) continue;
            if (!h.Alerts.Contains(alert)) h.Alerts.Add(alert);
            if (string.Equals(h.Action, "hold", StringComparison.Ordinal))
                h.Action = "review";
        }
    }
}
