namespace Baihua.Contracts.Stock;

/// <summary>风险档位：只由股票目标比例决定，不引入第二个维度</summary>
public enum StockAllocationRisk
{
    /// <summary>股票 &lt; 40%</summary>
    Conservative,

    /// <summary>40%–59%</summary>
    Steady,

    /// <summary>60%–79%</summary>
    Balanced,

    /// <summary>≥ 80%</summary>
    Aggressive
}

/// <summary>算好的一档目标配置（三项比例合计恒为 100）</summary>
public sealed record StockAllocationTargets(
    decimal StockPct,
    decimal BondPct,
    decimal CashPct,
    StockAllocationRisk Risk,
    bool Manual,
    IReadOnlyList<string> Notes);

/// <summary>
/// 投资政策：把「期限 + 能亏多少」换成股 / 债 / 现金的目标比例。
///
/// 全部是纯函数、无 IO、无 AI —— 这是这张单最要紧的性质：
/// 结论必须能被复算，否则「为什么是 6 成股」就成了拍脑袋。
///
/// 口径（两条都要能解释给家里人听）：
/// 1. 期限决定上限：钱越久不用，能承受的波动越大；3 年内要用的钱，股票不超过 3 成。
/// 2. 回撤决定实际值：股票极端按 −40% 估（宽基历史最大回撤约 −70%，但 3–5 年持有更接近 −40%），
///    能忍 20% 的人，股票最多 20/40 = 50%。两个上限取小的那个。
/// </summary>
public static class StockAllocationRules
{
    /// <summary>股票极端回撤的假设值（%）。改这一条会等比改变所有人的股票比例，所以要写在这里而不是散在调用处。</summary>
    public const decimal AssumedStockDrawdownPct = 40m;

    /// <summary>现金下限（%）：再进取也留一成，否则一次急用钱就被迫在低点卖</summary>
    public const decimal CashFloorPct = 10m;

    /// <summary>股票上限（%）：永不满仓</summary>
    public const decimal MaxStockPct = 90m;

    /// <summary>比例按 5% 一档取整，避免出现「股票 47%」这种记不住的数</summary>
    public const decimal Step = 5m;

    /// <summary>未填期限时的假定期限（年）</summary>
    public const decimal DefaultTermYears = 3m;

    /// <summary>偏离容忍带（百分点）：小于这个幅度调仓的手续费比偏离本身更贵</summary>
    public const decimal DefaultTolerancePct = 5m;

    /// <summary>期限对应的股票上限（%）</summary>
    public static decimal TermCapPct(decimal termYears) => termYears switch
    {
        < 3m => 30m,
        < 5m => 60m,
        < 10m => 80m,
        _ => MaxStockPct
    };

    /// <summary>风险档位</summary>
    public static StockAllocationRisk RiskOf(decimal stockPct) => stockPct switch
    {
        < 40m => StockAllocationRisk.Conservative,
        < 60m => StockAllocationRisk.Steady,
        < 80m => StockAllocationRisk.Balanced,
        _ => StockAllocationRisk.Aggressive
    };

    /// <summary>档位的稳定标识（落 JSON / 拼资源键用）</summary>
    public static string RiskKey(StockAllocationRisk risk) => risk switch
    {
        StockAllocationRisk.Conservative => "conservative",
        StockAllocationRisk.Steady => "steady",
        StockAllocationRisk.Balanced => "balanced",
        _ => "aggressive"
    };

    /// <summary>
    /// 按期限与回撤推导目标比例。<c>maxDrawdownPct</c> 传 0 表示「一分不亏」，此时股票为 0。
    /// </summary>
    public static StockAllocationTargets Compute(decimal termYears, decimal maxDrawdownPct)
    {
        var notes = new List<string>();

        var term = termYears;
        if (term <= 0m)
        {
            term = DefaultTermYears;
            notes.Add($"没填投资年限，按 {term:N0} 年推导（年限是这张单里最该先想清楚的一项）");
        }

        var termCap = TermCapPct(term);
        var drawdown = Math.Clamp(maxDrawdownPct, 0m, 100m);
        // 回撤预算 = 能忍的回撤 ÷ 股票极端回撤。忍 20%、极端 40% → 最多一半仓位
        var budget = drawdown / AssumedStockDrawdownPct * 100m;
        var raw = Math.Min(Math.Min(termCap, budget), MaxStockPct);
        // 向下取整到 5%：宁可少配一点，也不要为了凑整把风险顶到上限
        var stock = Math.Floor(raw / Step) * Step;
        if (stock < 0m) stock = 0m;

        var cash = CashFloorPct;
        var bond = 100m - stock - cash;
        if (bond < 0m)
        {
            // 股票顶到 90% 时债券为 0，剩下的都给现金（保持三者和为 100）
            bond = 0m;
            cash = 100m - stock;
        }

        notes.Add($"投资年限 {term:N0} 年 → 股票上限 {termCap:N0}%");
        notes.Add($"可承受回撤 {drawdown:N0}% ÷ 股票极端回撤 {AssumedStockDrawdownPct:N0}% → 股票最多 {budget:N1}%");
        notes.Add($"取两者较小值并向下取整到 {Step:N0}% → 股票 {stock:N0}%");
        notes.Add($"现金保底 {cash:N0}%，其余 {bond:N0}% 配债券（债基 / 国债 / 存款皆可）");

        return new StockAllocationTargets(stock, bond, cash, RiskOf(stock), false, notes);
    }

