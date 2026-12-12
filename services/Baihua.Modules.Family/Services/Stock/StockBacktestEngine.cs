using Baihua.Contracts.Stock;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 策略回测引擎（纯函数，无 IO）：给定一篮子代码的历史日 K，模拟「窗口起点等权买入后一直持有」
/// 并逐日跑 <see cref="StockPortfolioService.ApplyRules"/>，回答两个问题：
///
/// 1. **规则证据**：每条规则（止损 / 移动止损 / 分批止盈 / 时间止损 / 集中度）在历史上触发过几段，
///    触发段起点后 5 / 20 个交易日平均涨跌是多少、后 20 日下跌占比多少，与「随便哪天」的无条件基准对比。
///    这是「规则到底灵不灵」的直接证据——警示类规则触发后确实更容易跌，才算抓得准。
/// 2. **净值对比**：跟信号机械执行（口径见 Notes）的组合净值 vs 同篮子买入持有，附最大回撤。
///
/// 刻意的设计约束：
/// - 规则判定**完全复用 ApplyRules**（同一套阈值、同一套前提），不在此处重写任何规则条件——
///   两套判定一旦漂移，回测证据就不能代表实盘行为。
/// - 连续触发只算一段（episode），从段起点计前瞻收益：一条持续 10 天的下跌不能灌水成 10 个样本。
/// - 前瞻收益只用触发日之后的数据，无未来函数；S3 估值过热规则（StockValuationDecision）
///   因历史 PE/PB 分位不可得而**不纳入**——用当前分位去判历史就是作弊。
/// - 无条件基准 = 窗口内全部交易日的平均前瞻收益（「随便挑一天」的参照系）。
/// </summary>
public static class StockBacktestEngine
{
    /// <summary>信号 / 成交明细的返回上限，防止极端行情把响应撑爆</summary>
    private const int MaxDetailRows = 200;

    /// <summary>规则统计的输出顺序（与调参面板一致）</summary>
    private static readonly string[] RuleOrder =
        { "stoploss", "trailing", "takeprofit", "timestop", "concentration" };

    /// <summary>规则 key → 中文名（与调参面板的 RuleLabels 同名）</summary>
    private static readonly Dictionary<string, string> RuleLabels = new()
    {
        ["stoploss"] = "止损线",
        ["trailing"] = "移动止损",
        ["takeprofit"] = "分批止盈",
        ["timestop"] = "时间止损",
        ["concentration"] = "集中度"
    };

    /// <summary>
    /// 解析 K 线原始行（东财/腾讯统一的「日期,开盘,收盘,最高,最低,成交量」逗号行），
    /// 只取日期与收盘价并升序排列。与 StockPortfolioService 的复盘解析同一口径。
    /// </summary>
    public static List<(DateTime Date, decimal Close)> ParseCloseRows(IEnumerable<string>? rows)
    {
        var parsed = new List<(DateTime Date, decimal Close)>();
        if (rows != null)
        {
            foreach (var line in rows)
            {
                var parts = line.Split(',');
                if (parts.Length < 3) continue;
                if (DateTime.TryParse(parts[0], out var d) && decimal.TryParse(parts[2], out var close))
                    parsed.Add((d.Date, close));
            }
        }
        parsed.Sort((a, b) => a.Date.CompareTo(b.Date));
        return parsed;
    }

