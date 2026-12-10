using Baihua.Web.Localization;
using Microsoft.Extensions.Localization;

namespace Baihua.Web.Components.Stock;

/// <summary>
/// 股票页面共用的展示口径。
///
/// 抽出来的理由不是「少写几行」，而是**同一份数据只能有一种写法**：
/// 规则复盘表和 AI 复盘表都要在「没有样本」时显示「—」，
/// 如果各自实现，迟早出现一边「—」一边「0.00%」的情形——而 0.00% 会被读成
/// 「不涨不跌」，实际是「还不知道」。这类错在界面上看不出来，只能靠统一口径防。
/// </summary>
public static class StockUiText
{
    /// <summary>持仓动作 / 规则动作的中文名（未知动作按「持有」处理，不抛异常）</summary>
    public static string ActionLabel(IStringLocalizer<SharedResources> l, string? action) => action switch
    {
        "reduce" => l["Stock2_ActionReduce"].Value,
        "review" => l["Stock2_ActionReview"].Value,
        _ => l["Stock2_ActionHold"].Value
    };

    /// <summary>
    /// 可空百分比。没有样本时是「—」，不是「0.00%」：
    /// 后者把「不知道」说成「不涨不跌」，而这两件事在复盘里含义完全相反。
    /// </summary>
    public static string Pct(decimal? value)
        => value.HasValue ? value.Value.ToString("F2") + "%" : "—";

    /// <summary>命中率（0~1 的小数）转「80%」；null 同样返回「—」</summary>
    public static string HitRate(decimal? rate)
        => rate.HasValue ? (rate.Value * 100m).ToString("F0") + "%" : "—";

    /// <summary>
    /// 阈值参数的显示口径：百分比规则（score/jump 等）把 0.4 写成「40%」，
    /// 最小持仓数（minholdings）是计数值，写成「3 只」而不是「300%」。
    /// 口径放在这里而不是各面板自己写，是因为同一个值在「当前值」和「候选值」两列
    /// 必须长得一样，否则用户没法横向对比。
    /// </summary>
    public static string Threshold(decimal value, string? rule)
        => rule?.ToLowerInvariant() switch
        {
            "minholdings" => value.ToString("F0") + " 只",
            // 回撤与止盈带符号：写成「−10% / +30%」一眼能看出是往下让还是往上够
            "trailing" => "−" + (value * 100m).ToString("F0") + "%",
            "takeprofit" => "+" + (value * 100m).ToString("F0") + "%",
            _ => (value * 100m).ToString("F0") + "%"
        };

    /// <summary>推荐条件文本：策略 · 行业 · 周期，全空时写「综合/全部」</summary>
    public static string ConditionText(string? strategy, string? industry, string? horizon)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(strategy))
        {
            parts.Add(strategy switch
            {
                "value" => "价值",
                "growth" => "成长",
                "technical" => "技术",
                "dividend" => "股息",
                _ => strategy
            });
        }
        if (!string.IsNullOrWhiteSpace(industry)) parts.Add(industry);
        if (!string.IsNullOrWhiteSpace(horizon))
            parts.Add(horizon == "short" ? "短期" : horizon == "long" ? "长期" : horizon);
        return parts.Count == 0 ? "综合/全部" : string.Join(" · ", parts);
    }

    /// <summary>方向文本：buy→买入，sell→卖出/规避</summary>
    public static string DirectionText(string? direction, bool withAvoid = true)
        => direction == "sell" ? (withAvoid ? "卖出/规避" : "卖") : "买入";

    /// <summary>
    /// 流水方向的中文名。流水里还有 buy/sell 之外的 dividend（分红）和 adjust（送转调整），
    /// 统一在这里翻译，避免每个表格各写一套 switch 后对不上。
    /// 未知值原样返回而不是塞「买入」——把未知方向显示成买入会误导对账。
    /// </summary>
    public static string TradeSideLabel(IStringLocalizer<SharedResources> l, string? side) => side switch
    {
        "buy" => l["Stock2_SideBuy"].Value,
        "sell" => l["Stock2_SideSell"].Value,
        "dividend" => l["Stock2_SideDividend"].Value,
        "adjust" => l["Stock2_SideAdjust"].Value,
        _ => side ?? ""
    };

    /// <summary>
    /// 估值分位的分档口径（≤20 便宜 / ≤40 偏低 / ≤60 中性 / ≤80 偏高 / &gt;80 贵）。
    ///
    /// 阈值只写在这一处：同一只票在持仓表和估值面板必须同档，各写一套迟早出现
    /// 一边「便宜」一边「中性」。null（亏损、样本不足）单独成一档——它不是「中性」，
    /// 是「算不出来」，显示时必须区分，否则「不知道」会被读成「不贵不便宜」。
    /// </summary>
    public static string? ValuationBand(decimal? pct) => pct switch
    {
        null => null,
        <= 20m => "cheap",
        <= 40m => "low",
        <= 60m => "fair",
        <= 80m => "high",
        _ => "expensive"
    };

    /// <summary>分档中文名。null 返回「—」而不是「中性」：见 <see cref="ValuationBand"/></summary>
    public static string ValuationBandLabel(IStringLocalizer<SharedResources> l, decimal? pct)
        => ValuationBand(pct) switch
        {
            "cheap" => l["Stock2_ValuationCheap"].Value,
            "low" => l["Stock2_ValuationLow"].Value,
            "fair" => l["Stock2_ValuationFair"].Value,
            "high" => l["Stock2_ValuationHigh"].Value,
            "expensive" => l["Stock2_ValuationExpensive"].Value,
            _ => "—"
        };

    /// <summary>
    /// 分档徽标配色。绿=便宜、红=贵，和「涨红跌绿」不冲突——那是价格方向，
    /// 这里是估值高低，两个维度同一颜色会让人以为涨跌和贵贱是同一件事。
    /// </summary>
    public static string ValuationBandClass(decimal? pct) => ValuationBand(pct) switch
    {
        "cheap" => "bg-success",
        "low" => "bg-success-subtle text-success-emphasis",
        "fair" => "bg-secondary",
        "high" => "bg-warning text-dark",
        "expensive" => "bg-danger",
        _ => "bg-light text-muted"
    };

    /// <summary>分位数字的显示口径：保留 1 位小数；null 写「—」（不写 0%，理由同上）</summary>
    public static string Pct1(decimal? value) => value.HasValue ? value.Value.ToString("F1") + "%" : "—";

    /// <summary>
    /// 单格转义：含制表符/换行/引号时按 CSV 规则包双引号。
    /// 复制出去的是制表符分隔文本——粘进 Excel / Numbers 会直接分列，
    /// 而逗号分隔在中文环境下经常要经过「导入向导」才能分列。
    /// </summary>
    public static string EscapeCell(string? value)
    {
        var v = value ?? string.Empty;
        if (v.IndexOfAny(['\t', '\n', '\r', '"']) < 0) return v;
        return "\"" + v.Replace("\"", "\"\"") + "\"";
    }
}