    /// <summary>
    /// 优先用手动比例（三项齐全且合计 100）；否则按规则推导。
    /// 手动值不合法时**不报错**，而是回落推导并在 Notes 里说明——政策单填一半保存了，
    /// 下次打开看到的是「按规则算的」，比看到一个红色报错更有用。
    /// </summary>
    public static StockAllocationTargets Resolve(
        decimal termYears,
        decimal maxDrawdownPct,
        decimal? stockPct,
        decimal? bondPct,
        decimal? cashPct)
    {
        if (stockPct.HasValue && bondPct.HasValue && cashPct.HasValue)
        {
            var sum = stockPct.Value + bondPct.Value + cashPct.Value;
            var allNonNegative = stockPct.Value >= 0m && bondPct.Value >= 0m && cashPct.Value >= 0m;
            if (allNonNegative && Math.Abs(sum - 100m) <= 0.5m)
            {
                return new StockAllocationTargets(
                    stockPct.Value, bondPct.Value, cashPct.Value,
                    RiskOf(stockPct.Value), true,
                    new[] { "按手动比例（三项合计 100%）" });
            }

            var fallback = Compute(termYears, maxDrawdownPct);
            var why = allNonNegative
                ? $"手动比例合计 {sum:N1}%，不等于 100%，已改按规则推导"
                : "手动比例里有负数，已改按规则推导";
            return fallback with { Notes = fallback.Notes.Append(why).ToList() };
        }

        return Compute(termYears, maxDrawdownPct);
    }

    /// <summary>
    /// 把目标比例和账本实际值比一遍。
    /// 已知边界：债券在账本之外（系统只记股票与现金），所以它的实际值恒为 null、只给目标金额；
    /// 买了债基并录成持仓的人，会被算进「股票」——这是刻意的，宁可高估股票风险，也不假装知道。
    /// </summary>
    /// <param name="targets">目标比例</param>
    /// <param name="stockValue">持仓市值（含债券型持仓，见上）</param>
    /// <param name="cashValue">账本里的现金合计</param>
    /// <param name="tolerancePct">偏离容忍带（百分点）</param>
    public static IReadOnlyList<StockAllocationGapDto> Compare(
        StockAllocationTargets targets,
        decimal stockValue,
        decimal cashValue,
        decimal tolerancePct = DefaultTolerancePct)
    {
        var total = stockValue + cashValue;
        if (total <= 0m) return Array.Empty<StockAllocationGapDto>();

        var tol = Math.Max(0m, tolerancePct);
        var stockActual = stockValue / total * 100m;
        var cashActual = cashValue / total * 100m;

        var gaps = new List<StockAllocationGapDto>(3)
        {
            BuildGap("stock", targets.StockPct, stockActual, total, tol),
            BuildGap("cash", targets.CashPct, cashActual, total, tol),
            new()
            {
                Bucket = "bond",
                TargetPct = targets.BondPct,
                ActualPct = null,
                TargetAmount = total * targets.BondPct / 100m,
                Amount = 0m,
                Action = "self"
            }
        };

        return gaps;
    }

    private static StockAllocationGapDto BuildGap(
        string bucket, decimal targetPct, decimal actualPct, decimal total, decimal tolerancePct)
    {
        var diff = actualPct - targetPct;
        var amount = Math.Abs(diff) / 100m * total;

        var action = diff > tolerancePct ? "over"
            : diff < -tolerancePct ? "under"
            : "hold";

        return new StockAllocationGapDto
        {
            Bucket = bucket,
            TargetPct = targetPct,
            ActualPct = actualPct,
            TargetAmount = total * targetPct / 100m,
            Amount = action == "hold" ? 0m : amount,
            Action = action
        };
    }
}