    /// <summary>
    /// 跑回测。klines 里允许包含窗口之外的尾部数据（前瞻收益要用），
    /// 但成交与净值只在 [startDate, endDate] 内计算。
    /// </summary>
    public static StockBacktestResultDto Run(
        IReadOnlyList<string> codes,
        IReadOnlyDictionary<string, List<(DateTime Date, decimal Close)>> klines,
        DateTime startDate,
        DateTime endDate,
        decimal initialCapital,
        StockRuleThresholds thresholds)
    {
        var result = new StockBacktestResultDto
        {
            GeneratedAt = DateTime.Now,
            StartDate = startDate.Date,
            EndDate = endDate.Date,
            InitialCapital = initialCapital,
            Thresholds = thresholds
        };

        startDate = startDate.Date;
        endDate = endDate.Date;
        if (initialCapital <= 0 || codes.Count == 0 || endDate < startDate)
        {
            result.Notes.Add("参数不完整（无代码 / 无本金 / 区间为空），没有跑任何模拟");
            return result;
        }

        // ── 入场：每个代码在窗口内第一根 K 线收盘等权买入（允许碎股——这是规则验证不是成交模拟）。
        //    本金里未参与的份额留在现金里（缺数据的代码不硬塞给别的票）。 ──
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var distinctCodes = codes.Distinct(StringComparer.Ordinal).ToList();
        var alloc = initialCapital / distinctCodes.Count;
        var cash = initialCapital;
        foreach (var code in distinctCodes)
        {
            var bars = klines.GetValueOrDefault(code);
            var entryIdx = bars?.FindIndex(b => b.Date >= startDate && b.Date <= endDate) ?? -1;
            if (bars == null || entryIdx < 0)
            {
                result.Notes.Add($"{code}：区间内没有 K 线数据，未参与回测");
                continue;
            }
            var entryPrice = bars[entryIdx].Close;
            if (entryPrice <= 0)
            {
                result.Notes.Add($"{code}：入场价无效（{entryPrice}），未参与回测");
                continue;
            }
            var shares = alloc / entryPrice;
            entries[code] = new Entry
            {
                Bars = bars,
                EntryIdx = entryIdx,
                EntryDate = bars[entryIdx].Date,
                EntryPrice = entryPrice,
                Shares = shares,
                InitialShares = shares,
                Peak = entryPrice
            };
            cash -= alloc;
        }
        result.Codes = entries.Keys.OrderBy(c => c, StringComparer.Ordinal).ToList();
        if (entries.Count == 0)
        {
            result.Notes.Add("没有可回测的代码（全部缺数据），未跑任何模拟");
            return result;
        }

        // ── 交易日网格：窗口内所有代码的并集，净值与成交都按这个网格走 ──
        var grid = entries.Values
            .SelectMany(e => e.Bars)
            .Select(b => b.Date)
            .Where(d => d >= startDate && d <= endDate)
            .Distinct()
            .OrderBy(d => d)
            .ToList();
        result.TradingDays = grid.Count;
        if (grid.Count == 0)
        {
            result.Notes.Add("窗口内没有交易日，未跑任何模拟");
            return result;
        }

        // 无条件基准：窗口内每根 K 线的 5 / 20 日前瞻收益（含触发日，「随便挑一天」的参照）
        var baseF5 = new List<decimal>();
        var baseF20 = new List<decimal>();
        foreach (var e in entries.Values)
        {
            for (var i = e.EntryIdx; i < e.Bars.Count && e.Bars[i].Date <= endDate; i++)
            {
                if (ForwardReturn(e.Bars, i, 5) is { } f5) baseF5.Add(f5);
                if (ForwardReturn(e.Bars, i, 20) is { } f20) baseF20.Add(f20);
            }
        }
        result.Notes.Add(
            $"机械口径：止损 / 移动止损触发 → 次日收盘清仓；集中度触发 → 次日收盘减到约 {thresholds.ReduceTargetWeight * 100:0.#}% 权重；" +
            "分批止盈 / 时间止损只记信号不交易（实盘是人工复核，不是自动卖出）");
        result.Notes.Add("成交价按信号次日收盘价，未计手续费、滑点与停牌；允许碎股");
        result.Notes.Add("峰值按区间内收盘价序列计算（实盘用快照价口径，移动止损可能比实盘略迟钝）");
        result.Notes.Add("估值过热规则（StockValuationDecision）未纳入回测：历史 PE/PB 分位不可得，用当前分位判历史属于未来函数");
        result.Notes.Add("基准 = 同篮子等权买入持有；所有规则判定与实盘共用 ApplyRules（含阈值前提）");

        // ── 逐日模拟 ──
        var openCount = entries.Count;
        var pending = new List<Order>();
        var dayFired = entries.Keys.ToDictionary(c => c, _ => new HashSet<string>(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var acc = new Dictionary<string, Acc>(StringComparer.Ordinal);
        // 汇总计数独立于明细：明细超过 MaxDetailRows 会被截断，从截断后的列表里数会少算
        var exitCount = 0;
        var tradeCount = 0;

        foreach (var day in grid)
        {
            // 1) 先执行挂在今天的单（昨日信号、今日收盘成交）
            foreach (var o in pending.Where(o => o.ExecDate == day).ToList())
            {
                var e = entries[o.Code];
                var idx = IndexOfBar(e.Bars, day);
                if (idx < 0) continue;
                var price = e.Bars[idx].Close;
                var sell = Math.Min(o.SharesToSell, e.Shares);
                if (sell > 0 && price > 0)
                {
                    e.Shares -= sell;
                    cash += sell * price;
                    if (e.Shares <= 0) { e.Shares = 0; openCount--; }
                    tradeCount++;
                    if (o.Kind == "exit") exitCount++;
                    if (result.Trades.Count < MaxDetailRows)
                    {
                        result.Trades.Add(new StockBacktestTradeDto
                        {
                            Date = day,
                            Code = o.Code,
                            Kind = o.Kind,
                            Shares = sell,
                            Price = price,
                            Proceeds = sell * price,
                            Trigger = o.Trigger
                        });
                    }
                    else result.TradesTruncated = true;
                }
                pending.Remove(o);
            }

            // 2) 组合口径（权重分母 = 全部市值 + 现金，与实盘「录了现金」口径一致）
            var equity = cash;
            foreach (var e in entries.Values)
                equity += e.Shares * PriceAt(e, day);
            if (equity <= 0) continue;

            // 3) 有真实 K 线的代码今天过规则（停牌日不判，避免拿陈旧价触发）
            var orders = new List<(string Code, string Kind, string Trigger, decimal Shares)>();
            foreach (var (code, e) in entries)
            {
                var idx = IndexOfBar(e.Bars, day);
                if (idx < 0 || idx < e.EntryIdx) continue;
                if (e.Shares <= 0) continue;   // 已清仓的持仓不再被规则评估（否则会造出幽灵信号段）
                var price = e.Bars[idx].Close;
                if (price <= 0) continue;
                if (price > e.Peak) e.Peak = price;

                var fired = new List<string>();
                var dto = new StockHoldingDto
                {
                    Code = code,
                    CostPrice = e.EntryPrice,
                    Price = price,
                    Shares = e.Shares,
                    MarketValue = e.Shares * price,
                    Weight = e.Shares * price / equity,
                    OpenDate = e.EntryDate,
                    HasQuote = true
                };
                // cashRecorded 映射「组合里有没有现金」：全仓且不足最小持仓数时，
                // 高权重是结构必然（与实盘「未录现金不判集中度」同一语义）。
                // 注意：这意味着「单票满仓」的回测不会报集中度；要看集中度信号请回测 ≥3 只。
                StockPortfolioService.ApplyRules(dto, openCount, cashRecorded: cash > 0,
                    minTicketValue: 0m, minCommission: 0m, peakPrice: e.Peak,
                    thresholds: thresholds, fired: fired, asOf: day);

                // 信号段统计：今天触发且上一个该代码的交易日没触发 → 段起点
                foreach (var rule in fired)
                {
                    if (dayFired[code].Contains(rule)) continue;
                    var a = Acc.Get(acc, rule);
                    a.Episodes++;
                    var f5 = ForwardReturn(e.Bars, idx, 5);
                    var f20 = ForwardReturn(e.Bars, idx, 20);
                    if (f5 is { } v5) { a.Measured5++; a.Sum5 += v5; }
                    if (f20 is { } v20) { a.Measured20++; a.Sum20 += v20; if (v20 < 0) a.Hit20++; }
                    if (result.Signals.Count < MaxDetailRows)
                    {
                        result.Signals.Add(new StockBacktestSignalDto
                        {
                            Date = day,
                            Code = code,
                            Rule = rule,
                            Price = price,
                            Action = dto.Action,
                            Forward5Pct = f5,
                            Forward20Pct = f20
                        });
                    }
                    else result.SignalsTruncated = true;
                }
                dayFired[code] = fired.ToHashSet(StringComparer.Ordinal);

                // 机械执行口径：清仓优先于减仓（两者同日都触发时按更重的那个走）
                if (fired.Contains("stoploss"))
                    orders.Add((code, "exit", "stoploss", e.Shares));
                else if (fired.Contains("trailing"))
                    orders.Add((code, "exit", "trailing", e.Shares));
                else if (fired.Contains("concentration") && e.Shares > 0)
                {
                    var targetShares = Math.Clamp((equity * thresholds.ReduceTargetWeight) / price, 0m, e.Shares);
                    var sell = e.Shares - targetShares;
                    if (sell > 0) orders.Add((code, "trim", "concentration", sell));
                }
            }

            // 4) 挂单到「该代码下一根 K 线」收盘执行（用次日价，不用信号日价——避免未来函数）
            foreach (var (code, kind, trigger, shares) in orders)
            {
                var e = entries[code];
                var idx = IndexOfBar(e.Bars, day);
                var next = idx + 1;
                if (next >= e.Bars.Count || e.Bars[next].Date > endDate) continue;
                pending.Add(new Order
                {
                    Code = code,
                    ExecDate = e.Bars[next].Date,
                    Kind = kind,
                    Trigger = trigger,
                    SharesToSell = shares
                });
            }

            // 5) 净值点（收盘口径）
            result.Nav.Add(new StockBacktestNavPointDto
            {
                Date = day,
                StrategyNav = cash + entries.Values.Sum(e => e.Shares * PriceAt(e, day)),
                BaselineNav = entries.Values.Sum(e => e.InitialShares * PriceAt(e, day)) + InitialIdle(initialCapital, entries, alloc)
            });
        }

        // ── 汇总 ──
        foreach (var rule in RuleOrder.Concat(acc.Keys.Except(RuleOrder, StringComparer.Ordinal)))
        {
            if (!acc.TryGetValue(rule, out var a)) continue;
            result.Rules.Add(new StockBacktestRuleStatDto
            {
                Rule = rule,
                Label = RuleLabels.GetValueOrDefault(rule, rule),
                Episodes = a.Episodes,
                Measured5 = a.Measured5,
                Measured20 = a.Measured20,
                AvgForward5Pct = a.Measured5 > 0 ? a.Sum5 / a.Measured5 : 0m,
                AvgForward20Pct = a.Measured20 > 0 ? a.Sum20 / a.Measured20 : null,
                HitRate20Pct = a.Measured20 > 0 ? a.Hit20 * 100m / a.Measured20 : 0m
            });
        }
        FillNavSummary(result.Strategy, result.Nav.Select(p => p.StrategyNav).ToList(), initialCapital,
            exitCount, tradeCount);
        FillNavSummary(result.Baseline, result.Nav.Select(p => p.BaselineNav).ToList(), initialCapital, 0, 0);
        result.BaselineAvgForward5Pct = baseF5.Count > 0 ? baseF5.Average() : 0m;
        result.BaselineAvgForward20Pct = baseF20.Count > 0 ? baseF20.Average() : null;
        return result;
    }

    /// <summary>缺数据代码的未用本金（一直留在现金/基准里，不悄悄并进别的票）</summary>
    private static decimal InitialIdle(decimal initialCapital, Dictionary<string, Entry> entries, decimal alloc)
        => Math.Max(0m, initialCapital - alloc * entries.Count);

    private sealed class Entry
    {
        public List<(DateTime Date, decimal Close)> Bars = new();
        public int EntryIdx;
        public DateTime EntryDate;
        public decimal EntryPrice;
        public decimal Shares;
        public decimal InitialShares;   // 基准篮子恒定持有
        public decimal Peak;
    }

    private sealed class Order
    {
        public string Code = "";
        public DateTime ExecDate;
        public string Kind = "";
        public string Trigger = "";
        public decimal SharesToSell;
    }

    private sealed class Acc
    {
        public int Episodes;
        public int Measured5;
        public int Measured20;
        public int Hit20;
        public decimal Sum5;
        public decimal Sum20;

        public static Acc Get(Dictionary<string, Acc> map, string rule)
        {
            if (!map.TryGetValue(rule, out var a))
            {
                a = new Acc();
                map[rule] = a;
            }
            return a;
        }
    }

    /// <summary>该代码在指定日期的可用价格：当日收盘，或最近一根（停牌顺延）；全无则 0</summary>
    private static decimal PriceAt(Entry e, DateTime day)
    {
        if (e.EntryDate > day) return 0m;
        var lo = 0;
        var hi = e.Bars.Count - 1;
        var ans = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (e.Bars[mid].Date <= day) { ans = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return ans >= 0 ? e.Bars[ans].Close : 0m;
    }

    private static int IndexOfBar(List<(DateTime Date, decimal Close)> bars, DateTime day)
    {
        for (var i = 0; i < bars.Count; i++)
            if (bars[i].Date == day) return i;
        return -1;
    }

    /// <summary>信号日（bars[idx]）之后第 n 个交易日的涨跌幅（%）；样本不足返回 null（与实盘复盘同口径）</summary>
    private static decimal? ForwardReturn(List<(DateTime Date, decimal Close)> bars, int idx, int tradingDays)
    {
        var target = idx + tradingDays;
        if (target >= bars.Count) return null;
        if (bars[idx].Close <= 0) return null;
        return (bars[target].Close - bars[idx].Close) / bars[idx].Close * 100m;
    }

    private static void FillNavSummary(StockBacktestNavDto dto, List<decimal> nav, decimal initialCapital,
        int exitCount, int tradeCount)
    {
        if (nav.Count == 0 || initialCapital <= 0) return;
        dto.FinalEquity = nav[^1];
        dto.ReturnPct = (nav[^1] / initialCapital - 1m) * 100m;
        dto.ExitCount = exitCount;
        dto.TradeCount = tradeCount;
        decimal peak = 0m, maxDdPct = 0m;
        foreach (var v in nav)
        {
            if (v > peak) peak = v;
            if (peak > 0)
            {
                var dd = (peak - v) / peak * 100m;
                if (dd > maxDdPct) maxDdPct = dd;
            }
        }
        dto.MaxDrawdownPct = maxDdPct;
    }
}
