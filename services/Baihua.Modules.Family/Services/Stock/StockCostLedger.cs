using Baihua.Data.Entities;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 成本价变更的**唯一推演入口**（待办第 8 条）。
///
/// 背景：此前「买入 / 送转 / 配股 / 手工改成本」各自手写加权平均算式，
/// 对账重放（<c>BuildReconciliation</c>）与快照补录（<c>CostAt</c>）又各写了一套 switch，
/// 三处对同一条流水可以算出不同成本价——尤其 adjust 在补录里被当成「成本总额不变」、
/// 在对账里却是「带成本增量」。口径一漂，diffCount 与归因 variance 就会莫名偏大。
///
/// 现在：写入路径用 <see cref="Apply"/> 算新状态，对账与补录都用 <see cref="FromTrade"/>
/// 把落库流水还原成同一个 Event 再 Apply。三处共用一份算式，不可能再分叉。
///
/// 事件 ↔ 流水的对应（重放契约，改这里必须同步改写入侧）：
///   buy      → Shares / Price=净成交价 / Fee
///   sell     → Shares（按卖出前的移动加权成本结转）
///   bonus    → Shares（成本总额不变，单价被摊薄）
///   rights   → Shares / Price=配股价（认购花费计入成本总额）
///   adjust   → Shares≠0 时 Price =「成本总额增量 / 股数增量」；
///              Shares==0 时 Price **直接就是成本总额增量**（纯改成本价，不改股数）
///   dividend → 不动股数与成本（现金分红只进现金与已实现，刻意不摊薄成本）
/// </summary>
public static class StockCostLedger
{
    /// <summary>某一时点的成本状态：股数 + 成本总额。单价由两者相除得到，不单独存，避免两处取整漂移。</summary>
    public readonly record struct State(decimal Shares, decimal TotalCost)
    {
        public decimal CostPrice => Shares > 0m ? TotalCost / Shares : 0m;

        public static State Empty => new(0m, 0m);

        public static State From(StockHolding h) => new(h.Shares, h.Shares * h.CostPrice);
    }

    public enum EventKind { Buy, Sell, Bonus, Rights, Adjust, Dividend }

    /// <summary>
    /// 一次成本变更。CostDelta 是「成本总额增量」，只有 Adjust 用得到；
    /// 其余事件由 Shares / Price / Fee 自己推出增量，写入与重放都走同一套字段。
    /// </summary>
    public readonly record struct Event(EventKind Kind, decimal Shares, decimal Price, decimal Fee, decimal CostDelta);

    public static Event Buy(decimal shares, decimal price, decimal fee) => new(EventKind.Buy, shares, price, fee, 0m);
    public static Event Sell(decimal shares) => new(EventKind.Sell, shares, 0m, 0m, 0m);
    public static Event Bonus(decimal shares) => new(EventKind.Bonus, shares, 0m, 0m, 0m);
    public static Event Rights(decimal shares, decimal price) => new(EventKind.Rights, shares, price, 0m, 0m);
    public static Event Adjust(decimal sharesDelta, decimal costDelta) => new(EventKind.Adjust, sharesDelta, 0m, 0m, costDelta);
    public static Event Dividend() => new(EventKind.Dividend, 0m, 0m, 0m, 0m);

    /// <summary>把一条落库流水还原成事件：对账重放与历史快照补录都必须走这里。</summary>
    public static Event FromTrade(StockTrade t)
    {
        var side = (t.Side ?? "").ToLowerInvariant();
        return side switch
        {
            "buy" => Buy(t.Shares, t.Price, t.Fee),
            "sell" => Sell(t.Shares),
            "bonus" => Bonus(t.Shares),
            "rights" => Rights(t.Shares, t.Price),
            // Shares==0 是「纯改成本价」：Price 直接存成本总额增量，不能再乘 Shares。
            "adjust" => Adjust(t.Shares, t.Shares == 0m ? t.Price : t.Shares * t.Price),
            // dividend 及未知 side 都不动股数与成本
            _ => Dividend()
        };
    }

    /// <summary>
    /// 把 Adjust 事件落成流水的 (Shares, Price)，保证 <see cref="FromTrade"/> 能原样还原 CostDelta。
    /// 纯改成本价时股数增量为 0，没法再拿 Price 当「单价」，约定此时 Price 直接存成本总额增量。
    /// </summary>
    public static (decimal Shares, decimal Price) ToAdjustFields(Event e)
    {
        if (e.Kind != EventKind.Adjust)
            throw new ArgumentException("只有 Adjust 事件能落成台账修正流水", nameof(e));
        return e.Shares == 0m
            ? (0m, e.CostDelta)
            : (e.Shares, e.CostDelta / e.Shares);
    }

    /// <summary>推演一次变更。卖出按卖出前的移动加权成本结转；股数被卖穿时整组归零（与旧重放口径一致）。</summary>
    public static State Apply(State s, Event e)
    {
        var shares = s.Shares;
        var cost = s.TotalCost;
        switch (e.Kind)
        {
            case EventKind.Buy:
                shares += e.Shares;
                cost += e.Shares * e.Price + e.Fee;
                break;
            case EventKind.Bonus:
                shares += e.Shares;              // 成本总额不变，单价被摊薄
                break;
            case EventKind.Rights:
                shares += e.Shares;
                cost += e.Shares * e.Price;      // 认购花费进成本
                break;
            case EventKind.Adjust:
                shares += e.Shares;
                cost += e.CostDelta;
                break;
            case EventKind.Sell:
                if (shares > 0m)
                {
                    var cut = Math.Min(e.Shares, shares);
                    cost -= (cost / shares) * cut;
                }
                shares -= e.Shares;
                break;
            case EventKind.Dividend:
                break;                            // 现金分红刻意不摊薄成本
        }

        if (shares < 0m) { shares = 0m; cost = 0m; }
        if (cost < 0m) cost = 0m;
        return new State(shares, cost);
    }

    /// <summary>成本价变更的可追溯文案，追加到所有会改成本价的流水 Note 里。</summary>
    public static string Describe(State before, State after, string reason)
        => $"成本价 {before.CostPrice:F4} → {after.CostPrice:F4}（{reason}；" +
           $"股数 {before.Shares:N0} → {after.Shares:N0}，成本总额 {before.TotalCost:N2} → {after.TotalCost:N2}）";
}
