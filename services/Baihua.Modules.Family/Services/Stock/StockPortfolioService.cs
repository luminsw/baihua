using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 股票账本服务（P1）：持仓 CRUD + 实时行情合并 + 规则结论。
/// 设计约束：所有结论都由规则算出（不调 LLM），保证可复现、可解释。
/// </summary>
public class StockPortfolioService
{
    private readonly IDbContextFactory<FamilyDbContext> _dbFactory;
    private readonly StockAdvisorService _market;
    private readonly ILogger<StockPortfolioService> _logger;
    private readonly StockFeeSettingsService? _feeSettings;
    private readonly StockValuationService? _valuation;
    private readonly StockBenchmarkService? _benchmark;

    /// <summary>
    /// 阈值覆盖表的固定主键：一套阈值，全家共用。
    ///
    /// 五个可调阈值的<b>默认值</b>不在这里，而在 <see cref="StockRuleThresholds.Default"/>——
    /// 库里只存「用户采纳过的项」，合成也只在那一处做，避免默认值出现两份。
    /// </summary>
    public const int RuleSettingId = 1;

    /// <summary>
    /// 移动止损的触发前提：高点时浮盈至少 10%。
    /// 没赚过的回撤归 S1 管，两条一起报就是同一个下跌被数了两遍。
    /// 刻意不做成可调项：它与回撤比例绑在同一条价格线上，单独调会让两条规则互相打架。
    /// </summary>
    private const decimal TrailingMinPeakGain = 0.10m;

    /// <summary>
    /// 时间止损：持有满两年仍浮亏，说明当初的买入理由值得重新验证（不是「亏够了」）。
    /// 也不可调：快照窗口通常远短于两年，调参表给不出这一档「换掉会怎样」的回放证据。
    /// </summary>
    private const int TimeStopDays = 730;

    /// <summary>
    /// 调参回放用的一个样本（某个快照日、某账户、某代码）。
    ///
    /// 为什么保留绝对的 Price / CostPrice 而不只留 CostRatio：移动止损要判
    /// 「价格 ≤ max(成本 × 0.85, 峰值 × (1−t))」，这是一条绝对价格的比较，
    /// 只有比值反推不出线位。信号模式的样本没有价格与成本，两项都填 0，
    /// 依赖价格的规则（止损线 / 移动止损 / 止盈）会自动跳过这些样本。
    /// </summary>
    private readonly record struct TuningSample(
        DateTime Date, string Account, string Code, decimal Weight,
        decimal? CostRatio, decimal Price, decimal CostPrice,
        string WeightBase, string Quality);

    /// <summary>移动止损调参时向前多找多少天的快照算峰值：窗口第一天也要有个参照高点</summary>
    private const int TuningPeakLookbackDays = 365;

    /// <summary>峰值回放最多读多少行快照明细（超出会截断并在备注里说明）</summary>
    private const int MaxTuningPeakRows = 20000;

    /// <summary>AI 建议复盘最多统计的记录数（防止几十批之后接口变慢）</summary>
    private const int MaxAiReviewRows = 500;

    /// <summary>AI 建议复盘最多拉多少个代码的 K 线：每个代码一次外部请求，40 个约 8 秒</summary>
    private const int MaxAiReviewCodes = 40;

    /// <summary>批次列表最多显示多少批</summary>
    private const int MaxAiReviewBatches = 20;

    /// <summary>
    /// 同时在飞的 K 线请求上限。
    /// 串行时 40 个代码 = 40 个来回（每个 0.3~2s），面板点一次十几秒；
    /// 放开并发则会被外部接口反制——东财直接重置连接、腾讯 WAF 返 501，
    /// 结果从「慢」变成「整批失败」。6 是「明显变快、又没打出限流」的折中。
    /// </summary>
    private const int KlineFetchConcurrency = 6;

    /// <summary>
    /// K 线并发闸门。本服务注册为单例，所以实例闸门即全站闸门：
    /// 多个面板同时展开时，总在飞数仍受控。（若将来改为 Scoped，需改回静态）
    /// </summary>
    private readonly SemaphoreSlim _klineGate = new(KlineFetchConcurrency, KlineFetchConcurrency);

    /// <summary>
    /// 账本写操作的进程内闸门（单实例部署）。
    ///
    /// 为什么必须有：所有写操作都是「读持仓/现金 → 内存里改 → SaveChanges 写绝对值」
    /// （例如 <c>UPDATE StockHoldings SET Shares = 1100</c>，而不是 <c>Shares = Shares + 100</c>），
    /// 且读发生在事务开始之前、不加写锁。并发下多个请求会读到同一个旧值、各自加一次、
    /// 最后一个提交覆盖前面的，形成典型的 lost update —— 实测 20 路并发导入各买 100 股，
    /// 服务 20 次全返回 success，最终持仓只多了 100 股、丢了 19 次的更新。
    ///
    /// 用一把进程内锁把「读-改-写」整体串行，代价是写操作排队（读不受影响）。
    /// 边界：只在单进程内有效；若将来多实例部署，需要改成数据库级的原子增量
    /// （<c>ExecuteUpdate(h => h.Shares + delta)</c>）或乐观并发令牌。
    /// </summary>
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    /// <summary>在写闸门内执行；所有对外写方法都走这里</summary>
    private static async Task<T> RunExclusiveAsync<T>(Func<Task<T>> body, CancellationToken ct)
    {
        await WriteGate.WaitAsync(ct);
        try
        {
            return await body();
        }
        finally
        {
            WriteGate.Release();
        }
    }

    public StockPortfolioService(
        IDbContextFactory<FamilyDbContext> dbFactory,
        StockAdvisorService market,
        ILogger<StockPortfolioService> logger,
        StockFeeSettingsService? feeSettings = null,
        StockValuationService? valuation = null,
        StockBenchmarkService? benchmark = null)
    {
        _dbFactory = dbFactory;
        _market = market;
        _logger = logger;
        // 费率设置是可选依赖：单测直接 new 时走默认「万 2.5 + 最低 5 元」口径
        _feeSettings = feeSettings;
        // 估值取数是可选依赖：单测直接 new 时不注入，S3 估值提醒自动降级为不提醒
        _valuation = valuation;
        // 基准采集是可选依赖：不注入（如单测）时快照照记，只是少一条基准曲线
        _benchmark = benchmark;
    }

    /// <summary>当前生效的费率（未注入设置服务时为默认口径）</summary>
    private StockFeeSettings Fees => _feeSettings?.Get() ?? new StockFeeSettings();

    #region 查询

    /// <summary>持仓组合总览（含实时行情、盈亏、权重、规则提示）</summary>
    public async Task<StockPortfolioResponse> GetPortfolioAsync(CancellationToken ct = default)
    {
        var fees = Fees;
        List<StockHolding> holdings;
        List<StockAccountCash> cashes;
        List<StockCapitalFlow> flows;
        List<StockHoldingPlan> plans;
        StockRuleSetting? ruleRow;
        StockRuleKnobSetting? knobRow;
        List<StockSnapshotHolding> snapshotPrices;
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            holdings = await db.StockHoldings.OrderBy(h => h.Id).ToListAsync(ct);
            cashes = await db.StockAccountCashes.OrderBy(c => c.Id).ToListAsync(ct);
            flows = await db.StockCapitalFlows.OrderBy(f => f.Id).ToListAsync(ct);
            plans = await db.StockHoldingPlans.AsNoTracking().ToListAsync(ct);
            ruleRow = await db.StockRuleSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);
            knobRow = await db.StockRuleKnobSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);
            // 移动止损要「建仓以来系统记录到的最高价」：一张表里每天一条，几十只持仓也就几万行，
            // 比按只拉 K 线便宜得多（后者一次组合查询就是十几次外部请求）
            var since = holdings.Count > 0 ? holdings.Min(h => h.OpenDate).Date : DateTime.Today;
            snapshotPrices = await db.StockSnapshotHoldings.AsNoTracking()
                .Where(s => s.SnapshotDate >= since)
                .ToListAsync(ct);
        }
        var peakByKey = ComputePeakPrices(holdings, snapshotPrices);
        // 阈值可调（调参面板里「采用」过的覆盖项）：库里没改过的项回落到 StockRuleThresholds.Default
        var limits = ToRuleSettings(ruleRow, knobRow).ToThresholds();

        var response = new StockPortfolioResponse { GeneratedAt = DateTime.Now };
        response.Cashes = cashes
            .Where(c => c.Cash > 0)
            .Select(c => new StockCashDto { Account = c.Account, Cash = c.Cash })
            .ToList();
        response.TotalCash = response.Cashes.Sum(c => c.Cash);
        // 有现金记录（哪怕被买成 0）就算「在跟踪现金」：权重分母用总资产、集中度按 40% 判
        response.CashRecorded = cashes.Count > 0;

        // 本金 = 累计净入金；真实收益 = 总资产 − 本金，入金/出金不会被误算成盈利
        response.TotalDeposit = flows.Where(f => f.Type == "deposit").Sum(f => f.Amount);
        response.TotalWithdraw = flows.Where(f => f.Type == "withdraw").Sum(f => f.Amount);
        response.TotalPrincipal = response.TotalDeposit - response.TotalWithdraw;

        if (holdings.Count == 0)
        {
            response.TotalAssets = response.TotalCash;
            response.RealProfit = response.TotalAssets - response.TotalPrincipal;
            response.RealReturnPct = response.TotalPrincipal > 0
                ? response.RealProfit / response.TotalPrincipal * 100m
                : 0m;
            // 不再提前返回：清仓后账户的现金与本金仍要出现在账户汇总里，否则看起来像「这个账户消失了」
        }

        var quotes = new Dictionary<string, StockQuote>(StringComparer.Ordinal);
        try
        {
            if (holdings.Count > 0)
            {
                var list = await _market.FetchQuotesAsync(holdings.Select(h => h.Code), ct);
                foreach (var q in list) quotes[q.Code] = q;
            }
        }
        catch (Exception ex)
        {
            // 行情不可用时仍然展示成本与仓位，不阻断页面
            _logger.LogWarning(ex, "持仓行情拉取失败，降级为成本口径");
        }

        decimal totalCost = 0m, totalMv = 0m;
        var rows = new List<StockHoldingDto>(holdings.Count);
        foreach (var h in holdings)
        {
            var q = quotes.GetValueOrDefault(h.Code);
            var price = q is { HasData: true } ? q.Price : 0m;
            var costValue = h.CostPrice * h.Shares;
            // 无行情时按成本价估算市值：既让组合总览可用，又避免权重分母变小触发 S5 集中度误报
            var mv = price > 0 ? price * h.Shares : costValue;
            totalCost += costValue;
            totalMv += mv;

            rows.Add(new StockHoldingDto
            {
                Id = h.Id,
                Code = h.Code,
                Name = string.IsNullOrWhiteSpace(h.Name) ? (q?.Name ?? h.Code) : h.Name,
                Shares = h.Shares,
                CostPrice = h.CostPrice,
                CostValue = costValue,
                Price = price,
                MarketValue = mv,
                Pnl = mv - costValue,
                DayChangePct = q?.ChangePercent ?? 0m,
                HasQuote = q is { HasData: true },
                OpenDate = h.OpenDate,
                Account = h.Account,
                Note = h.Note
            });
        }

        // 权重按账户算：同一代码分散在多个券商时，各自账户的「市值 + 现金」才是各自的分母，
        // 集中度也在账户内判（一个账户满仓单票，不该因为另一个账户有现金而被稀释成「不超配」）。
        response.TotalAssets = totalMv + response.TotalCash;
        response.PositionRatio = response.TotalAssets > 0 ? totalMv / response.TotalAssets : 0m;
        response.RealProfit = response.TotalAssets - response.TotalPrincipal;
        response.RealReturnPct = response.TotalPrincipal > 0
            ? response.RealProfit / response.TotalPrincipal * 100m
            : 0m;

        var cashByAccount = cashes.ToDictionary(c => c.Account, c => c.Cash);
        // 账户本金 = 该账户视角投入过的钱：外部入金/出金 + 调拨进/出。
        // 调拨两条腿在组合层面相加为 0（TotalPrincipal 只算外部），但账户层面必须算进去，
        // 否则「A 转 4000 给 B」会让 A 显示亏 4000、B 凭空赚 4000。
        var principalByAccount = flows
            .GroupBy(f => f.Account)
            .ToDictionary(g => g.Key, g => AccountNetContribution(g));

        // 账户集合 = 持仓出现的账户 ∪ 记了现金的账户 ∪ 有出入金的账户。
        // 只清仓没清钱的账户如果不列出来，本金和现金就会从总览里「消失」，真实收益也跟着失真。
        var accountKeys = rows.Select(r => r.Account ?? "")
            .Concat(cashByAccount.Keys)
            .Concat(principalByAccount.Keys)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();

        foreach (var key in accountKeys)
        {
            var group = rows.Where(r => (r.Account ?? "") == key).ToList();
            var accountMv = group.Sum(r => r.MarketValue);
            var accountCost = group.Sum(r => r.CostValue);
            var cashRecorded = cashByAccount.ContainsKey(key);
            var accountCash = cashByAccount.GetValueOrDefault(key);
            var accountEquity = accountMv + accountCash;
            var accountPrincipal = principalByAccount.GetValueOrDefault(key);
            var weightBase = cashRecorded && accountEquity > 0 ? accountEquity : accountMv;

            foreach (var r in group)
            {
                r.PnlPct = r.CostValue > 0 && r.HasQuote ? (r.Price - r.CostPrice) / r.CostPrice * 100m : 0m;
                r.Weight = weightBase > 0 ? r.MarketValue / weightBase : 0m;
                ApplyRules(r, group.Count, cashRecorded, fees.MinTicketValue,
                    StockFeeMath.Effective(fees, r.Code).MinCommission,
                    peakByKey.GetValueOrDefault((r.Code, r.Account ?? "")), limits);
                ApplyReduceTarget(r, weightBase, limits);
            }

            response.Accounts.Add(new StockAccountSummaryDto
            {
                Account = key,
                HoldingsCount = group.Count,
                CostValue = accountCost,
                MarketValue = accountMv,
                Cash = accountCash,
                Equity = accountEquity,
                PositionRatio = accountEquity > 0 ? accountMv / accountEquity : 0m,
                Pnl = accountMv - accountCost,
                PnlPct = accountCost > 0 && accountMv > 0 ? (accountMv - accountCost) / accountCost * 100m : 0m,
                CashRecorded = cashRecorded,
                Principal = accountPrincipal,
                RealProfit = accountEquity - accountPrincipal,
                RealReturnPct = accountPrincipal > 0 ? (accountEquity - accountPrincipal) / accountPrincipal * 100m : 0m
            });

            if (group.Count > 0 && cashRecorded && accountEquity > 0 && accountMv / accountEquity > 0.9m)
                response.Warnings.Add($"账户「{(key.Length > 0 ? key : "未指定")}」仓位 {accountMv / accountEquity * 100:0}%，现金仅 {accountCash:N0} 元，几乎没有回撤缓冲");
        }

        // 行序仍按录入顺序（Id），账户汇总单独给出
        response.Holdings.AddRange(rows);

        // 计划持有期：只做「到期提醒」，不改买卖结论——「到期」的意思是该复核，不是该卖。
        // 如果连这个都要自动判卖，等于把「当初的计划」变成了机器替你做的决定。
        if (plans.Count > 0)
        {
            var planMap = plans.ToDictionary(p => (p.Code, p.Account ?? ""), p => p);
            var today = DateTime.Today;
            var dueCount = 0;
            foreach (var r in rows)
            {
                if (!planMap.TryGetValue((r.Code, r.Account ?? ""), out var plan)) continue;

                r.PlanHoldUntil = plan.HoldUntil;
                r.PlanTargetPrice = plan.TargetPrice;
                r.PlanExitNote = string.IsNullOrWhiteSpace(plan.ExitNote) ? null : plan.ExitNote;

                if (plan.HoldUntil.HasValue && plan.HoldUntil.Value.Date <= today)
                {
                    r.PlanDue = true;
                    dueCount++;
                    r.Alerts.Add($"计划持有期已到（{plan.HoldUntil.Value:yyyy-MM-dd}）：按当初的计划复核一遍，继续拿要写出理由");
                    // 止损（review）本来就更高优先级，这里只把 hold 提升到 review
                    if (r.Action == "hold") r.Action = "review";
                }

                if (plan.TargetPrice is > 0m && r.HasQuote && r.Price >= plan.TargetPrice.Value)
                {
                    r.Alerts.Add($"已到目标价 {plan.TargetPrice.Value:F2}（现价 {r.Price:F2}）：按计划处理，别把「止盈」变成「再看看」");
                }
            }

            if (dueCount > 0)
                response.Warnings.Add($"{dueCount} 只标的到了计划持有期：持仓表里名称下面能看到当初写的计划，逐只复核要不要继续拿");
        }

        // 按代码跨账户合并：账户内不超配、合计超配才是最容易被漏掉的仓位风险
        var exposureBase = response.TotalAssets > 0 ? response.TotalAssets : totalMv;
        foreach (var codeGroup in rows.GroupBy(r => r.Code).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var codeMv = codeGroup.Sum(r => r.MarketValue);
            var weight = exposureBase > 0 ? codeMv / exposureBase : 0m;
            var accounts = codeGroup
                .GroupBy(r => r.Account ?? "")
                .Select(g => $"{(g.Key.Length > 0 ? g.Key : "未指定")} {g.Sum(x => x.MarketValue):N0}")
                .ToList();
            // 按账户数（不是持仓行数）统计，同一账户理论上不会有两行同码，但不依赖这个假设
            var accountCount = accounts.Count;

            foreach (var r in codeGroup)
            {
                r.CrossAccountWeight = weight;
                r.AccountCount = accountCount;
            }

            var overweight = weight > limits.MaxSingleWeight;
            var targetMv = overweight ? exposureBase * limits.ReduceTargetWeight : codeMv; // 减到目标权重的总市值目标
            var exposure = new StockCodeExposureDto
            {
                Code = codeGroup.Key,
                Name = codeGroup.First().Name,
                MarketValue = codeMv,
                Weight = weight,
                AccountCount = accountCount,
                Accounts = accounts,
                Overweight = overweight,
                TargetMarketValue = targetMv,
                SuggestSellValue = overweight ? Math.Max(0m, codeMv - targetMv) : 0m
            };
            response.CodeExposures.Add(exposure);

            // 只在「多个账户都持有」时补跨账户提示：单账户的集中度已经由账户内规则报过，重复提示会吵
            if (accountCount > 1 && overweight && (response.CashRecorded || rows.Count >= limits.MinHoldingsForConcentration))
            {
                var sellNeeded = Math.Max(0m, codeMv - targetMv);
                foreach (var r in codeGroup)
                {
                    r.Alerts.Add($"跨账户合计 {weight * 100:0.0}%（{string.Join(" / ", accounts)}），超过单票 {limits.MaxSingleWeight * 100:0}% 上限，按合计口径应减仓约 {sellNeeded:N0} 元");
                    // 止损（review）优先级更高，不被集中度覆盖
                    if (r.Action != "review") r.Action = "reduce";
                }

                // 把合计口径的目标市值按各行市值占比分摊下去，覆盖账户内口径（两者分母不同，合计口径更严）
                DistributeGroupTarget(codeGroup.ToList(), targetMv, limits.ReduceTargetWeight);

                // 股数按整手取整后实际能减多少，敞口建议金额跟着对齐，避免表里金额与逐行建议对不上
                var achievable = codeGroup.Sum(r => r.SuggestSellValue);
                if (achievable > 0)
                {
                    exposure.SuggestSellValue = achievable;
                    exposure.TargetMarketValue = Math.Max(0m, codeMv - achievable);
                }
                response.Warnings.Add($"{codeGroup.Key} 跨 {accountCount} 个账户合计权重 {weight * 100:0.0}%，超过 {limits.MaxSingleWeight * 100:0}%；合计市值 {codeMv:N0} 元，减到 {limits.ReduceTargetWeight * 100:0.#}% 需卖出约 {exposure.SuggestSellValue:N0} 元");
            }
        }

        response.TotalCost = totalCost;
        response.TotalMarketValue = totalMv;
        response.TotalPnl = totalMv - totalCost;
        response.TotalPnlPct = totalCost > 0 && totalMv > 0 ? (totalMv - totalCost) / totalCost * 100m : 0m;

        if (rows.Count > 5)
            response.Warnings.Add($"当前 {rows.Count} 个持仓，超过 5 只时单笔金额容易被 5 元最低佣金摊薄，建议控制在 3–5 只");
        var estimated = rows.Count(r => !r.HasQuote);
        if (estimated > 0)
            response.Warnings.Add($"{estimated} 只标的未取到行情，市值按成本价估算、盈亏记为 0，加权结论仅供参考");
        if (response.TotalPrincipal > 0 && !response.CashRecorded)
            response.Warnings.Add("已记本金但未记录可用现金，真实收益只按持仓市值估算（少了现金部分），结论仅供参考");
        if (response.TotalPrincipal <= 0 && (rows.Count > 0 || response.TotalCash > 0))
            response.Warnings.Add("还没有记录本金（入金），真实收益会等于总资产；记一笔入金后才能看出真赚了多少");

        return response;
    }

    /// <summary>
    /// 记一天快照（默认今天）：把每账户的 市值/现金/总资产/本金/真实收益 落库。
    /// 同一天重复执行按账户覆盖（upsert），所以盘中跑一次、收盘后再跑一次，留下的就是收盘值。
    /// 只记「当天」：用今天的行情去补历史日期会把曲线画错，历史缺口宁缺勿错。
    /// </summary>
    public Task<StockMutationResult> TakeSnapshotAsync(CancellationToken ct = default)
        => RunExclusiveAsync(() => TakeSnapshotCoreAsync(ct), ct);

    private async Task<StockMutationResult> TakeSnapshotCoreAsync(CancellationToken ct)
    {
        var portfolio = await GetPortfolioAsync(ct);
        if (portfolio.Accounts.Count == 0)
            return Fail("还没有任何持仓/现金/出入金记录，本次不写快照");

        // S3 估值过热：拍快照是用户主动动作，允许多一次估值取数（进程内缓存 15 分钟）。
        // 取数失败只影响估值提醒、不阻塞快照本体；信号行当日重记时一并重写
        if (_valuation != null && portfolio.Holdings.Count > 0)
        {
            try
            {
                var valuations = await _valuation.GetAsync(portfolio.Holdings.Select(h => h.Code), ct);
                StockValuationDecision.ApplyOverheatAlerts(portfolio.Holdings, valuations.Items);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "拍快照时估值取数失败，本次规则信号不含 S3 估值提醒");
            }
        }

        var date = DateTime.Today;
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.StockDailySnapshots
            .Where(s => s.SnapshotDate == date)
            .ToListAsync(ct);
        var byAccount = existing.ToDictionary(s => s.Account, s => s);

        foreach (var a in portfolio.Accounts)
        {
            var account = a.Account ?? "";
            var row = byAccount.GetValueOrDefault(account);
            if (row == null)
            {
                row = new StockDailySnapshot { SnapshotDate = date, Account = account, CreatedAt = DateTime.UtcNow };
                db.StockDailySnapshots.Add(row);
            }
            else
            {
                // CreatedAt 在这里当「最近写入时间」用：调度器据此判断「收盘后是否已经重记过」
                row.CreatedAt = DateTime.UtcNow;
            }
            row.HoldingCount = a.HoldingsCount;
            row.CostValue = a.CostValue;
            row.MarketValue = a.MarketValue;
            row.Cash = a.Cash;
            row.Equity = a.Equity;
            row.Principal = a.Principal;
            row.RealProfit = a.RealProfit;
        }

        // 账户被彻底删掉后，当天残留的快照行跟着清掉，避免曲线里挂着一个不存在的账户
        var liveAccounts = portfolio.Accounts.Select(a => a.Account ?? "").ToHashSet(StringComparer.Ordinal);
        var stale = existing.Where(s => !liveAccounts.Contains(s.Account)).ToList();
        if (stale.Count > 0) db.StockDailySnapshots.RemoveRange(stale);

        // 同一天重复记时，信号行整体重写：保留「收盘时的最终结论」，不留盘中半成品
        var oldSignals = await db.StockRuleSignals.Where(s => s.SignalDate == date).ToListAsync(ct);
        if (oldSignals.Count > 0) db.StockRuleSignals.RemoveRange(oldSignals);
        foreach (var h in portfolio.Holdings)
        {
            db.StockRuleSignals.Add(new StockRuleSignal
            {
                SignalDate = date,
                Code = h.Code,
                Name = h.Name,
                Account = h.Account ?? "",
                Weight = h.Weight,
                // 无行情时用成本价占位，事后复盘时能看出「这条信号没有真实价格」
                Price = h.Price > 0 ? h.Price : h.CostPrice,
                Action = h.Action,
                Alert = string.Join("；", h.Alerts),
                CreatedAt = DateTime.UtcNow
            });
        }

        // 持仓明细：同一天整体重写，供事后组合回放（重算权重、试阈值）
        var oldDetails = await db.StockSnapshotHoldings.Where(s => s.SnapshotDate == date).ToListAsync(ct);
        if (oldDetails.Count > 0) db.StockSnapshotHoldings.RemoveRange(oldDetails);
        foreach (var h in portfolio.Holdings)
        {
            db.StockSnapshotHoldings.Add(new StockSnapshotHolding
            {
                SnapshotDate = date,
                Account = h.Account ?? "",
                Code = h.Code,
                Name = h.Name,
                Shares = h.Shares,
                CostPrice = h.CostPrice,
                Price = h.Price > 0 ? h.Price : h.CostPrice,
                MarketValue = h.MarketValue,
                CreatedAt = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync(ct);

        // 基准收盘：与组合快照同时记，才有「同一天、同一口径」的可比性。
        // 失败不影响快照本身——基准是增强项，事后能补录，快照丢了就补不回来了。
        if (_benchmark != null)
        {
            try
            {
                var bench = await _benchmark.CaptureAsync(date, ct);
                foreach (var note in bench.Notes)
                    _logger.LogInformation("基准采集提示（{Date}）：{Note}", date, note);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "基准采集失败（{Date}），快照已正常记录", date);
            }
        }

        return new StockMutationResult
        {
            Success = true,
            Message = $"已记录 {date:yyyy-MM-dd} 快照：{portfolio.Accounts.Count} 个账户，总资产 {portfolio.TotalAssets:N2}，真实收益 {portfolio.RealProfit:N2}"
        };
    }

    /// <summary>
    /// 补录历史某一天的快照（只接受今天之前）。
    /// 与「立即记录快照」的区别：价格用该日收盘价，股数按流水倒推、成本价按流水正推，不依赖今天的行情。
    /// 无法可靠还原的部分不猜：倒推为负的代码跳过并列出，缺 K 线/成本对不上退回近似值并在 Warnings 里显形。
    /// </summary>
    public Task<StockSnapshotBackfillResult> BackfillSnapshotAsync(
        StockSnapshotBackfillRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => BackfillSnapshotCoreAsync(req, ct), ct);

    private async Task<StockSnapshotBackfillResult> BackfillSnapshotCoreAsync(
        StockSnapshotBackfillRequest req, CancellationToken ct)
    {
        var result = new StockSnapshotBackfillResult { Date = req.Date.Date, DryRun = req.DryRun };
        var day = req.Date.Date;
        if (day == default) return BackfillFail(result, "请选择要补的日期（yyyy-MM-dd）");
        if (day > DateTime.Today) return BackfillFail(result, "不能补未来日期的快照");
        if (day == DateTime.Today)
            return BackfillFail(result, "今天请用「立即记录快照」——盘中用实时价，收盘后再记一次即可，不必补录");

        var filterAccount = (req.Account ?? "").Trim();

        List<StockHolding> holdings;
        List<StockAccountCash> cashes;
        List<StockCapitalFlow> flows;
        List<StockTrade> trades;
        List<StockDailySnapshot> existing;
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            holdings = await db.StockHoldings.AsNoTracking().ToListAsync(ct);
            cashes = await db.StockAccountCashes.AsNoTracking().ToListAsync(ct);
            flows = await db.StockCapitalFlows.AsNoTracking().ToListAsync(ct);
            trades = await db.StockTrades.AsNoTracking().OrderBy(t => t.TradeDate).ThenBy(t => t.Id).ToListAsync(ct);
            existing = await db.StockDailySnapshots.AsNoTracking()
                .Where(s => s.SnapshotDate == day).ToListAsync(ct);
        }

        static string Key(string? a, string? c) => (a ?? "") + "\u0001" + (c ?? "");
        static (string Account, string Code) Split(string key)
        {
            var i = key.IndexOf('\u0001');
            return (key[..i], key[(i + 1)..]);
        }

        // 1) 当前股数（按账户 + 代码）
        var sharesNow = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var nameByCode = new Dictionary<string, string>(StringComparer.Ordinal);
        var costNow = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var h in holdings)
        {
            var k = Key(h.Account, h.Code);
            sharesNow[k] = sharesNow.GetValueOrDefault(k) + h.Shares;
            costNow[k] = h.CostPrice;
            if (!string.IsNullOrWhiteSpace(h.Name)) nameByCode[h.Code] = h.Name;
        }

        // 2) 该日之后的流水：股数净变化 + 现金影响（与买入扣款/卖出回款/分红/配股/出入金的实际写入口径一致）
        var deltaAfter = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var cashEffectAfter = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var t in trades.Where(t => t.TradeDate.Date > day))
        {
            var side = (t.Side ?? "").ToLowerInvariant();
            var k = Key(t.Account, t.Code);
            var signed = side switch
            {
                "buy" or "bonus" or "rights" or "adjust" => t.Shares,
                "sell" => -t.Shares,
                _ => 0m
            };
            if (signed != 0) deltaAfter[k] = deltaAfter.GetValueOrDefault(k) + signed;

            var acct = t.Account ?? "";
            var effect = side switch
            {
                "buy" => -(t.Shares * t.Price + t.Fee),
                "sell" => t.Shares * t.Price - t.Fee,
                "dividend" => t.RealizedPnl,
                "rights" => -(t.Shares * t.Price),
                _ => 0m
            };
            if (effect != 0) cashEffectAfter[acct] = cashEffectAfter.GetValueOrDefault(acct) + effect;
        }
        foreach (var f in flows.Where(f => f.FlowDate.Date > day))
        {
            var acct = f.Account ?? "";
            // 调拨的两条腿也影响各自账户现金，倒推时必须算进去
            var effect = (f.Type ?? "").ToLowerInvariant() switch
            {
                "withdraw" or "transfer_out" => -f.Amount,
                "deposit" or "transfer_in" => f.Amount,
                _ => 0m
            };
            cashEffectAfter[acct] = cashEffectAfter.GetValueOrDefault(acct) + effect;
        }

        // 3) 倒推起点股数：当前股数 − 该日之后的净变化。负值说明流水不全（或卖出发生在窗口外却没记录），跳过不猜
        var positions = new List<(string Account, string Code, decimal Shares)>();
        var skipped = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var k in sharesNow.Keys.Union(deltaAfter.Keys, StringComparer.Ordinal))
        {
            var (acct, code) = Split(k);
            var shares = sharesNow.GetValueOrDefault(k) - deltaAfter.GetValueOrDefault(k);
            if (shares < 0) { skipped.Add(code); continue; }
            if (shares == 0) continue;
            if (filterAccount.Length > 0 && acct != filterAccount) continue;
            positions.Add((acct, code, shares));
        }
        result.SkippedCodes = skipped.ToList();

        // 4) 成本价：用该日及之前的流水正推；与倒推股数对不上就退回当前成本价并计数。
        //    这里必须与对账重放走同一个 StockCostLedger.Apply(FromTrade(...))：
        //    旧写法把 adjust 当成「成本总额不变」，而对账把 adjust 当成「带成本增量」，
        //    同一条流水两处算出不同成本价，补完历史快照后回放/调参会拿到错的止损基准。
        var costApprox = 0;
        decimal CostAt(string account, string code, decimal target)
        {
            var state = StockCostLedger.State.Empty;
            foreach (var t in trades.Where(t => (t.Account ?? "") == account && t.Code == code && t.TradeDate.Date <= day))
                state = StockCostLedger.Apply(state, StockCostLedger.FromTrade(t));
            if (state.Shares > 0 && Math.Abs(state.Shares - target) < 0.0001m && state.CostPrice > 0)
                return state.CostPrice;
            costApprox++;
            return costNow.GetValueOrDefault(Key(account, code));
        }

        // 5) 该日收盘价：取 ≤ 该日的最后一根 K 线（缺当日 K 线时退到最近一根，非交易日属正常）
        var codes = positions.Select(p => p.Code).Distinct(StringComparer.Ordinal).Take(20).ToList();
        var span = Math.Clamp((DateTime.Today - day).Days + 10, 30, 730);
        var klines = await LoadKlinesAsync(codes, span, ct);
        var noQuote = 0;
        var offDay = 0;
        decimal PriceAt(string code, decimal fallback)
        {
            if (!klines.TryGetValue(code, out var k) || k.Count == 0) { noQuote++; return fallback; }
            var idx = k.FindLastIndex(x => x.Date <= day);
            if (idx < 0) { noQuote++; return fallback; }
            if (k[idx].Date != day) offDay++;
            return k[idx].Close > 0 ? k[idx].Close : fallback;
        }

        // 6) 按账户汇总：市值 + 现金（倒推）→ 总资产；本金 = 该日及之前的净入金
        var cashNow = cashes.GroupBy(c => c.Account ?? "")
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Cash), StringComparer.Ordinal);
        var principalToDay = flows
            .Where(f => f.FlowDate.Date <= day)
            .GroupBy(f => f.Account ?? "")
            .ToDictionary(g => g.Key, g => AccountNetContribution(g), StringComparer.Ordinal);

        // 账户范围：当天有持仓，或当天之前有过出入金（含调拨）。
        // 只有现金、既没持仓也没流水记录的账户，历史现金无从推断（现金录入没有时间轴），
        // 把当前值代进过去只会造出假曲线——这类账户直接不写，并在 Warnings 里点名。
        var accountKeys = positions.Select(p => p.Account)
            .Union(principalToDay.Keys, StringComparer.Ordinal)
            .Where(a => filterAccount.Length == 0 || a == filterAccount)
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();

        var flowAccounts = flows.Select(f => f.Account ?? "").ToHashSet(StringComparer.Ordinal);
        var cashOnlyAccounts = cashNow.Keys
            .Where(a => (filterAccount.Length == 0 || a == filterAccount)
                        && !accountKeys.Contains(a) && !flowAccounts.Contains(a))
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();

        var details = new List<(string Account, StockSnapshotHolding Row)>();
        foreach (var account in accountKeys)
        {
            var rows = positions.Where(p => p.Account == account).ToList();
            decimal mv = 0m, costValue = 0m;
            foreach (var p in rows)
            {
                var cost = CostAt(account, p.Code, p.Shares);
                var price = PriceAt(p.Code, cost);
                var value = price * p.Shares;
                mv += value;
                costValue += cost * p.Shares;
                details.Add((account, new StockSnapshotHolding
                {
                    SnapshotDate = day,
                    Account = account,
                    Code = p.Code,
                    Name = nameByCode.GetValueOrDefault(p.Code) ?? p.Code,
                    Shares = p.Shares,
                    CostPrice = decimal.Round(cost, 4, MidpointRounding.AwayFromZero),
                    Price = decimal.Round(price, 4, MidpointRounding.AwayFromZero),
                    MarketValue = decimal.Round(value, 2, MidpointRounding.AwayFromZero),
                    CreatedAt = DateTime.UtcNow
                }));
            }

            var cashRecorded = cashNow.ContainsKey(account);
            var cash = cashNow.GetValueOrDefault(account) - cashEffectAfter.GetValueOrDefault(account);
            var equity = mv + cash;
            var principal = principalToDay.GetValueOrDefault(account);
            // 该日还没这个账户的痕迹（无持仓、无现金、无本金）就不写空行
            if (rows.Count == 0 && equity == 0m && principal == 0m) continue;

            result.Rows.Add(new StockSnapshotBackfillRow
            {
                Account = account,
                HoldingsCount = rows.Count,
                CostValue = decimal.Round(costValue, 2, MidpointRounding.AwayFromZero),
                MarketValue = decimal.Round(mv, 2, MidpointRounding.AwayFromZero),
                Cash = decimal.Round(cash, 2, MidpointRounding.AwayFromZero),
                Equity = decimal.Round(equity, 2, MidpointRounding.AwayFromZero),
                Principal = decimal.Round(principal, 2, MidpointRounding.AwayFromZero),
                RealProfit = decimal.Round(equity - principal, 2, MidpointRounding.AwayFromZero),
                CashRecorded = cashRecorded,
                Exists = existing.Any(s => (s.Account ?? "") == account)
            });
        }

        result.TotalMarketValue = result.Rows.Sum(r => r.MarketValue);
        result.TotalCash = result.Rows.Sum(r => r.Cash);
        result.TotalEquity = result.Rows.Sum(r => r.Equity);
        result.TotalPrincipal = result.Rows.Sum(r => r.Principal);

        // 7) 说明降级项：宁可看着丑，也不给一个看不出问题的漂亮数字
        if (skipped.Count > 0)
            result.Warnings.Add($"{skipped.Count} 个代码（{string.Join("、", skipped.Take(10))}）倒推股数为负，当天不计入——多半是成交流水不全或卖出发生在更早但没记录，请先补流水再补录");
        if (cashOnlyAccounts.Count > 0)
            result.Warnings.Add($"{cashOnlyAccounts.Count} 个账户（{string.Join("、", cashOnlyAccounts.Take(10))}）只有现金记录、当天既无持仓也无出入金，现金录入没有时间轴，无法推断该日现金，本次未补录");
        var cashNoFlow = accountKeys.Where(a => cashNow.ContainsKey(a) && !flowAccounts.Contains(a)).ToList();
        if (cashNoFlow.Count > 0)
            result.Warnings.Add($"账户 {string.Join("、", cashNoFlow.Take(10))} 没有出入金记录，历史现金只能沿用当前值，该日总资产是近似值");
        if (costApprox > 0)
            result.Warnings.Add($"{costApprox} 条持仓的成本价无法按流水还原（该日之前缺买入流水或股数对不上），已退回当前成本价，止损线调参请避开这一天");
        if (noQuote > 0)
            result.Warnings.Add($"{noQuote} 条持仓没有该日的 K 线（停牌或接口缺数据），市值按成本价估算，权重会偏保守");
        else if (offDay > 0)
            result.Warnings.Add($"{offDay} 条持仓用的是 {day:yyyy-MM-dd} 之前最近一根 K 线（当天可能不是交易日）");

        if (result.Rows.Count == 0)
            return BackfillFail(result, $"{day:yyyy-MM-dd} 没有可还原的持仓/现金，未写入任何数据");

        if (req.DryRun)
        {
            result.Success = true;
            result.Message = $"预览（未写库）：{day:yyyy-MM-dd} 可补 {result.Rows.Count} 个账户，"
                + $"总资产 {result.TotalEquity:N2}（市值 {result.TotalMarketValue:N2} + 现金 {result.TotalCash:N2}），本金 {result.TotalPrincipal:N2}；"
                + $"其中 {result.Rows.Count(r => r.Exists)} 个账户当天已有快照会被覆盖";
            return result;
        }

        // 8) 落库：聚合快照按（日期, 账户）upsert；持仓明细当天该账户整体重写（与「立即记录快照」保持一致）
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var existingRows = await db.StockDailySnapshots.Where(s => s.SnapshotDate == day).ToListAsync(ct);
            var byAccount = existingRows.GroupBy(s => s.Account ?? "").ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            foreach (var r in result.Rows)
            {
                if (byAccount.TryGetValue(r.Account, out var row))
                {
                    row.HoldingCount = r.HoldingsCount;
                    row.CostValue = r.CostValue;
                    row.MarketValue = r.MarketValue;
                    row.Cash = r.Cash;
                    row.Equity = r.Equity;
                    row.Principal = r.Principal;
                    row.RealProfit = r.RealProfit;
                    row.CreatedAt = DateTime.UtcNow;
                    result.Updated++;
                }
                else
                {
                    db.StockDailySnapshots.Add(new StockDailySnapshot
                    {
                        SnapshotDate = day,
                        Account = r.Account,
                        HoldingCount = r.HoldingsCount,
                        CostValue = r.CostValue,
                        MarketValue = r.MarketValue,
                        Cash = r.Cash,
                        Equity = r.Equity,
                        Principal = r.Principal,
                        RealProfit = r.RealProfit,
                        CreatedAt = DateTime.UtcNow
                    });
                    result.Inserted++;
                }
            }

            var accounts = result.Rows.Select(r => r.Account).ToHashSet(StringComparer.Ordinal);
            var oldDetails = await db.StockSnapshotHoldings
                .Where(s => s.SnapshotDate == day && accounts.Contains(s.Account))
                .ToListAsync(ct);
            if (oldDetails.Count > 0) db.StockSnapshotHoldings.RemoveRange(oldDetails);
            var newDetails = details.Where(d => accounts.Contains(d.Account)).Select(d => d.Row);
            db.StockSnapshotHoldings.AddRange(newDetails);

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        result.Success = true;
        result.Message = $"已补录 {day:yyyy-MM-dd} 快照：{result.Inserted} 个账户新增、{result.Updated} 个覆盖；"
            + $"总资产 {result.TotalEquity:N2}，本金 {result.TotalPrincipal:N2}，真实收益 {result.TotalEquity - result.TotalPrincipal:N2}。"
            + "规则信号不重建（信号是当天按规则当场判断的结果，事后补算会失真）。";
        return result;
    }

    private static StockSnapshotBackfillResult BackfillFail(StockSnapshotBackfillResult r, string message)
    {
        r.Success = false;
        r.Message = message;
        return r;
    }

    /// <summary>当天聚合快照的写入时间（没记过返回 null）；用于判断「是不是收盘后又记过」</summary>
    public async Task<DateTime?> GetSnapshotCreatedAtAsync(DateTime date, CancellationToken ct = default)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var times = await db.StockDailySnapshots
            .Where(s => s.SnapshotDate == date.Date)
            .Select(s => (DateTime?)s.CreatedAt)
            .ToListAsync(ct);
        return times.Count == 0 ? null : times.Min();
    }

    /// <summary>
    /// 持仓相对「最近一次快照明细」是否发生了变化（股数/成本/账户/现金）。
    /// 只读数据库、不拉行情，供调度器高频调用。
    /// </summary>
    public async Task<bool> HasHoldingsChangedAsync(CancellationToken ct = default)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var holdings = await db.StockHoldings.ToListAsync(ct);
        if (holdings.Count == 0) return false;

        var lastDate = await db.StockSnapshotHoldings
            .OrderByDescending(s => s.SnapshotDate)
            .Select(s => (DateTime?)s.SnapshotDate)
            .FirstOrDefaultAsync(ct);
        if (lastDate == null) return true;

        var details = await db.StockSnapshotHoldings
            .Where(s => s.SnapshotDate == lastDate)
            .ToListAsync(ct);
        var snapshotCash = await db.StockDailySnapshots
            .Where(s => s.SnapshotDate == lastDate)
            .Select(s => new { s.Account, s.Cash })
            .ToListAsync(ct);
        var cashByAccount = snapshotCash.ToDictionary(c => c.Account, c => c.Cash, StringComparer.Ordinal);

        // 条数不同直接算变化
        if (holdings.Count != details.Count) return true;

        var detailMap = details.ToDictionary(d => (d.Account, d.Code), d => d);
        foreach (var h in holdings)
        {
            var key = (h.Account ?? "", h.Code);
            var d = detailMap.GetValueOrDefault(key);
            if (d == null) return true;
            if (d.Shares != h.Shares || d.CostPrice != h.CostPrice) return true;
        }

        // 现金变动会改权重，也算变化（未记现金的账户忽略）
        var cashes = await db.StockAccountCashes.ToListAsync(ct);
        foreach (var c in cashes)
        {
            var recorded = cashByAccount.GetValueOrDefault(c.Account);
            if (recorded != c.Cash) return true;
        }
        return false;
    }

    /// <summary>快照序列（按日期升序）：净值曲线与区间收益的数据源</summary>
    public async Task<StockSnapshotSeriesDto> GetSnapshotsAsync(int days = 180, CancellationToken ct = default)
    {
        var since = DateTime.Today.AddDays(-Math.Clamp(days, 1, 3650));
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.StockDailySnapshots
            .Where(s => s.SnapshotDate >= since)
            .OrderBy(s => s.SnapshotDate)
            .ToListAsync(ct);
        // TWR 要剔除出入金，必须把同窗口的现金流一起读出来
        var flows = await db.StockCapitalFlows
            .Where(f => f.FlowDate >= since)
            .ToListAsync(ct);

        var series = new StockSnapshotSeriesDto();
        decimal? prevEquity = null;
        var prevDate = DateTime.MinValue;
        // 相对序列首日的净值指数：与 GetPerformance 的 TWR 同一口径（剔出入金后逐段连乘）
        var twrIndex = 1m;

        foreach (var day in rows.GroupBy(s => s.SnapshotDate).OrderBy(g => g.Key))
        {
            var equity = day.Sum(s => s.Equity);
            var principal = day.Sum(s => s.Principal);
            var realProfit = equity - principal;

            if (prevEquity is > 0m)
            {
                var segFlow = ExternalNetFlow(flows
                    .Where(f => f.FlowDate.Date > prevDate && f.FlowDate.Date <= day.Key));
                var sub = (equity - segFlow) / prevEquity.Value;
                if (sub < 0m) sub = 0m; // 极端脏数据（入金记错/资产归零）时不让净值变负
                twrIndex *= sub;
            }

            series.Points.Add(new StockSnapshotDto
            {
                Date = day.Key,
                MarketValue = day.Sum(s => s.MarketValue),
                Cash = day.Sum(s => s.Cash),
                Equity = equity,
                Principal = principal,
                RealProfit = realProfit,
                RealReturnPct = principal > 0 ? realProfit / principal * 100m : 0m,
                // 相邻两日的资产变动：入金日会跳、出金日会掉，看净值要看下面那一列收益率
                DayChangePct = prevEquity is > 0 ? (equity - prevEquity.Value) / prevEquity.Value * 100m : 0m,
                TwrPct = (twrIndex - 1m) * 100m,
                HoldingCount = day.Sum(s => s.HoldingCount)
            });
            prevEquity = equity;
            prevDate = day.Key;
        }

        if (series.Points.Count > 0)
        {
            series.FirstDate = series.Points[0].Date;
            series.LastDate = series.Points[^1].Date;
            series.Benchmarks = await LoadBenchmarksAsync(series.FirstDate.Value, series.LastDate.Value, ct);
        }
        return series;
    }

    /// <summary>
    /// 取基准曲线并归一化。基准可能比账本晚开始采集，所以每条基准用自己的首个可用日做基点，
    /// 而不是组合序列首日——从更早的日期硬编 0% 会凭空造出一段零波动。
    /// </summary>
    private async Task<List<StockBenchmarkSeriesDto>> LoadBenchmarksAsync(
        DateTime from, DateTime to, CancellationToken ct)
    {
        if (_benchmark == null) return new List<StockBenchmarkSeriesDto>();

        try
        {
            var raw = await _benchmark.GetSeriesAsync(from, to, ct);
            var result = new List<StockBenchmarkSeriesDto>();
            foreach (var s in raw)
            {
                if (s.Points.Count == 0) continue;
                var baseClose = s.Points[0].Close;
                if (baseClose <= 0m) continue;

                result.Add(new StockBenchmarkSeriesDto
                {
                    Code = s.Code,
                    Name = s.Name,
                    BaseDate = s.Points[0].Date,
                    BaseClose = baseClose,
                    Points = s.Points.Select(p => new StockBenchmarkPointDto
                    {
                        Date = p.Date,
                        Close = p.Close,
                        ReturnPct = (p.Close / baseClose - 1m) * 100m
                    }).ToList()
                });
            }
            return result;
        }
        catch (Exception ex)
        {
            // 基准是增强项：取不到就不画基准，绝不连累组合曲线本身
            _logger.LogWarning(ex, "读取基准曲线失败，本次不附基准");
            return new List<StockBenchmarkSeriesDto>();
        }
    }

    /// <summary>删除某一天的快照（记错了/测试数据用；不删历史其它日期）</summary>
    public Task<StockMutationResult> DeleteSnapshotAsync(DateTime date, CancellationToken ct = default)
        => RunExclusiveAsync(() => DeleteSnapshotCoreAsync(date, ct), ct);

    private async Task<StockMutationResult> DeleteSnapshotCoreAsync(DateTime date, CancellationToken ct)
    {
        var day = date.Date;
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.StockDailySnapshots.Where(s => s.SnapshotDate == day).ToListAsync(ct);
        if (rows.Count == 0) return Fail("该日期没有快照");
        db.StockDailySnapshots.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        return new StockMutationResult { Success = true, Message = $"已删除 {day:yyyy-MM-dd} 的 {rows.Count} 条快照" };
    }

    /// <summary>
    /// 区间收益（7/30/90/180 日 + 全部）：用快照算，并剔除区间内的净入金。
    /// 只看「期末 − 期初」会把入金当成盈利，只看累计收益率（收益/本金）又会随本金变化跳变，
    /// 所以这里给的是「区间收益 = 期末 − 期初 − 期间净入金」。
    /// </summary>
    public async Task<StockPerformanceDto> GetPerformanceAsync(CancellationToken ct = default)
    {
        var series = await GetSnapshotsAsync(400, ct);
        var result = new StockPerformanceDto { GeneratedAt = DateTime.Now };
        if (series.Points.Count == 0) return result;

        List<StockCapitalFlow> flows;
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
            flows = await db.StockCapitalFlows.ToListAsync(ct);

        var last = series.Points[^1];
        foreach (var days in new[] { 0, 7, 30, 90, 180 })
        {
            var start = days == 0 ? series.Points[0].Date : last.Date.AddDays(-days);
            var window = series.Points.Where(p => p.Date >= start).ToList();
            if (window.Count == 0) continue;
            // 7 日区间里只有 1 个快照点时，算出来的「0%」是假数据，不如不显示
            if (days > 0 && window.Count < 2) continue;

            var startEquity = window[0].Equity;
            var endEquity = window[^1].Equity;
            // 首个快照是「日终」口径：当日（含）之前的出入金已经落在期初资产里了。
            // 若仍按 >= 把首日入金当成期间净流入，会再扣一次：新账户第一天入金 5 万、资产 4.995 万，
            // 会被算成 profit = −5 万、区间收益 −66.7%。这里改用严格大于，与下面 TWR 分段的
            // 「> prevDate」保持一致，两个口径才不会互相打架。
            var netFlow = ExternalNetFlow(flows
                .Where(f => f.FlowDate.Date > window[0].Date && f.FlowDate.Date <= window[^1].Date));
            var profit = endEquity - startEquity - netFlow;

            // 分母取「期初 + 净入金的一半」：月中入金不该在收益率上按整月算
            var baseline = startEquity + netFlow / 2m;
            var returnPct = baseline > 0 ? profit / baseline * 100m : 0m;

            // 时间加权收益率：把每个快照日之间的入金/出金从资产里剔掉，再逐段连乘。
            // 这样「靠入金把资产做大」不会被算成收益，「入金后亏损」也不会被摊薄成小亏。
            var twrIndex = 1m;
            var prevEquity = window[0].Equity;
            var prevDate = window[0].Date;
            for (var i = 1; i < window.Count; i++)
            {
                var cur = window[i];
                // 落在 (prevDate, cur.Date] 的出入金属于这一段。
                // 必须只算外部出入金（ExternalNetFlow）：账户间调拨是内部搬运，
                // 若按「非 deposit 即流出」手写，transfer_in/transfer_out 两条腿都会被记成 -5000，
                // 一次转账就会让 TWR 凭空多出 7.9%。
                var segFlow = ExternalNetFlow(flows
                    .Where(f => f.FlowDate.Date > prevDate && f.FlowDate.Date <= cur.Date));
                if (prevEquity > 0)
                {
                    var sub = (cur.Equity - segFlow) / prevEquity;
                    if (sub < 0) sub = 0;          // 极端数据（入金记错/资产归零）时不让净值变负
                    twrIndex *= sub;
                }
                prevEquity = cur.Equity;
                prevDate = cur.Date;
            }
            var twrPct = (twrIndex - 1m) * 100m;

            // 最大回撤改在「净值指数」上算：直接用总资产算，入金抬高曲线会让回撤虚高；
            // 而且入金之后的一次下跌，本来就不是策略亏的那么多。
            var indexSeq = new List<decimal> { 1m };
            {
                var run = 1m;
                var pe = window[0].Equity;
                var pd = window[0].Date;
                for (var i = 1; i < window.Count; i++)
                {
                    var cur = window[i];
                    var segFlow = ExternalNetFlow(flows
                        .Where(f => f.FlowDate.Date > pd && f.FlowDate.Date <= cur.Date));
                    if (pe > 0)
                    {
                        var sub = (cur.Equity - segFlow) / pe;
                        if (sub < 0) sub = 0;
                        run *= sub;
                    }
                    indexSeq.Add(run);
                    pe = cur.Equity;
                    pd = cur.Date;
                }
            }
            decimal idxPeak = 0m, maxDd = 0m;
            foreach (var v in indexSeq)
            {
                if (v > idxPeak) idxPeak = v;
                if (idxPeak > 0)
                {
                    var dd = (idxPeak - v) / idxPeak * 100m;
                    if (dd > maxDd) maxDd = dd;
                }
            }

            result.Periods.Add(new StockPerformancePeriodDto
            {
                Days = days,
                StartDate = window[0].Date,
                EndDate = window[^1].Date,
                StartEquity = startEquity,
                EndEquity = endEquity,
                NetFlow = netFlow,
                Profit = profit,
                ReturnPct = returnPct,
                TwrPct = twrPct,
                MaxDrawdownPct = maxDd,
                PointCount = window.Count
            });
        }
        return result;
    }

    /// <summary>
    /// 规则有效性复盘：把历史信号（reduce/review/hold）和之后 5/20 个交易日的真实涨跌对上。
    /// 「reduce 之后平均还涨」说明集中度规则在这个市场上是噪音；「review 之后确实跌」才有说服力。
    /// </summary>
    public async Task<StockRuleReviewDto> GetRuleReviewAsync(int days = 60, CancellationToken ct = default)
    {
        var result = new StockRuleReviewDto { GeneratedAt = DateTime.Now };
        var cutoff = DateTime.Today.AddDays(-Math.Clamp(days, 5, 365));

        const int MaxSignals = 500;
        List<StockRuleSignal> signals;
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
            signals = await db.StockRuleSignals
                .Where(s => s.SignalDate >= cutoff)
                .OrderByDescending(s => s.SignalDate)
                .ThenBy(s => s.Code)
                // 多取 1 条只为判断是否被截断：恰好等于上限时不能误报
                .Take(MaxSignals + 1)
                .ToListAsync(ct);
        result.Truncated = StockSampling.Trim(signals, MaxSignals);
        if (result.Truncated)
            result.Notes.Add($"信号超过 {MaxSignals} 条，只复盘最近 {MaxSignals} 条；更早的未纳入统计");
        if (signals.Count == 0) return result;

        var klines = await LoadKlinesAsync(signals.Select(s => s.Code), days, ct);

        foreach (var s in signals)
        {
            var k = klines.GetValueOrDefault(s.Code);
            result.Items.Add(new StockRuleSignalDto
            {
                Date = s.SignalDate,
                Code = s.Code,
                Name = s.Name,
                Account = s.Account,
                Weight = s.Weight,
                Price = s.Price,
                Action = s.Action,
                Alert = s.Alert,
                Forward5Pct = ForwardReturn(k, s.SignalDate, 5),
                Forward20Pct = ForwardReturn(k, s.SignalDate, 20)
            });
        }

        foreach (var group in result.Items.GroupBy(i => i.Action).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var f5 = group.Where(i => i.Forward5Pct.HasValue).Select(i => i.Forward5Pct!.Value).ToList();
            var f20 = group.Where(i => i.Forward20Pct.HasValue).Select(i => i.Forward20Pct!.Value).ToList();
            result.Summary.Add(new StockRuleReviewSummaryDto
            {
                Action = group.Key,
                Count = group.Count(),
                Measured = f5.Count,
                Measured20 = f20.Count,
                AvgForward5Pct = f5.Count > 0 ? f5.Average() : 0m,
                AvgForward20Pct = f20.Count > 0 ? f20.Average() : 0m
            });
        }
        return result;
    }

    /// <summary>
    /// AI 建议复盘：把历史上的推荐和之后 5/20 个交易日的真实涨跌对上，算「方向命中率」。
    /// buy 之后涨、sell 之后跌才算命中；持平的算没命中（既不涨也不跌不能算猜对）。
    /// 缓存只是 10 分钟内的结果复用，不落库，所以样本只来自真实的模型调用。
    /// </summary>
    public async Task<StockAiReviewDto> GetAiReviewAsync(int days = 90, CancellationToken ct = default)
    {
        var result = new StockAiReviewDto { GeneratedAt = DateTime.Now, Days = Math.Clamp(days, 5, 365) };
        var cutoff = DateTime.Today.AddDays(-result.Days);

        List<StockAiRecommendation> rows;
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
            rows = await db.StockAiRecommendations
                .Where(r => r.GeneratedAt >= cutoff)
                .OrderByDescending(r => r.GeneratedAt)
                .ThenBy(r => r.Rank)
                // 多取 1 条判断是否真的被截断：以前用「取到的条数 >= 上限」，
                // 恰好等于上限时会误报「只统计最近 500 条」，其实一条没丢
                .Take(MaxAiReviewRows + 1)
                .ToListAsync(ct);

        result.Truncated = StockSampling.Trim(rows, MaxAiReviewRows);
        if (result.Truncated)
            result.Notes.Add($"只统计最近 {MaxAiReviewRows} 条建议（更早的样本不在本次窗口内）");
        if (rows.Count == 0)
        {
            result.Notes.Add("还没有 AI 建议记录：先在「分析」卡片跑一次推荐，之后每次真实调用都会自动留样本");
            return result;
        }

        var codes = rows.Select(r => r.Code).Distinct(StringComparer.Ordinal).ToList();
        var klines = await LoadKlinesAsync(codes, result.Days, ct, MaxAiReviewCodes);
        if (codes.Count > MaxAiReviewCodes)
            result.Notes.Add($"共 {codes.Count} 个代码，K 线只取了前 {MaxAiReviewCodes} 个，其余按「无行情」处理");

        foreach (var r in rows)
        {
            var k = klines.GetValueOrDefault(r.Code);
            var f5 = ForwardReturn(k, r.GeneratedAt.Date, 5);
            var f20 = ForwardReturn(k, r.GeneratedAt.Date, 20);
            result.Items.Add(new StockAiRecommendationReviewItemDto
            {
                Date = r.GeneratedAt,
                BatchId = r.BatchId,
                Direction = r.Direction,
                Code = r.Code,
                Name = r.Name,
                Rank = r.Rank,
                Score = r.Score,
                Action = r.Action,
                Reason = r.Reason,
                Forward5Pct = f5,
                Forward20Pct = f20,
                Hit20 = IsDirectionHit(r.Direction, f20)
            });
        }

        foreach (var group in result.Items.GroupBy(i => i.Direction).OrderBy(g => g.Key, StringComparer.Ordinal))
            result.Summary.Add(SummarizeAiReview(group.Key, group));

        var itemsByBatch = result.Items
            .GroupBy(i => i.BatchId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var group in rows.GroupBy(r => r.BatchId, StringComparer.Ordinal)
                     .OrderByDescending(g => g.Max(r => r.GeneratedAt))
                     .Take(MaxAiReviewBatches))
        {
            var first = group.OrderBy(r => r.Rank).First();
            var stat = SummarizeAiReview(first.Direction, itemsByBatch[group.Key]);
            result.Batches.Add(new StockAiReviewBatchDto
            {
                BatchId = group.Key,
                GeneratedAt = first.GeneratedAt,
                Direction = first.Direction,
                ProviderId = first.ProviderId,
                Model = first.Model,
                Strategy = first.Strategy,
                Industry = first.Industry,
                Horizon = first.Horizon,
                Items = stat.Items,
                Measured20 = stat.Measured20,
                AvgForward20Pct = stat.AvgForward20Pct,
                HitRate20 = stat.HitRate20,
                TopCode = first.Code,
                TopName = first.Name
            });
        }

        if (result.Items.All(i => !i.Forward20Pct.HasValue))
            result.Notes.Add("目前没有一条建议走满 20 个交易日，命中率暂时为空（这是「还看不出来」，不是 0%）");
        else if (result.Items.Count(i => !i.Forward20Pct.HasValue) > 0)
            result.Notes.Add($"{result.Items.Count(i => !i.Forward20Pct.HasValue)} 条建议还没走满 20 个交易日（或行情缺失），不计入命中率");

        return result;
    }

    /// <summary>
    /// 一键判断方向对不对：buy 要涨、sell 要跌。没有样本返回 null（与「猜错」区分开）。
    /// public static 便于纯函数单测。
    /// </summary>
    public static bool? IsDirectionHit(string direction, decimal? forwardPct)
    {
        if (forwardPct == null) return null;
        return string.Equals(direction, "sell", StringComparison.OrdinalIgnoreCase)
            ? forwardPct.Value < 0
            : forwardPct.Value > 0;
    }

    /// <summary>按方向/批次汇总：平均涨跌用计数判空（Measured 为 0 时页面显示「—」），命中率没有独立计数才用 null</summary>
    private static StockAiReviewSummaryDto SummarizeAiReview(
        string direction, IEnumerable<StockAiRecommendationReviewItemDto> items)
    {
        var list = items as IList<StockAiRecommendationReviewItemDto> ?? items.ToList();
        var f5 = list.Where(i => i.Forward5Pct.HasValue).Select(i => i.Forward5Pct!.Value).ToList();
        var f20 = list.Where(i => i.Forward20Pct.HasValue).Select(i => i.Forward20Pct!.Value).ToList();
        var hits = list.Count(i => i.Hit20 == true);

        return new StockAiReviewSummaryDto
        {
            Direction = direction,
            Batches = list.Select(i => i.BatchId).Distinct(StringComparer.Ordinal).Count(),
            Items = list.Count,
            Measured5 = f5.Count,
            Measured20 = f20.Count,
            AvgForward5Pct = f5.Count > 0 ? f5.Average() : 0m,
            AvgForward20Pct = f20.Count > 0 ? f20.Average() : 0m,
            HitRate20 = f20.Count > 0 ? (decimal)hits / f20.Count : null
        };
    }

    /// <summary>
    /// 阈值敏感性：拿历史快照时落下的「权重信号」，分别按不同集中度阈值重新判定「会不会触发减仓」，
    /// 再看这些被点名的标的后 5/20 个交易日是涨还是跌。跌的比例越高，说明阈值越有用；
    /// 它不能证明「改阈值一定更好」（样本只有记快照的日子），只用来回答「40% 是不是太松/太紧」。
    /// </summary>
    public async Task<StockRuleTuningDto> GetRuleTuningAsync(
        int days = 180,
        IReadOnlyList<decimal>? thresholds = null,
        int minHoldings = 0,
        CancellationToken ct = default)
    {
        var result = new StockRuleTuningDto
        {
            GeneratedAt = DateTime.Now,
            Days = Math.Clamp(days, 30, 730)
        };

        var cutoff = DateTime.Today.AddDays(-result.Days);
        const int MaxTuningSignals = 1000;
        const int MaxTuningDetails = 3000;
        List<StockRuleSignal> signals;
        StockRuleSetting? ruleRow;
        StockRuleKnobSetting? knobRow;
        List<StockSnapshotHolding> details;
        List<StockSnapshotHolding> peakSnapshots;
        var equities = new Dictionary<(DateTime Date, string Account), decimal>();
        var cashes = new Dictionary<(DateTime Date, string Account), decimal>();
        var peakCutoff = cutoff.AddDays(-TuningPeakLookbackDays);
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            ruleRow = await db.StockRuleSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);
            knobRow = await db.StockRuleKnobSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);
            signals = await db.StockRuleSignals
                .Where(s => s.SignalDate >= cutoff)
                .OrderBy(s => s.SignalDate)
                .Take(MaxTuningSignals + 1)
                .ToListAsync(ct);
            details = await db.StockSnapshotHoldings
                .Where(s => s.SnapshotDate >= cutoff)
                .OrderBy(s => s.SnapshotDate)
                .Take(MaxTuningDetails + 1)
                .ToListAsync(ct);
            // 采样上限必须回显：阈值敏感性只覆盖这批样本，静默截断会让人把局部结论当全量
            var signalsTruncated = StockSampling.Trim(signals, MaxTuningSignals);
            var detailsTruncated = StockSampling.Trim(details, MaxTuningDetails);
            result.Truncated = signalsTruncated || detailsTruncated;
            if (signalsTruncated)
                result.Notes.Add($"信号超过 {MaxTuningSignals} 条，只统计其中 {MaxTuningSignals} 条");
            if (detailsTruncated)
                result.Notes.Add($"快照明细超过 {MaxTuningDetails} 条，只统计其中 {MaxTuningDetails} 条");
            var snaps = await db.StockDailySnapshots
                .Where(s => s.SnapshotDate >= cutoff)
                .ToListAsync(ct);
            foreach (var s in snaps)
            {
                equities[(s.SnapshotDate, s.Account)] = s.Equity;
                cashes[(s.SnapshotDate, s.Account)] = s.Cash;
            }
            // 移动止损的峰值来源：比调参窗口再往前多读一年。
            // 只读窗口内的话，窗口第一天的样本「峰值 = 当天价」，回撤恒为 0、永远不触发，
            // 前半段样本会白丢；往前多读一年就够让第一天也有参照高点。
            // 降序取再排回升序：万一超过行数上限，砍掉的是「最早的那段」，
            // 而不是最近的高点（最近的高点才是当前持仓的移动止损线）。
            peakSnapshots = await db.StockSnapshotHoldings
                .AsNoTracking()
                .Where(s => s.SnapshotDate >= peakCutoff)
                .OrderByDescending(s => s.SnapshotDate)
                .Take(MaxTuningPeakRows + 1)
                .ToListAsync(ct);
            if (peakSnapshots.Count > MaxTuningPeakRows)
            {
                peakSnapshots.RemoveRange(MaxTuningPeakRows, peakSnapshots.Count - MaxTuningPeakRows);
                result.Truncated = true;
                result.Notes.Add($"峰值回放快照超过 {MaxTuningPeakRows} 行，最早的一段没有参与「最高价」累计：移动止损表的点名条数会偏少");
            }
            peakSnapshots.Sort((a, b) => a.SnapshotDate.CompareTo(b.SnapshotDate));
        }

        result.SignalCount = signals.Count;
        result.SnapshotDateCount = details.Select(d => d.SnapshotDate).Distinct().Count();
        if (signals.Count == 0 && details.Count == 0)
        {
            result.Notes.Add("还没有历史信号/快照明细：先让日终快照跑几天（每个交易日 15:10 自动记一次），或手动记几天快照再来调参");
            return result;
        }

        // 生效阈值：调参表的「当前值」必须和持仓页用的是同一套，否则两处数字对不上
        var limits = ToRuleSettings(ruleRow, knobRow).ToThresholds();
        // 权重样本：优先用快照日的逐条持仓明细回放（每天每码一个样本），
        // 早期版本只存了聚合快照，才退回「规则信号」那批样本
        // CostRatio = 快照价 / 摊薄成本，只在明细模式下有值，用于止损线调参
        // Price / CostPrice 保留绝对值：移动止损要跟「max(成本, 峰值) 算出来的线位」比，比值反推不出线
        // Quality = 样本可信度档：调参样本的股数直接取自快照明细（天然可信），所以只由分母口径决定
        var samples = new List<TuningSample>();
        if (details.Count > 0)
        {
            foreach (var group in details.GroupBy(d => (d.SnapshotDate, d.Account)))
            {
                // 分母 = 当天该账户总资产（市值 + 现金）；缺聚合快照时退回「明细市值合计」
                var hasSnap = equities.TryGetValue(group.Key, out var e) && e > 0;
                var snapCash = cashes.GetValueOrDefault(group.Key);
                var equity = hasSnap ? e : group.Sum(d => d.MarketValue);
                if (equity <= 0) continue;
                // 现金为负时仍用含负现金的总资产做分母（不截断），权重可能 >100%，单独标记为上限值
                var weightBase = hasSnap && snapCash < 0m ? StockWeightBase.CashNegative
                    : hasSnap ? StockWeightBase.Snapshot : StockWeightBase.CashMissing;
                var quality = StockSampleQuality.Of(weightBase, sharesVerified: true);
                foreach (var d in group)
                    samples.Add(new TuningSample(d.SnapshotDate, d.Account ?? "", d.Code ?? "",
                        d.MarketValue / equity,
                        d.CostPrice > 0 && d.Price > 0 ? d.Price / d.CostPrice : null,
                        d.Price, d.CostPrice, weightBase, quality));
            }
            result.Source = "holdings";
        }
        else
        {
            // 信号模式只有权重，没有价格与成本价：止损线 / 移动止损 / 止盈三组自动跳过；分母不可考 → 一律 low
            foreach (var s in signals)
                samples.Add(new TuningSample(s.SignalDate, s.Account ?? "", s.Code ?? "", s.Weight,
                    null, 0m, 0m, StockWeightBase.Signal,
                    StockSampleQuality.Of(StockWeightBase.Signal, sharesVerified: false)));
            result.Source = "signals";
        }

        result.SampleCount = samples.Count;
        if (samples.Count == 0)
        {
            result.Notes.Add("快照明细存在但当天总资产为 0，算不出权重；先补录现金或本金");
            return result;
        }

        result.FromDate = samples.Min(s => s.Date);
        result.ToDate = samples.Max(s => s.Date);
        result.CodeCount = samples.Select(s => s.Code).Distinct().Count();

        // 每个「日 × 账户」当天的持仓只数（最小持仓数规则的分组依据）
        var countPerDay = samples.GroupBy(s => (s.Date, s.Account))
            .ToDictionary(g => g.Key, g => g.Select(x => x.Code).Distinct().Count());

        // 请求里指定了最小持仓数，就只用「那天持仓 ≥ 这个数」的快照样本去算集中度/止损结论
        if (minHoldings > 1)
        {
            var enough = countPerDay.Where(kv => kv.Value >= minHoldings).Select(kv => kv.Key).ToHashSet();
            var filtered = samples.Where(s => enough.Contains((s.Date, s.Account))).ToList();
            if (filtered.Count == 0)
            {
                result.Notes.Add($"按「至少 {minHoldings} 只持仓」筛完一条样本都不剩：历史上没有哪天的持仓数达到 {minHoldings} 只，请调小该参数再看");
                result.SampleCount = 0;
                return result;
            }
            result.Notes.Add($"已按「至少 {minHoldings} 只持仓」筛选：样本 {samples.Count} → {filtered.Count} 条（剩下 {enough.Count} 个「日 × 账户」）");
            samples = filtered;
            result.FromDate = samples.Min(s => s.Date);
            result.ToDate = samples.Max(s => s.Date);
            result.CodeCount = samples.Select(s => s.Code).Distinct().Count();
        }
        result.SampleCount = samples.Count;
        result.WeightBaseCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [StockWeightBase.Snapshot] = samples.Count(s => s.WeightBase == StockWeightBase.Snapshot),
            [StockWeightBase.CashMissing] = samples.Count(s => s.WeightBase == StockWeightBase.CashMissing),
            [StockWeightBase.CashNegative] = samples.Count(s => s.WeightBase == StockWeightBase.CashNegative),
            [StockWeightBase.Signal] = samples.Count(s => s.WeightBase == StockWeightBase.Signal)
        };
        result.QualityCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [StockSampleQuality.High] = samples.Count(s => s.Quality == StockSampleQuality.High),
            [StockSampleQuality.Medium] = samples.Count(s => s.Quality == StockSampleQuality.Medium),
            [StockSampleQuality.Low] = samples.Count(s => s.Quality == StockSampleQuality.Low)
        };
        var wbMissing = result.WeightBaseCounts[StockWeightBase.CashMissing];
        var wbNegative = result.WeightBaseCounts[StockWeightBase.CashNegative];
        if (wbMissing + wbNegative > 0)
            result.Notes.Add($"{wbMissing + wbNegative} 条样本权重分母不完整（{wbMissing} 条无现金记录、{wbNegative} 条现金为负）：这些权重是上限值、不代表真实集中度，阈值结论请据此打折；补录现金/本金后再调参更准");
        var qHigh = result.QualityCounts[StockSampleQuality.High];
        var qMedium = result.QualityCounts[StockSampleQuality.Medium];
        var qLow = result.QualityCounts[StockSampleQuality.Low];
        result.Notes.Add($"样本可信度分档：high {qHigh} 条（分母来自快照总资产）、medium {qMedium} 条（分母不完整但仍可用）、low {qLow} 条（现金为负或只有早期信号，权重不可信）；每个候选档都附了「只用 high 样本」的对照列，结论在 high 档上仍成立才算稳");
        if (qHigh == 0)
            result.Notes.Add("high 档一条样本都没有：没有任何一天同时具备「快照总资产做分母」，「只用 high 样本」列会全空；先补录现金/本金并让日终快照跑起来");
        else if (qHigh < 10)
            result.Notes.Add($"high 档只有 {qHigh} 条样本（少于 10 条），「只用 high 样本」列只能当方向参考，不能当结论");

        var klines = await LoadKlinesAsync(samples.Select(s => s.Code).Distinct().Take(20), result.Days, ct);

        // 对给定样本集合统计其后 5/20 日表现
        (int measured, int measured5, decimal f5, decimal f20, decimal down, int shortCount, decimal shortAvg) Measure(IEnumerable<TuningSample> sel)
        {
            var f5s = new List<decimal>();
            var f20s = new List<decimal>();
            var shorts = new List<decimal>();
            foreach (var s in sel)
            {
                var k = klines.GetValueOrDefault(s.Code);
                var a = ForwardReturn(k, s.Date, 5);
                var b = ForwardReturn(k, s.Date, 20);
                if (a.HasValue) f5s.Add(a.Value);
                if (b.HasValue) f20s.Add(b.Value);
                else
                {
                    // 不满 20 个交易日：截断到最新价，单独统计（不与完整 20 日混算）
                    var sh = ForwardReturnShort(k, s.Date, 20, out var used);
                    if (sh.HasValue && used >= 5) shorts.Add(sh.Value);
                }
            }
            return (f20s.Count, f5s.Count,
                f5s.Count > 0 ? f5s.Average() : 0m,
                f20s.Count > 0 ? f20s.Average() : 0m,
                f20s.Count > 0 ? f20s.Count(x => x < 0) / (decimal)f20s.Count : 0m,
                shorts.Count,
                shorts.Count > 0 ? shorts.Average() : 0m);
        }

        var baselineStat = Measure(samples);
        var highSamples = samples.Where(s => s.Quality == StockSampleQuality.High).ToList();
        var highBaselineStat = Measure(highSamples);

        // 候选档统一构造：全样本结果 + 「只用 high 样本」的同结构对照（HighOnly 只嵌一层）。
        // Edge 必须各自对本档基准算：high 档候选减 high 档基准，不能减全样本基准（那是两个样本集的均值之差）。
        StockThresholdCandidateDto BuildCandidate(
            decimal threshold,
            IEnumerable<TuningSample> flaggedSel,
            (int measured, int measured5, decimal f5, decimal f20, decimal down, int shortCount, decimal shortAvg) stat)
        {
            var flagged = flaggedSel as IList<TuningSample> ?? flaggedSel.ToList();
            var highFlagged = flagged.Where(s => s.Quality == StockSampleQuality.High).ToList();
            var highStat = Measure(highFlagged);
            return new StockThresholdCandidateDto
            {
                Threshold = threshold,
                FlaggedCount = flagged.Count,
                Measured = stat.measured,
                Measured5 = stat.measured5,
                AvgForward5Pct = stat.f5,
                AvgForward20Pct = stat.f20,
                DownRate20 = stat.down,
                MeasuredShort = stat.shortCount,
                AvgForward20ShortPct = stat.shortAvg,
                Edge20Pct = baselineStat.measured > 0 && stat.measured > 0 ? stat.f20 - baselineStat.f20 : null,
                HighOnly = new StockThresholdCandidateDto
                {
                    Threshold = threshold,
                    FlaggedCount = highFlagged.Count,
                    Measured = highStat.measured,
                    Measured5 = highStat.measured5,
                    AvgForward5Pct = highStat.f5,
                    AvgForward20Pct = highStat.f20,
                    DownRate20 = highStat.down,
                    MeasuredShort = highStat.shortCount,
                    AvgForward20ShortPct = highStat.shortAvg,
                    Edge20Pct = highBaselineStat.measured > 0 && highStat.measured > 0
                        ? highStat.f20 - highBaselineStat.f20
                        : null,
                    HighOnly = null   // 只嵌一层，避免序列化时无限递归
                }
            };
        }

        var baseline = BuildCandidate(-1m, samples, baselineStat);   // -1 = 全样本基准（不做筛选）

        // ---- 规则 1：集中度上限（权重 > 阈值 = 会被点名减仓）----
        // 当前值无条件并进候选：用户把上限改成 42% 时表里必须有「42%」这一行，
        // 否则标题写着「当前 42%」，表里却只能看到 30~50% 这几档，等于看不到当前设置的效果。
        var concentrationThresholds = ((thresholds ?? (IReadOnlyList<decimal>)new[] { 0.30m, 0.35m, 0.40m, 0.45m, 0.50m })
                .Append(limits.MaxSingleWeight))
            .Select(t => Math.Clamp(t, 0.05m, 0.95m))
            .Distinct()
            .OrderBy(t => t)
            .ToList();
        var concentration = new StockRuleTuningGroupDto
        {
            Rule = "concentration",
            Label = "集中度上限",
            CurrentValue = limits.MaxSingleWeight,
            Baseline = baseline,
            Reading = "超额为负（点名后跑输基准）= 仓位过重的票确实容易掉，阈值有用；为正 = 阈值太紧，把强票也判成了超配"
        };
        foreach (var t in concentrationThresholds)
        {
            var flagged = samples.Where(s => s.Weight > t);
            concentration.Candidates.Add(BuildCandidate(t, flagged, Measure(flagged)));
        }
        result.Groups.Add(concentration);

        // ---- 规则 2：止损线（快照价 ≤ 成本 × 阈值 = 触发复核）----
        var stopLosses = new[] { 0.70m, 0.75m, 0.80m, 0.85m, 0.90m }
            .Append(limits.StopLossRatio).Distinct().OrderBy(t => t).ToList();
        var withCost = samples.Where(s => s.CostRatio.HasValue).ToList();
        if (withCost.Count > 0)
        {
            var stopGroup = new StockRuleTuningGroupDto
            {
                Rule = "stoploss",
                Label = "止损线",
                CurrentValue = limits.StopLossRatio,
                Baseline = baseline,
                Reading = "超额为负（点名后跑输基准）= 这条线确实躲开了下跌；为正 = 线设得太紧，把后来涨回来的票卖在坑里"
            };
            foreach (var t in stopLosses)
            {
                var flagged = withCost.Where(s => s.CostRatio!.Value <= t);
                stopGroup.Candidates.Add(BuildCandidate(t, flagged, Measure(flagged)));
            }
            result.Groups.Add(stopGroup);
        }

        // 移动止损要跟「绝对价格线」比：价格 ≤ max(成本 × 0.85, 峰值 × (1 − t))，
        // 只有 CostRatio 反推不出线位，所以这条规则只统计有价格、有成本的样本
        var priced = samples.Where(s => s.CostPrice > 0 && s.Price > 0).ToList();

        // 截至每个快照日的「系统记录到的最高价」：按 (代码, 账户) 累计前缀最大值。
        // 前缀从 peakCutoff（窗口前推一年）开始累计，所以窗口第一天的样本也有参照高点；
        // 中途清仓再买回会把上一轮的波峰算进来——与持仓页的 ComputePeakPrices 口径一致，
        // 都在文案里说「系统记录到的最高价」而不是「历史最高」。
        var peakAsOf = new Dictionary<(DateTime Date, string Account, string Code), decimal>();
        foreach (var g in peakSnapshots.GroupBy(s => (Code: (s.Code ?? "").Trim(), Account: (s.Account ?? "").Trim())))
        {
            var running = 0m;
            foreach (var s in g)   // peakSnapshots 已按日期升序
            {
                if (s.Price > running) running = s.Price;
                peakAsOf[(s.SnapshotDate.Date, g.Key.Account, g.Key.Code)] = running;
            }
        }

        // ---- 规则 3：移动止损（自峰值回撤 ≥ 阈值，且高点曾浮盈 ≥ 10%）----
        if (priced.Count > 0 && peakAsOf.Count > 0)
        {
            var trailing = new StockRuleTuningGroupDto
            {
                Rule = "trailing",
                Label = "移动止损回撤",
                CurrentValue = limits.TrailingStopRatio,
                Baseline = baseline,
                Reading = "超额为负（点名后跑输基准）= 回撤后确实继续跌，这条线躲对了；为正 = 卖飞，回撤只是上涨中的歇脚"
            };
            foreach (var t in new[] { 0.05m, 0.08m, 0.10m, 0.15m, 0.20m }
                         .Append(limits.TrailingStopRatio).Distinct().OrderBy(x => x))
            {
                var flagged = priced.Where(s =>
                {
                    if (!peakAsOf.TryGetValue((s.Date.Date, s.Account, s.Code), out var peak) || peak <= 0) return false;
                    // 高点没赚过：这个下跌归「止损线」管。两条一起报＝同一个下跌被数两遍
                    if (peak <= s.CostPrice * (1m + TrailingMinPeakGain)) return false;
                    var line = Math.Max(s.CostPrice * limits.StopLossRatio, peak * (1m - t));
                    return s.Price <= line;
                }).ToList();
                trailing.Candidates.Add(BuildCandidate(t, flagged, Measure(flagged)));
            }
            result.Groups.Add(trailing);
            // 候选档 5%~20% 时「峰值 ×(1−t)」恒高于「成本 ×0.85」（因为已要求高点浮盈 ≥10%），
            // 所以成本兜底在这几档里不生效——想更紧只需减小 t，不会被成本线卡住
            result.Notes.Add(
                $"移动止损的峰值口径 = 本地日快照记录到的最高价（从调参窗口往前多找 {TuningPeakLookbackDays} 天累计）；" +
                "导入账本之前的波峰拿不到，所以早期样本的回撤会偏小、点名条数偏少。" +
                $"只在「高点浮盈 ≥ {TrailingMinPeakGain * 100:0}%」时才判，与止损线不重叠（此时峰值线恒高于成本线）");
        }

        // ---- 规则 4：分批止盈线（浮盈 ≥ 阈值）----
        if (priced.Count > 0)
        {
            var takeProfit = new StockRuleTuningGroupDto
            {
                Rule = "takeprofit",
                Label = "分批止盈线",
                CurrentValue = limits.TakeProfitRatio,
                Baseline = baseline,
                Reading = "超额为正（点名后还在涨）= 卖早了；为负 = 到这条线后确实转弱，止盈及时。也要看「点名条数 ÷ 样本数」是否高得离谱"
            };
            foreach (var t in new[] { 0.15m, 0.20m, 0.30m, 0.40m, 0.50m }
                         .Append(limits.TakeProfitRatio).Distinct().OrderBy(x => x))
            {
                var flagged = priced.Where(s => s.Price >= s.CostPrice * (1m + t)).ToList();
                takeProfit.Candidates.Add(BuildCandidate(t, flagged, Measure(flagged)));
            }
            result.Groups.Add(takeProfit);
            // 诚实提示：止盈样本天然是强势股，跑赢基准不等于「卖飞」
            result.Notes.Add(
                "止盈表的读法跟止损表相反：超额为正说明「点名之后还在涨」。但被点名的样本天生是浮盈 30% 以上的强势股，" +
                "强势本来就会延续，所以单看某一档为正不能证明卖飞——要看阈值从 15% 抬到 50% 时超额是变大还是变小：" +
                "抬阈值后超额明显变小，说明「早止盈」错过了后面那段；几乎不变说明这条线只是把已经走完的涨幅记了一笔");
        }

        // ---- 规则 5：最小持仓数（持仓少于 m 只时「占比高」是结构必然，不该判超配）----
        if (result.Source == "holdings" && countPerDay.Count > 0)
        {
            var maxDayCount = countPerDay.Values.Max();
            var minGroup = new StockRuleTuningGroupDto
            {
                Rule = "minholdings",
                Label = "最小持仓数",
                CurrentValue = limits.MinHoldingsForConcentration,
                Baseline = baseline,
                Reading = "这一行只决定「集中度规则从几只起生效」：门槛越高，被判超配的日子越少，不是越严越好"
            };
            // 候选 1..min(4, 历史最大持仓数+1)：保留「当前值」与「门槛=最大+1 永久关闭」两档，
            // 历史最多 2 只时不必给出永远 0 命中的 3/4 档。
            // 当前值必须无条件补进来：历史持仓比门槛还少时（比如只有 1 只、门槛 3），
            // 上面那段范围算不出 3，标题写着「当前 3 只」表里却没有这一行——用户看不到当前设置的效果。
            var candidates = Enumerable.Range(1, Math.Min(4, maxDayCount + 1))
                .Select(m => (decimal)m)
                .Append((decimal)limits.MinHoldingsForConcentration)
                .Distinct()
                .OrderBy(m => m)
                .ToList();
            foreach (var m in candidates)
            {
                var mInt = (int)m;
                var eligible = countPerDay.Where(kv => kv.Value >= mInt).Select(kv => kv.Key).ToHashSet();
                // 同一口径：只有「持仓够多」的日子、且单票权重 > 当前上限 才判超配。
                // 必须用筛选后的 samples（与 baseline 同源）：用未筛选全集会让 Edge20 变成两个不同样本集的均值之差。
                var flagged = samples.Where(s => eligible.Contains((s.Date, s.Account)) && s.Weight > limits.MaxSingleWeight).ToList();
                minGroup.Candidates.Add(BuildCandidate(m, flagged, Measure(flagged)));
            }
            result.Groups.Add(minGroup);
            result.Notes.Add($"最小持仓数只会「少判超配」不会「多判」：持仓 {maxDayCount} 只是历史最大值，门槛设到 {maxDayCount + 1} 就永远不判超配；当前用的 {limits.MinHoldingsForConcentration} 只有在持仓 ≥{limits.MinHoldingsForConcentration} 只的日子才生效");
        }

        result.Settings = ToRuleSettings(ruleRow, knobRow);
        result.Notes.Add(result.Source == "holdings"
            ? $"回放样本 = {result.SampleCount} 条（{result.SnapshotDateCount} 个快照日 × 当日每条持仓）、{result.CodeCount} 个代码，日期 {result.FromDate:yyyy-MM-dd} ~ {result.ToDate:yyyy-MM-dd}；权重按当天该账户「市值 + 现金」重算，止损线按快照价 / 摊薄成本"
            : $"样本 = {result.SampleCount} 条规则信号、{result.CodeCount} 个代码，日期 {result.FromDate:yyyy-MM-dd} ~ {result.ToDate:yyyy-MM-dd}；没有快照明细，只能退回复盘信号（只在拍过快照的日子有样本，且算不出止损线）");
        if (klines.Count == 0)
            result.Notes.Add("本次没取到 K 线（行情接口不可用），只能看「会触发多少条」，涨跌结论为空");
        else if (baselineStat.measured == 0)
            result.Notes.Add(baselineStat.shortCount > 0
                ? $"样本之后不足 20 个交易日：完整 20 日结论为空；另有 {baselineStat.shortCount} 条按最新价截断的短窗均值 {baselineStat.shortAvg:F2}%，只能看方向，不能当 20 日结论"
                : "K 线取到了但样本之后不足 20 个交易日（例如样本太近），20 日结论为空");
        return result;
    }

    /// <summary>
    /// 逐日回放（最小版）：用「当前持仓 − 窗口内的成交流水」倒推出窗口起点的股数，再按每个交易日把成交重演一遍，
    /// 得到「每天都有一份持仓结构与权重」的样本，用来补「只在拍快照的日子才有样本」的稀疏问题。
    /// 诚实边界：现金不可回溯，权重分母优先用当天该账户快照的总资产，没有快照时退回「当天持仓市值」（此时权重是上限值，不含现金）；
    /// 若流水不完整（导入建仓没流水），倒推股数会与快照明细对不上，DriftMismatch 就是这件事的量化。
    /// </summary>
    public async Task<StockTradeReplayDto> GetTradeReplayAsync(
        int days = 120,
        decimal threshold = 0.40m,
        string? windowAnchor = null,
        CancellationToken ct = default)
    {
        var anchorMode = (windowAnchor ?? "auto").Trim().ToLowerInvariant();
        if (anchorMode is not ("auto" or "ledger" or "snapshot")) anchorMode = "auto";
        var result = new StockTradeReplayDto
        {
            GeneratedAt = DateTime.Now,
            Days = Math.Clamp(days, 30, 730),
            // threshold ≤ 0 = 「按当前生效的集中度上限回放」：用户把上限调成 30% 之后，
            // 回放还按 40% 判超配会和持仓页的结论对不上，同一套规则出现两个版本
            Threshold = threshold > 0 ? Math.Clamp(threshold, 0.05m, 0.95m) : 0m,
            WindowAnchor = anchorMode
        };
        var cutoff = DateTime.Today.AddDays(-result.Days);

        List<StockHolding> holdings;
        List<StockTrade> trades;
        List<StockSnapshotHolding> details;
        StockRuleSetting? ruleRow = null;
        var equities = new Dictionary<(DateTime Date, string Account), decimal>();
        var cashes = new Dictionary<(DateTime Date, string Account), decimal>();
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            if (result.Threshold <= 0m)
                ruleRow = await db.StockRuleSettings.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);
            holdings = await db.StockHoldings.AsNoTracking().ToListAsync(ct);
            trades = await db.StockTrades.AsNoTracking()
                .Where(t => t.TradeDate >= cutoff).OrderBy(t => t.TradeDate).ToListAsync(ct);
            details = await db.StockSnapshotHoldings.AsNoTracking()
                .Where(s => s.SnapshotDate >= cutoff).ToListAsync(ct);
            foreach (var s in await db.StockDailySnapshots.AsNoTracking()
                         .Where(s => s.SnapshotDate >= cutoff).ToListAsync(ct))
            {
                equities[(s.SnapshotDate.Date, s.Account ?? "")] = s.Equity;
                cashes[(s.SnapshotDate.Date, s.Account ?? "")] = s.Cash;
            }
        }

        if (result.Threshold <= 0m)
            result.Threshold = ToRuleSettings(ruleRow).ToThresholds().MaxSingleWeight;

        if (holdings.Count == 0)
        {
            result.Notes.Add("还没有持仓，没有可回放的股数");
            return result;
        }

        static string Key(string? a, string? c) => (a ?? "") + "|" + (c ?? "");

        // 成交对股数的增量：buy/bonus/rights/adjust 加，sell 减，dividend 不动股数。
        // 抽成一处：窗口净变化、逐日重演、Drift 对照三处必须用同一套口径，否则又会出现「两个数各算各的」。
        static decimal ShareDelta(string? side, decimal shares) => (side ?? "").ToLowerInvariant() switch
        {
            "buy" or "bonus" or "rights" or "adjust" => shares,
            "sell" => -shares,
            _ => 0m
        };

        // 快照明细里的股数是「当天收盘的真实锚点」，比流水倒推更可信。
        // auto/snapshot 模式用它覆盖当天倒推值；ledger 模式完全忽略（保留旧行为）。
        var snapshotAnchors = details.GroupBy(d => d.SnapshotDate.Date)
            .ToDictionary(g => g.Key,
                g => g.Where(d => d.Shares >= 0)
                    .Select(d => (Key: Key(d.Account, d.Code), Shares: d.Shares))
                    .ToList());

        // 当前股数（按账户 + 代码）
        var sharesNow = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var costByKey = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var nameByCode = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var h in holdings)
        {
            var k = Key(h.Account, h.Code);
            sharesNow[k] = sharesNow.GetValueOrDefault(k) + h.Shares;
            costByKey[k] = h.CostPrice;
            nameByCode[h.Code] = h.Name;
        }

        // 窗口内成交对股数的净变化（buy/bonus/rights/adjust 加，sell 减，dividend 不影响股数）
        var netDelta = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var t in trades)
        {
            var k = Key(t.Account, t.Code);
            var delta = ShareDelta(t.Side, t.Shares);
            if (delta != 0) netDelta[k] = netDelta.GetValueOrDefault(k) + delta;
        }

        // 窗口起点（截止日前一天）的股数 = 当前 − 窗口内净变化
        var shares = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var kv in sharesNow) shares[kv.Key] = kv.Value - netDelta.GetValueOrDefault(kv.Key);
        foreach (var kv in netDelta) if (!shares.ContainsKey(kv.Key)) shares[kv.Key] = -kv.Value;

        // 起点为负 = 窗口内净买入超过当前持仓（有卖出发生在窗口外或没记录），不能拿去回放。
        // 「建仓在窗口外、清仓在窗口内」反推为正，不属于此类。
        var rawUnreliable = shares.Where(kv => kv.Value < 0)
            .Select(kv => kv.Key.Split('|')[1])
            .ToHashSet(StringComparer.Ordinal);
        var snapshotCodes = snapshotAnchors.Values.SelectMany(rows => rows)
            .Select(row => row.Key.Split('|')[1])
            .ToHashSet(StringComparer.Ordinal);
        // 快照锚点能修复的，不再算不可信
        var repaired = anchorMode == "ledger" ? 0 : rawUnreliable.Count(c => snapshotCodes.Contains(c));
        var unreliableCodes = rawUnreliable.Where(c => anchorMode == "ledger" || !snapshotCodes.Contains(c))
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToList();
        result.AnchorUnreliableCodes = unreliableCodes;
        if (unreliableCodes.Count > 0)
            result.Notes.Add($"有 {unreliableCodes.Count} 个代码（{string.Join("、", unreliableCodes.Take(10))}）窗口起点股数反推为负，多半是成交流水不全或买卖跨窗口；这些代码当天不计入回放，请补流水或拉长窗口");
        if (repaired > 0)
            result.Notes.Add($"其中 {repaired} 个代码已用快照明细股数做锚点修正（模式 {anchorMode}）");

        // 交易日历：成交日 ∪ 快照日 ∪ K 线日（≤ 今天）
        var codes = sharesNow.Keys.Select(k => k.Split('|')[1]).Distinct(StringComparer.Ordinal).Take(20).ToList();
        var klines = await LoadKlinesAsync(codes, result.Days + 10, ct);
        var calendar = new SortedSet<DateTime>();
        foreach (var t in trades) calendar.Add(t.TradeDate.Date);
        foreach (var d in details) calendar.Add(d.SnapshotDate.Date);
        foreach (var k in klines.Values)
            foreach (var p in k)
                if (p.Date >= cutoff && p.Date <= DateTime.Today) calendar.Add(p.Date.Date);

        // Drift 对照用的「纯流水倒推」必须走完整日历：下面 snapshot 模式会把展示日历裁成只剩快照日，
        // 若沿用裁剪后的日历，窗口起点到第一个快照日之间的成交就不会被重演，倒推股数停在起点值（常见是 0），
        // 于是流水其实完整也会被报成「全部对不上」。这里先留一份未裁剪的日历。
        var ledgerCalendar = new SortedSet<DateTime>(calendar);

        if (anchorMode == "snapshot")
        {
            calendar.RemoveWhere(d => !snapshotAnchors.ContainsKey(d));
            if (calendar.Count == 0)
            {
                result.Notes.Add("snapshot 模式下窗口内没有快照明细，回放不出任何一天；请补录快照或改用 auto/ledger");
                return result;
            }
        }

        if (calendar.Count == 0)
        {
            result.Notes.Add("窗口内没有成交、快照或 K 线，回放不出任何一天；先让日终快照跑起来或导入成交明细");
            return result;
        }

        result.FromDate = calendar.Min;
        result.ToDate = calendar.Max;

        // 快照日价格/成本（没有 K 线时作为兜底）
        var detailByKey = new Dictionary<(DateTime Date, string Key), StockSnapshotHolding>();
        foreach (var d in details) detailByKey[(d.SnapshotDate.Date, Key(d.Account, d.Code))] = d;

        // 成交按日聚合，便于逐日重演
        var tradesByDay = trades.GroupBy(t => t.TradeDate.Date)
            .ToDictionary(g => g.Key, g => g.ToList());

        // 纯流水倒推的逐日股数（只用于 Drift 对照，与展示日历解耦）：
        // 从窗口起点股数出发，按完整日历把成交重演一遍，记下每个交易日的收盘股数。
        var ledgerAt = new Dictionary<DateTime, Dictionary<string, decimal>>();
        var ledgerRunning = new Dictionary<string, decimal>(shares, StringComparer.Ordinal);
        foreach (var day in ledgerCalendar)
        {
            if (tradesByDay.TryGetValue(day, out var ledgerDayTrades))
            {
                foreach (var t in ledgerDayTrades)
                {
                    var delta = ShareDelta(t.Side, t.Shares);
                    if (delta == 0) continue;
                    var k = Key(t.Account, t.Code);
                    ledgerRunning[k] = ledgerRunning.GetValueOrDefault(k) + delta;
                }
            }
            ledgerAt[day] = new Dictionary<string, decimal>(ledgerRunning, StringComparer.Ordinal);
        }

        // Drift 对照：纯流水倒推的股数 vs 当天快照明细。
        // 提到主循环之前算，样本打档（quality）才能用同一份结论——原来只在循环末尾统计，
        // 样本已经加完了，「这条样本的股数到底有没有被校验过」反而拿不到。
        var verifiedKeys = new HashSet<(DateTime Date, string Key)>();
        var mismatchKeys = new HashSet<(DateTime Date, string Key)>();
        var driftChecked = 0;
        var driftMismatch = 0;
        decimal driftMax = 0m;
        foreach (var d in details)
        {
            var dDay = d.SnapshotDate.Date;
            if (!ledgerAt.TryGetValue(dDay, out var ledgerOfDay)) continue;
            var dk = Key(d.Account, d.Code);
            driftChecked++;
            var diff = Math.Abs(ledgerOfDay.GetValueOrDefault(dk) - d.Shares);
            if (diff > 0)
            {
                driftMismatch++;
                mismatchKeys.Add((dDay, dk));
                if (diff > driftMax) driftMax = diff;
            }
            else
            {
                verifiedKeys.Add((dDay, dk));
            }
        }

        // 窗口锚点反推为负的代码：整天起点股数不可信，样本一律 low
        var unreliableSet = result.AnchorUnreliableCodes.ToHashSet(StringComparer.Ordinal);

        var samples = new List<(DateTime Date, string Code, decimal Weight, string WeightBase, string Quality)>();
        var dayRows = new List<StockReplayDayDto>();

        foreach (var day in calendar)
        {
            // 重演当天成交
            if (tradesByDay.TryGetValue(day, out var dayTrades))
            {
                foreach (var t in dayTrades)
                {
                    var delta = ShareDelta(t.Side, t.Shares);
                    if (delta == 0) continue;
                    var k = Key(t.Account, t.Code);
                    shares[k] = shares.GetValueOrDefault(k) + delta;
                }
            }

            // 快照锚点：当天有快照明细就用明细股数覆盖倒推值，后续日子从锚点继续重演。
            // 这样「流水不全」只影响没有快照的日子，不再污染整段回放。
            if (anchorMode != "ledger" && snapshotAnchors.TryGetValue(day, out var anchors) && anchors.Count > 0)
            {
                foreach (var (key, anchoredShares) in anchors)
                    shares[key] = anchoredShares;
                result.SnapshotAnchorDays++;
            }

            var accountMv = new Dictionary<string, decimal>(StringComparer.Ordinal);
            var codeMvByAccount = new Dictionary<string, decimal>(StringComparer.Ordinal);
            var costRows = new List<(string Account, string Code, decimal Shares, decimal Price, decimal Cost)>();
            foreach (var kv in shares)
            {
                if (kv.Value <= 0) continue;
                var parts = kv.Key.Split('|');
                var account = parts[0];
                var code = parts[1];
                decimal price = 0m;
                if (klines.TryGetValue(code, out var k))
                {
                    // K 线按日期升序存放，取「不晚于当天」的最后一根（当天或之前最近交易日）。
                    // 不能用 FindIndex：升序数组里第一个满足 Date <= day 的永远是最早一根。
                    var idx = k.FindLastIndex(x => x.Date <= day);
                    if (idx >= 0) price = k[idx].Close;
                }
                if (price <= 0 && detailByKey.TryGetValue((day, kv.Key), out var d) && d.Price > 0) price = d.Price;
                if (price <= 0) price = costByKey.GetValueOrDefault(kv.Key);
                if (price <= 0) continue;

                var mv = kv.Value * price;
                accountMv[account] = accountMv.GetValueOrDefault(account) + mv;
                codeMvByAccount[Key(account, code)] = mv;
                var cost = detailByKey.TryGetValue((day, kv.Key), out var dc) && dc.CostPrice > 0
                    ? dc.CostPrice
                    : costByKey.GetValueOrDefault(kv.Key);
                costRows.Add((account, code, kv.Value, price, cost));
            }

            decimal totalMv = 0m;
            foreach (var v in accountMv.Values) totalMv += v;

            string topCode = "";
            decimal topWeight = 0m;
            var baseFromSnapshot = false;
            var dayBases = new List<string>();
            var dayQualities = new List<string>();
            foreach (var row in costRows)
            {
                var hasSnap = equities.TryGetValue((day, row.Account), out var e);
                var snapCash = cashes.GetValueOrDefault((day, row.Account));
                var equity = hasSnap && e > 0 ? e : 0m;
                // 现金为负时 equity = 市值 + 现金 < 市值；仍用它做分母（不截断），权重可能 >100%，单独标记
                var weightBase = hasSnap && snapCash < 0m
                    ? StockWeightBase.CashNegative
                    : equity > 0 ? StockWeightBase.Snapshot : StockWeightBase.CashMissing;
                var baseValue = equity > 0 ? equity : accountMv.GetValueOrDefault(row.Account);
                if (baseValue <= 0) continue;
                var weight = codeMvByAccount[Key(row.Account, row.Code)] / baseValue;
                if (weightBase == StockWeightBase.Snapshot) baseFromSnapshot = true;
                dayBases.Add(weightBase);
                // 可信度：分母口径 × 当天该代码股数与快照明细的关系（对得上=verified、对不上=mismatch、
                // 当天没明细=未校验）；窗口锚点反推为负的代码一律 low。
                var rowKey = Key(row.Account, row.Code);
                var sharesVerified = verifiedKeys.Contains((day, rowKey));
                var sharesMismatch = mismatchKeys.Contains((day, rowKey));
                var quality = StockSampleQuality.Of(weightBase, sharesVerified,
                    anchorReliable: !unreliableSet.Contains(row.Code), sharesMismatch: sharesMismatch);
                dayQualities.Add(quality);
                samples.Add((day, row.Code, weight, weightBase, quality));
                if (weight > topWeight) { topWeight = weight; topCode = row.Code; }
            }

            if (costRows.Count > 0)
            {
                // 一天多账户口径可能不同，取最需要提醒的一档：负现金 > 缺现金 > 快照
                var dayBase = dayBases.Contains(StockWeightBase.CashNegative) ? StockWeightBase.CashNegative
                    : dayBases.Contains(StockWeightBase.CashMissing) ? StockWeightBase.CashMissing
                    : StockWeightBase.Snapshot;
                // 可信度同理取当天最差的一档：low > medium > high
                var dayQuality = dayQualities.Contains(StockSampleQuality.Low) ? StockSampleQuality.Low
                    : dayQualities.Contains(StockSampleQuality.Medium) ? StockSampleQuality.Medium
                    : StockSampleQuality.High;
                dayRows.Add(new StockReplayDayDto
                {
                    Date = day,
                    HoldingsCount = costRows.Count,
                    MarketValue = decimal.Round(totalMv, 2, MidpointRounding.AwayFromZero),
                    WeightBaseFromSnapshot = baseFromSnapshot,
                    WeightBase = dayBase,
                    Quality = dayQuality,
                    TopCode = topCode,
                    TopWeight = decimal.Round(topWeight, 4, MidpointRounding.AwayFromZero)
                });
            }
        }

        result.SampleCount = samples.Count;
        result.CodeCount = samples.Select(s => s.Code).Distinct(StringComparer.Ordinal).Count();
        // 回放天数 = 真正有持仓的天数（没有持仓的日子不产生样本，不该算进样本天数）
        result.DayCount = dayRows.Count;
        result.DriftChecked = driftChecked;
        result.DriftMismatch = driftMismatch;
        result.DriftMaxShares = driftMax;
        result.RecentDays = dayRows.OrderByDescending(d => d.Date).Take(20).ToList();

        // 命中（权重 > 阈值）之后 5/20 个交易日涨还是跌 —— 与阈值调参同一套口径
        var flagged = samples.Where(s => s.Weight > result.Threshold).ToList();
        result.FlaggedCount = flagged.Count;
        var f5s = new List<decimal>();
        var f20s = new List<decimal>();
        foreach (var s in samples)
        {
            var a = ForwardReturn(klines.GetValueOrDefault(s.Code), s.Date, 5);
            var b = ForwardReturn(klines.GetValueOrDefault(s.Code), s.Date, 20);
            if (a.HasValue) f5s.Add(a.Value);
            if (b.HasValue) f20s.Add(b.Value);
        }
        var got5 = new List<decimal>();
        var got20 = new List<decimal>();
        foreach (var s in flagged)
        {
            var a = ForwardReturn(klines.GetValueOrDefault(s.Code), s.Date, 5);
            var b = ForwardReturn(klines.GetValueOrDefault(s.Code), s.Date, 20);
            if (a.HasValue) got5.Add(a.Value);
            if (b.HasValue) got20.Add(b.Value);
        }
        result.Measured20 = got20.Count;
        result.AvgForward5Pct = got5.Count > 0 ? decimal.Round(got5.Average(), 2, MidpointRounding.AwayFromZero) : 0m;
        // 20 日样本缺失时返回 null（显示「—」），不用 0 冒充：0% 会被读成「涨跌幅恰好为 0」
        result.AvgForward20Pct = got20.Count > 0 ? decimal.Round(got20.Average(), 2, MidpointRounding.AwayFromZero) : null;
        result.DownRate20 = got20.Count > 0 ? decimal.Round(got20.Count(x => x < 0) / (decimal)got20.Count, 4, MidpointRounding.AwayFromZero) : 0m;
        result.BaselineAvgForward20Pct = f20s.Count > 0 ? decimal.Round(f20s.Average(), 2, MidpointRounding.AwayFromZero) : null;

        // 不足 20 个交易日的样本：用「窗口内最后一根 K 线」折算一个截断值，单独标记，不和完整 20 日混在一起
        var got20Short = new List<decimal>();
        var shortSumDays = 0;
        foreach (var s in flagged)
        {
            if (ForwardReturn(klines.GetValueOrDefault(s.Code), s.Date, 20).HasValue) continue;
            var b = ForwardReturnShort(klines.GetValueOrDefault(s.Code), s.Date, 20, out var used);
            if (b.HasValue && used >= 5) { got20Short.Add(b.Value); shortSumDays += used; }
        }
        result.Measured20Short = got20Short.Count;
        result.AvgForward20ShortPct = got20Short.Count > 0
            ? decimal.Round(got20Short.Average(), 2, MidpointRounding.AwayFromZero) : 0m;
        result.AvgShortWindowDays = got20Short.Count > 0
            ? decimal.Round(shortSumDays / (decimal)got20Short.Count, 1, MidpointRounding.AwayFromZero) : 0m;

        // 说明：样本从哪来、可信到什么程度
        result.WeightBaseCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [StockWeightBase.Snapshot] = samples.Count(s => s.WeightBase == StockWeightBase.Snapshot),
            [StockWeightBase.CashMissing] = samples.Count(s => s.WeightBase == StockWeightBase.CashMissing),
            [StockWeightBase.CashNegative] = samples.Count(s => s.WeightBase == StockWeightBase.CashNegative)
        };
        result.QualityCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [StockSampleQuality.High] = samples.Count(s => s.Quality == StockSampleQuality.High),
            [StockSampleQuality.Medium] = samples.Count(s => s.Quality == StockSampleQuality.Medium),
            [StockSampleQuality.Low] = samples.Count(s => s.Quality == StockSampleQuality.Low)
        };
        var snapDays = result.WeightBaseCounts[StockWeightBase.Snapshot];
        var missingDays = result.WeightBaseCounts[StockWeightBase.CashMissing];
        var negativeDays = result.WeightBaseCounts[StockWeightBase.CashNegative];
        var qHigh = result.QualityCounts[StockSampleQuality.High];
        var qMedium = result.QualityCounts[StockSampleQuality.Medium];
        var qLow = result.QualityCounts[StockSampleQuality.Low];
        var over100 = samples.Count(s => s.Weight > 1m);

        // high 档结论：只在「快照分母 + 股数校验过」的样本上重算一遍，回答「结论在干净样本上还成立吗」
        var highSamples = samples.Where(s => s.Quality == StockSampleQuality.High).ToList();
        var highFlagged = highSamples.Where(s => s.Weight > result.Threshold).ToList();
        var highGot20 = new List<decimal>();
        foreach (var s in highFlagged)
        {
            var b = ForwardReturn(klines.GetValueOrDefault(s.Code), s.Date, 20);
            if (b.HasValue) highGot20.Add(b.Value);
        }
        var highBase20 = new List<decimal>();
        foreach (var s in highSamples)
        {
            var b = ForwardReturn(klines.GetValueOrDefault(s.Code), s.Date, 20);
            if (b.HasValue) highBase20.Add(b.Value);
        }
        result.HighSampleCount = highSamples.Count;
        result.HighFlaggedCount = highFlagged.Count;
        result.HighMeasured20 = highGot20.Count;
        result.HighAvgForward20Pct = highGot20.Count > 0
            ? decimal.Round(highGot20.Average(), 2, MidpointRounding.AwayFromZero) : null;
        result.HighBaselineAvgForward20Pct = highBase20.Count > 0
            ? decimal.Round(highBase20.Average(), 2, MidpointRounding.AwayFromZero) : null;
        result.HighDownRate20 = highGot20.Count > 0
            ? decimal.Round(highGot20.Count(x => x < 0) / (decimal)highGot20.Count, 4, MidpointRounding.AwayFromZero) : 0m;

        result.Notes.Add($"逐日回放 {result.DayCount} 个有持仓的交易日（窗口 {result.FromDate:yyyy-MM-dd} ~ {result.ToDate:yyyy-MM-dd}），{result.SampleCount} 条「日 × 账户 × 代码」样本、{result.CodeCount} 个代码；其中 {snapDays} 条用当天快照总资产做分母（snapshot），{missingDays} 条无现金记录只用市值（cashMissing，权重偏高），{negativeDays} 条现金为负（cashNegative，权重是上限值）");
        result.Notes.Add($"样本可信度分档：high {qHigh} 条（快照分母 + 股数被快照明细校验过）、medium {qMedium} 条（分母或股数有一项不完整）、low {qLow} 条（现金为负、股数对不上或锚点不可信）；结论只在 high 档上仍成立才算稳");
        if (qHigh == 0)
            result.Notes.Add("high 档一条样本都没有：没有任何一天同时具备「快照总资产做分母 + 股数与快照明细对得上」，high 档结论为空；先补录现金并让日终快照跑起来");
        else if (result.HighMeasured20 == 0)
            result.Notes.Add($"high 档有 {qHigh} 条样本、{result.HighFlaggedCount} 条被点名，但没一条走满 20 个交易日，high 档 20 日结论为空");
        else if (result.AvgForward20Pct.HasValue
                 && Math.Sign(result.HighAvgForward20Pct!.Value) != Math.Sign(result.AvgForward20Pct.Value))
            result.Notes.Add($"⚠️ 全样本结论（{result.AvgForward20Pct:F2}%）与 high 档结论（{result.HighAvgForward20Pct:F2}%）方向相反：全样本结论是被脏样本带出来的，请以 high 档为准");
        if (missingDays + negativeDays > 0)
            result.Notes.Add($"有 {missingDays + negativeDays} 条样本的分母口径不完整（缺现金或现金为负），它们的权重是上限值，不代表真实集中度；集中度调参结论请据此打折");
        if (over100 > 0)
            result.Notes.Add($"{over100} 条样本权重超过 100%：那天账户现金为负（买入金额超过可用现金），这类权重不代表真实集中度，未按 100% 截断以便看出异常");
        if (klines.Count == 0)
            result.Notes.Add("没取到 K 线：价格退回快照价 / 当前成本价，涨跌结论为空，只可用于看结构变化");
        else if (result.Measured20 == 0)
            result.Notes.Add(result.Measured20Short > 0
                ? $"窗口末尾不足 20 个交易日：完整 20 日结论为空；另给了 {result.Measured20Short} 条「截断到最新价」的短窗均值 {result.AvgForward20ShortPct:F2}%（平均只走了 {result.AvgShortWindowDays:F1} 个交易日），只能当方向参考，不等于 20 日结果"
                : "K 线取到但窗口末尾不足 20 个交易日，20 日结论为空");
        if (driftMismatch > 0)
            result.Notes.Add($"倒推股数与快照明细有 {driftMismatch}/{driftChecked} 天对不上（最大差 {driftMax:N0} 股）：说明窗口内有持仓没有对应的成交流水（导入建仓或手工录），这些日子的回放股数不可信");
        else if (driftChecked > 0)
            result.Notes.Add($"倒推股数与 {driftChecked} 条快照明细全部对得上，回放的持仓结构可信");
        else
            result.Notes.Add("窗口内没有快照明细，无法校验倒推股数；可信度只能靠后续快照累积");
        return result;
    }

    #region 交易计划（买入侧：价位 + 仓位 + 止损）

    /// <summary>
    /// 单票新建仓上限（占总资产 %）。
    /// 比 40% 的减仓线低得多——那是「已经拿着能忍多少」，不是「新开仓能买多少」。
    /// </summary>
    private const decimal MaxNewPositionPct = 10m;

    /// <summary>入场区间：低于现价 0.5 个 ATR 算回踩，高于 0.3 个 ATR 就不追</summary>
    private const decimal EntryPullbackAtr = 0.5m;
    private const decimal EntryChaseAtr = 0.3m;

    /// <summary>止损 = 现价 − 2×ATR（与近 20 日最低价取更近者）</summary>
    private const decimal StopAtrMultiple = 2m;
    private const int StopLowLookback = 20;

    /// <summary>止损幅度夹在 −4% ~ −12%：太窄会被日内噪声打掉，太宽一笔亏太多</summary>
    private const decimal StopMinPct = 4m;
    private const decimal StopMaxPct = 12m;

    /// <summary>目标位按 2 倍风险算（机械口径，不是估值）</summary>
    private const decimal RewardRiskMultiple = 2m;

    private const int AtrPeriod = 14;

    /// <summary>少于这么多根日 K 就不给止损：ATR(14) + 20 日低点至少要 20 根，留点余量</summary>
    private const int MinBarsForPlan = 25;

    /// <summary>一次最多算多少只：每只一次外部 K 线请求</summary>
    private const int MaxPlanCodes = 10;

    /// <summary>
    /// 买入交易计划：把「买哪只」补成「什么价买、买多少、跌到哪止损」。
    ///
    /// 与 AI 推荐的区别：这里不判断好坏，只做仓位算术。
    /// 输入是总资产、可用现金、该代码已持有市值、日 K 波动率与费率，输出全可复算。
    /// 刻意不复用 <see cref="GetPortfolioAsync"/>：那条路径要拉全量持仓行情并算规则信号，
    /// 而这里只需要「总资产」和「每个代码已有多少市值」，行情取不到时按成本价估值即可。
    /// </summary>
    /// <param name="codes">要出计划的代码（最多 10 只，多给的截断）</param>
    /// <param name="maxPositionPct">单票上限（占 %，如 10 表示 10%）；≤0 或 &gt;100 时用默认 10%</param>
    /// <param name="ct">取消令牌</param>
    public async Task<StockTradePlanResponse> GetTradePlansAsync(
        IEnumerable<string>? codes, decimal maxPositionPct = 0m, CancellationToken ct = default)
    {
        var result = new StockTradePlanResponse { GeneratedAt = DateTime.Now };

        var capPct = maxPositionPct is > 0m and <= 100m ? maxPositionPct : MaxNewPositionPct;
        result.MaxPositionPct = capPct;

        var want = (codes ?? Enumerable.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(MaxPlanCodes)
            .ToList();
        if (want.Count == 0)
        {
            result.Notes.Add("没有给股票代码，无法生成计划");
            return result;
        }

        List<StockHolding> holdings;
        List<StockAccountCash> cashes;
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            holdings = await db.StockHoldings.AsNoTracking().ToListAsync(ct);
            cashes = await db.StockAccountCashes.AsNoTracking().ToListAsync(ct);
        }

        result.AvailableCash = cashes.Sum(c => c.Cash);
        result.CashRecorded = cashes.Count > 0;
        if (result.AvailableCash < 0)
            result.Notes.Add($"现金合计是负数（{result.AvailableCash:N2}），预算按 0 处理：先补现金记录，否则会把超支当成可用额度");

        // 行情只用来定「参考价」和「组合市值」；取不到就退回收盘价 / 成本价，不阻断计划
        var quotes = new Dictionary<string, StockQuote>(StringComparer.Ordinal);
        if (_market != null)
        {
            try
            {
                foreach (var q in await _market.FetchQuotesAsync(holdings.Select(h => h.Code).Concat(want), ct))
                    if (!string.IsNullOrWhiteSpace(q.Code)) quotes[q.Code] = q;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "交易计划取实时行情失败，退回收盘价/成本价");
            }
        }
        if (quotes.Count == 0)
            result.Notes.Add("没取到实时行情：参考价用最后一根日 K 的收盘价，组合市值按成本价估算（总资产可能偏低，股数会保守些）");

        decimal Mv(StockHolding h)
        {
            var px = quotes.TryGetValue(h.Code, out var q) && q.Price > 0 ? q.Price : h.CostPrice;
            return h.Shares * px;
        }

        var totalMv = holdings.Sum(Mv);
        result.TotalAssets = totalMv + Math.Max(0m, result.AvailableCash);
        if (result.TotalAssets <= 0)
            result.Notes.Add("组合没有资产（既无持仓也无现金）：价位照给，股数只能是 0，先录持仓或现金");

        var heldMv = holdings
            .GroupBy(h => h.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(Mv), StringComparer.Ordinal);
        var heldName = holdings
            .GroupBy(h => h.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal);

        var bars = await LoadBarsAsync(want, 90, ct);
        var fees = Fees;

        foreach (var code in want)
        {
            var plan = new StockTradePlanDto { Code = code };
            if (heldName.TryGetValue(code, out var known)) plan.Name = known;

            var hasQuote = quotes.TryGetValue(code, out var quote) && quote.Price > 0;
            plan.HasQuote = hasQuote;
            if (hasQuote && !string.IsNullOrWhiteSpace(quote!.Name)) plan.Name = quote.Name;

            bars.TryGetValue(code, out var k);
            var price = hasQuote ? quote!.Price : k is { Count: > 0 } ? k[^1].Close : 0m;
            plan.Price = price;
            plan.PriceDate = hasQuote ? DateTime.Today : k is { Count: > 0 } ? k[^1].Date : default;

            if (price <= 0)
            {
                plan.Notes.Add("没有参考价：实时行情与日 K 都没取到，无法给价位");
                result.Plans.Add(plan);
                continue;
            }

            if (k == null || k.Count < MinBarsForPlan)
            {
                plan.Notes.Add($"日 K 只有 {k?.Count ?? 0} 根（少于 {MinBarsForPlan} 根）：算不出 ATR14 与 20 日低点，只给参考价");
                result.Plans.Add(plan);
                continue;
            }

            // 波动率：ATR 为 0 说明长期停牌或一字板，用现价 2% 兜底，否则价位会全挤在现价上
            var atr = ComputeAtr(k, AtrPeriod);
            if (atr <= 0)
            {
                atr = price * 0.02m;
                plan.Notes.Add("ATR 为 0（长期停牌或连续一字板），波动按现价 2% 估");
            }
            plan.Atr = Math.Round(atr, 3, MidpointRounding.AwayFromZero);
            plan.AtrPct = Math.Round(atr / price * 100m, 2, MidpointRounding.AwayFromZero);

            plan.EntryLow = Math.Round(price - atr * EntryPullbackAtr, 2, MidpointRounding.AwayFromZero);
            plan.EntryHigh = Math.Round(price + atr * EntryChaseAtr, 2, MidpointRounding.AwayFromZero);

            // 止损：技术位与波动位取更近的那个（先保住小亏，才谈得上拿住）
            var atrStop = price - atr * StopAtrMultiple;
            var lows = k.TakeLast(Math.Min(StopLowLookback, k.Count)).Select(x => x.Low).Where(x => x > 0).ToList();
            var lowStop = lows.Count > 0 ? lows.Min() * 0.995m : atrStop;
            var stop = Math.Max(atrStop, lowStop);
            var floor = price * (1m - StopMaxPct / 100m);
            var ceiling = price * (1m - StopMinPct / 100m);
            if (stop < floor)
            {
                stop = floor;
                plan.Notes.Add($"按 2×ATR / 20 日低点算出的止损超过 −{StopMaxPct:N0}%，已截断到 −{StopMaxPct:N0}%（单笔亏损可控）");
            }
            else if (stop > ceiling)
            {
                stop = ceiling;
                plan.Notes.Add($"ATR 太小，止损距离不足 {StopMinPct:N0}%，已按 −{StopMinPct:N0}% 兜底（否则一个日内波动就被打掉）");
            }
            plan.StopPrice = Math.Round(stop, 2, MidpointRounding.AwayFromZero);
            plan.StopPct = Math.Round((plan.StopPrice - price) / price * 100m, 2, MidpointRounding.AwayFromZero);

            var riskPerShare = price - plan.StopPrice;
            plan.TargetPrice = Math.Round(price + riskPerShare * RewardRiskMultiple, 2, MidpointRounding.AwayFromZero);
            plan.TargetPct = Math.Round((plan.TargetPrice - price) / price * 100m, 2, MidpointRounding.AwayFromZero);

            // 预算：单票上限 − 已持有市值，再受可用现金约束
            var capValue = result.TotalAssets * capPct / 100m;
            var alreadyMv = heldMv.TryGetValue(code, out var mv) ? mv : 0m;
            var room = capValue - alreadyMv;
            decimal budget;
            if (result.TotalAssets <= 0)
            {
                budget = 0m;
            }
            else if (room <= 0)
            {
                budget = 0m;
                plan.Notes.Add($"该代码已持有 {alreadyMv:N0} 元，达到单票上限 {capValue:N0} 元（总资产的 {capPct:N0}%），不再加仓");
            }
            else if (result.CashRecorded)
            {
                var cash = Math.Max(0m, result.AvailableCash);
                budget = Math.Min(room, cash);
                if (cash < room)
                    plan.Notes.Add($"可用现金 {cash:N0} 元少于单票上限 {room:N0} 元，预算按现金给");
            }
            else
            {
                budget = room;
                plan.Notes.Add("没录账户现金：预算只是「单票上限」的理论值，实际买不买得起取决于券商里的钱");
            }
            plan.Budget = Math.Round(budget, 2, MidpointRounding.AwayFromZero);

            // 整手：A 股买入必须 100 股的整数倍，向下取整（宁可少买一手，不能超预算）。
            // 费用也要算进预算：只按「金额 ≤ 预算」取整时，预算恰好卡在整手边界，
            // EstCash 会比可用现金多出一个手续费，照计划下单反而买不起。
            var shares = budget > 0 ? Math.Floor(budget / price / 100m) * 100m : 0m;
            while (shares > 0)
            {
                var lotAmount = shares * price;
                if (lotAmount + StockFeeMath.BuyFee(fees, lotAmount, code) <= budget) break;
                shares -= 100m;
            }
            plan.Shares = shares;
            plan.EstAmount = Math.Round(shares * price, 2, MidpointRounding.AwayFromZero);
            plan.EstFee = shares > 0 ? Math.Round(StockFeeMath.BuyFee(fees, plan.EstAmount, code), 2, MidpointRounding.AwayFromZero) : 0m;
            plan.EstCash = Math.Round(plan.EstAmount + plan.EstFee, 2, MidpointRounding.AwayFromZero);

            if (budget <= 0 && result.TotalAssets > 0 && room > 0)
            {
                plan.Notes.Add("可用现金为 0：先补现金记录或等卖出回款");
            }
            else if (budget > 0 && shares <= 0)
            {
                plan.Notes.Add($"预算 {budget:N0} 元买不到 1 手（1 手约 {price * 100m:N0} 元）");
            }

            plan.CanBuy = shares > 0;
            plan.WeightAfterPct = result.TotalAssets > 0
                ? Math.Round((alreadyMv + plan.EstAmount) / result.TotalAssets * 100m, 2, MidpointRounding.AwayFromZero)
                : 0m;
            plan.RiskAmount = Math.Round(riskPerShare * shares, 2, MidpointRounding.AwayFromZero);
            plan.RiskPctOfAssets = result.TotalAssets > 0
                ? Math.Round(plan.RiskAmount / result.TotalAssets * 100m, 2, MidpointRounding.AwayFromZero)
                : 0m;

            result.Plans.Add(plan);
        }

        result.Notes.Add($"预算口径：单票上限 {capPct:N0}% × 总资产 {result.TotalAssets:N0} 元 − 该代码已持有市值；录入现金时再取「不超过可用现金」的较小值");
        result.Notes.Add($"止损口径：取「现价 − {StopAtrMultiple:N0}×ATR14」与「近 {StopLowLookback} 日最低价 × 0.995」中更靠近现价的一个，再夹在 −{StopMinPct:N0}% ~ −{StopMaxPct:N0}%");
        result.Notes.Add($"目标位是 {RewardRiskMultiple:N0} 倍风险的机械口径（现价 + {RewardRiskMultiple:N0} ×（现价 − 止损）），不是估值结论；股数按 100 股向下取整");
        result.Notes.Add("这是「按纪律能买多少」，不是「该不该买」；价位来自历史波动，不代表未来走势");
        return result;
    }

    /// <summary>一根日 K 的最小字段（收盘、最高、最低够了：ATR 只要波幅）</summary>
    private readonly record struct StockBar(DateTime Date, decimal Close, decimal High, decimal Low);

    /// <summary>
    /// 按代码批量拉日 K 的 OHLC。
    /// 与 <see cref="LoadKlinesAsync"/> 的区别：那条只取收盘价（算前瞻收益用），
    /// 这里要最高/最低算 ATR。两个源（东财 / 腾讯）的前五列同为「日期,开盘,收盘,最高,最低」，
    /// 所以解析位置一致；高/低缺失时退回收盘价，ATR 会偏小但不会炸。
    /// </summary>
    private async Task<Dictionary<string, List<StockBar>>> LoadBarsAsync(
        IEnumerable<string> codeList, int days, CancellationToken ct)
    {
        var bars = new Dictionary<string, List<StockBar>>(StringComparer.Ordinal);
        var codes = codeList.Distinct(StringComparer.Ordinal).Take(MaxPlanCodes).ToList();
        if (codes.Count == 0) return bars;

        // 与 LoadKlinesAsync 同样并发限流：10 只票串行 = 最多要等 10 个来回
        var results = await Task.WhenAll(codes.Select(code => FetchBarsAsync(code, days, ct)));
        foreach (var (code, parsed) in results)
        {
            if (parsed is { Count: > 1 }) bars[code] = parsed;
        }
        return bars;
    }

    /// <summary>单个代码的 OHLC 解析（交易计划用）。失败返回 null，理由同 <see cref="FetchCloseAsync"/></summary>
    private async Task<(string Code, List<StockBar>? Parsed)> FetchBarsAsync(
        string code, int days, CancellationToken ct)
    {
        await _klineGate.WaitAsync(ct);
        try
        {
            var raw = await FetchKlineRawAsync(code, days + 60, ct);
            if (raw == null) return (code, null);

            var parsed = new List<StockBar>();
            foreach (var line in raw)
            {
                var p = line.Split(',');
                if (p.Length < 3) continue;
                if (!DateTime.TryParse(p[0], out var d)) continue;
                if (!decimal.TryParse(p[2], out var close) || close <= 0) continue;
                var high = p.Length > 3 && decimal.TryParse(p[3], out var h) && h > 0 ? h : close;
                var low = p.Length > 4 && decimal.TryParse(p[4], out var l) && l > 0 ? l : close;
                parsed.Add(new StockBar(d.Date, close, high, low));
            }
            parsed.Sort((a, b) => a.Date.CompareTo(b.Date));
            return (code, parsed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "交易计划拉取 K 线失败: {Code}", code);
            return (code, null);
        }
        finally
        {
            _klineGate.Release();
        }
    }

    /// <summary>
    /// ATR（真实波幅均值）：TR = max(当日高−低, |高−昨收|, |低−昨收|)。
    /// 跳空也算波幅——只看 high−low 会把「一字板后跳空」当成没波动，止损位就会贴得太近。
    /// </summary>
    private static decimal ComputeAtr(List<StockBar> bars, int period)
    {
        if (bars.Count < 2) return 0m;
        var start = Math.Max(1, bars.Count - period);
        var sum = 0m;
        var n = 0;
        for (var i = start; i < bars.Count; i++)
        {
            var prev = bars[i - 1].Close;
            var tr = Math.Max(bars[i].High - bars[i].Low,
                Math.Max(Math.Abs(bars[i].High - prev), Math.Abs(bars[i].Low - prev)));
            sum += tr;
            n++;
        }
        return n > 0 ? sum / n : 0m;
    }

    #endregion

    /// <summary>
    /// 拉取单只股票的日 K 原始行（东财格式：日期,开盘,收盘,...）。
    /// 单独抽成虚方法，便于单测注入可预测的 K 线，不依赖真实行情。
    /// </summary>
    protected virtual Task<List<string>?> FetchKlineRawAsync(string code, int days, CancellationToken ct)
        => _market?.FetchKlineAsync(code, days, ct) ?? Task.FromResult<List<string>?>(null);

    /// <summary>
    /// 按给定代码批量拉前复权日 K。
    /// maxCodes 默认 20（规则复盘够用）；AI 建议覆盖面更宽，调用方显式放宽到 40，
    /// 每多一个代码就多一次外部请求，所以仍然设上限，不能一次性打几十上百个。
    /// 代码之间并发拉取（受 <see cref="KlineFetchConcurrency"/> 限流），结果按代码顺序汇总。
    /// </summary>
    private async Task<Dictionary<string, List<(DateTime Date, decimal Close)>>> LoadKlinesAsync(
        IEnumerable<string> codeList, int days, CancellationToken ct, int maxCodes = 20)
    {
        var klines = new Dictionary<string, List<(DateTime Date, decimal Close)>>(StringComparer.Ordinal);

        var codes = codeList.Distinct(StringComparer.Ordinal).Take(maxCodes).ToList();
        if (codes.Count == 0) return klines;

        // WhenAll 保序：results 与 codes 一一对应，汇总顺序与串行版一致，便于对比排查
        var results = await Task.WhenAll(codes.Select(code => FetchCloseAsync(code, days, ct)));
        foreach (var (code, parsed) in results)
        {
            if (parsed is { Count: > 1 }) klines[code] = parsed;
        }
        return klines;
    }

    /// <summary>
    /// 单个代码：拉原始行 → 解析成「日期 + 收盘」并升序。
    /// 失败只记日志并返回 null，不把异常抛给批量调用方——一只票拿不到行情，
    /// 不该让整张复盘表跟着报错。取消例外照常上抛，避免用户切走后还在打接口。
    /// </summary>
    private async Task<(string Code, List<(DateTime Date, decimal Close)>? Parsed)> FetchCloseAsync(
        string code, int days, CancellationToken ct)
    {
        await _klineGate.WaitAsync(ct);
        try
        {
            var raw = await FetchKlineRawAsync(code, days + 60, ct);
            if (raw == null) return (code, null);

            var parsed = new List<(DateTime Date, decimal Close)>();
            foreach (var line in raw)
            {
                var parts = line.Split(',');
                if (parts.Length < 3) continue;
                if (DateTime.TryParse(parts[0], out var d) && decimal.TryParse(parts[2], out var close))
                    parsed.Add((d.Date, close));
            }
            // 显式排序：升序是「取最近一根 K 线」与「前瞻收益 FindIndex(Date >=)」共同的契约，
            // 不再依赖上游接口的返回顺序。
            parsed.Sort((a, b) => a.Date.CompareTo(b.Date));
            return (code, parsed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "复盘拉取 K 线失败: {Code}", code);
            return (code, null);
        }
        finally
        {
            _klineGate.Release();
        }
    }

    /// <summary>信号日之后第 n 个交易日的涨跌幅；信号当天或之后第一根 K 线为基准</summary>
    private static decimal? ForwardReturn(List<(DateTime Date, decimal Close)>? k, DateTime signalDate, int tradingDays)
    {
        if (k == null || k.Count == 0) return null;
        var idx = k.FindIndex(x => x.Date >= signalDate);
        if (idx < 0) return null;
        var target = idx + tradingDays;
        if (target >= k.Count) return null;
        if (k[idx].Close <= 0) return null;
        return (k[target].Close - k[idx].Close) / k[idx].Close * 100m;
    }

    /// <summary>
    /// 不足 n 个交易日时的「短窗」版本：用窗口内最后一根 K 线收盘价折算，并回传实际用了几天。
    /// 只用于「现在还看不到 20 日结果」的样本，避免整段结论为 0；调用方要标明这是截断值。
    /// </summary>
    private static decimal? ForwardReturnShort(List<(DateTime Date, decimal Close)>? k, DateTime signalDate,
        int tradingDays, out int usedDays)
    {
        usedDays = 0;
        if (k == null || k.Count == 0) return null;
        var idx = k.FindIndex(x => x.Date >= signalDate);
        if (idx < 0) return null;
        var target = Math.Min(idx + tradingDays, k.Count - 1);
        usedDays = target - idx;
        if (usedDays <= 0) return null;
        if (k[idx].Close <= 0) return null;
        return (k[target].Close - k[idx].Close) / k[idx].Close * 100m;
    }

    /// <summary>
    /// 跨账户同码合计超配时，把「合计口径」的目标市值（总资产 × 减仓目标权重）按各行市值占比分摊，
    /// 覆盖账户内口径算出的建议股数——两者分母不同（账户权益 vs 总资产），以合计口径为准。
    /// 止损复核（review）的行同样给卖出股数：UI 直接预填，人仍可自行判断。
    /// </summary>
    private static void DistributeGroupTarget(List<StockHoldingDto> group, decimal targetMv, decimal targetWeight)
    {
        var totalMv = group.Sum(r => r.MarketValue);
        if (totalMv <= 0 || targetMv <= 0) return;

        var priced = group.Where(r => r.Shares > 0 && (r.Price > 0 || r.CostPrice > 0)).ToList();
        if (priced.Count == 0) return;

        // 同一个代码同一个价格：优先现价，取不到则用成本价折算
        var price = priced[0].Price > 0 ? priced[0].Price : priced[0].CostPrice;
        if (price <= 0) return;

        // 先在合计层面把目标股数取整（整手向下），再按市值占比分摊，避免各行分别取整后合计卖出过量
        var totalTarget = Math.Clamp(Math.Floor(targetMv / price / 100m) * 100m, 0m, priced.Sum(r => r.Shares));

        var remainders = new List<(StockHoldingDto Row, decimal Frac)>();
        var assigned = 0m;
        foreach (var r in priced)
        {
            var exact = totalTarget * (r.MarketValue / totalMv);
            var lot = Math.Min(Math.Floor(exact / 100m) * 100m, r.Shares);
            r.TargetShares = lot;
            assigned += lot;
            remainders.Add((r, exact - lot));
        }

        // 分摊剩下的整手给小数部分最大的行，保证合计目标不因逐行取整而缩水
        var leftover = totalTarget - assigned;
        foreach (var item in remainders.OrderByDescending(x => x.Frac))
        {
            if (leftover < 100m) break;
            if (item.Row.TargetShares + 100m > item.Row.Shares) continue;
            item.Row.TargetShares += 100m;
            leftover -= 100m;
        }

        foreach (var r in priced)
        {
            var p = r.Price > 0 ? r.Price : r.CostPrice;
            var sellShares = Math.Max(0m, r.Shares - r.TargetShares);
            // 账户内口径已经建议卖得更多时保留原建议
            if (sellShares <= r.SuggestSellShares) continue;

            r.SuggestSellShares = sellShares;
            r.SuggestSellValue = sellShares * p;
            r.Alerts.Add($"建议卖出 {sellShares:N0} 股（约 {r.SuggestSellValue:N0} 元），减到 {r.TargetShares:N0} 股（按合计口径 {targetWeight * 100:0.#}%）");
        }
    }

    /// <summary>
    /// S5 触发减仓时给出「卖多少股」：把权重降到减仓目标权重对应的目标股数（100 股向下取整，卖出不要求整手）。
    /// 无行情时用成本价折算，避免目标股数永远是 0；价格取不到也照样给出金额估算。
    /// </summary>
    private static void ApplyReduceTarget(StockHoldingDto r, decimal weightBase, StockRuleThresholds t)
    {
        if (r.Action != "reduce" || weightBase <= 0 || r.Shares <= 0) return;

        var price = r.Price > 0 ? r.Price : r.CostPrice;
        if (price <= 0) return;

        var targetMv = weightBase * t.ReduceTargetWeight;
        var targetShares = Math.Floor(targetMv / price / 100m) * 100m;
        targetShares = Math.Clamp(targetShares, 0m, r.Shares);

        r.TargetShares = targetShares;
        r.SuggestSellShares = Math.Max(0m, r.Shares - targetShares);
        r.SuggestSellValue = r.SuggestSellShares * price;
        if (r.SuggestSellShares > 0)
            r.Alerts.Add($"建议卖出 {r.SuggestSellShares:N0} 股（约 {r.SuggestSellValue:N0} 元），减到 {targetShares:N0} 股（权重 {targetShares * price / weightBase * 100:0.0}%）");
    }

    /// <summary>
    /// 单行规则（S1 止损复核 / S2 移动止损 / S3 分批止盈 / S4 时间止损 / S5 集中度 / 最低佣金提示）。
    /// 只有 S1/S2/S5 会升级结论（review/reduce）；S3/S4 与最低佣金只是提示，不动结论——
    /// 「赚够了要不要卖」「拿太久是不是该换」都是用户自己的决定，系统只负责把事实摆出来。
    ///
    /// thresholds 是五个可调阈值（库里改过的 + 代码默认合成）；不传时按默认值，
    /// 便于纯函数单测不必先建库。holdingCount 为组合内持仓条数：未录现金时集中度只在
    /// 达到「最小持仓数」时判（1–2 只时高占比是结构必然）；录了现金（cashRecorded）
    ///
    /// fired（可选）：收集本次触发的规则 key（stoploss/trailing/takeprofit/timestop/concentration），
    /// 供回测引擎做逐规则统计——key 与阈值表的 RuleLabels 同名。asOf（可选）：按指定日期算持有天数
    /// （S4 时间止损用），不传按今天——回测逐日重演时必须传，否则 730 天判定会全部错位。
    /// 则权重已按总资产算，任何持仓数都按上限判。
    /// minTicketValue 默认 1 万、minCommission 默认 5 元，费率可配时由调用方传设置值。
    /// peakPrice = 建仓以来系统记录到的最高价（0 = 没有快照，移动止损无从算起，直接不判）。
    /// </summary>
    public static void ApplyRules(StockHoldingDto r, int holdingCount, bool cashRecorded,
        decimal minTicketValue = 10000m, decimal minCommission = 5m, decimal peakPrice = 0m,
        StockRuleThresholds? thresholds = null,
        List<string>? fired = null, DateTime? asOf = null)
    {
        var t = thresholds ?? StockRuleThresholds.Default;

        if (r.HasQuote && r.CostPrice > 0 && r.Price < r.CostPrice * t.StopLossRatio)
        {
            // 百分比从阈值现算：止损线改成 80% 之后，提示里还写「−15%」就是骗人
            var lossPct = (1m - t.StopLossRatio) * 100m;
            r.Alerts.Add($"跌破成本 −{lossPct:F0}%（止损线 {r.CostPrice * t.StopLossRatio:F2}），触发强制复核");
            fired?.Add("stoploss");
            r.Action = "review";
        }

        // S2 移动止损：高点必须「赚过」，否则同一个下跌会被 S1 和这条各报一次
        if (r.HasQuote && r.CostPrice > 0 && peakPrice > r.CostPrice * (1m + TrailingMinPeakGain))
        {
            // 止损线取「成本止损线」与「最高价 − 回撤」的较大者：涨得多时跟得紧，涨得少时仍守成本线
            var line = Math.Max(r.CostPrice * t.StopLossRatio, peakPrice * (1m - t.TrailingStopRatio));
            if (r.Price <= line)
            {
                r.Alerts.Add(
                    $"自最高 {peakPrice:F2} 回撤 {(1m - r.Price / peakPrice) * 100m:F1}%（高点曾有 {(peakPrice / r.CostPrice - 1m) * 100m:F1} 浮盈，移动止损线 {line:F2}），触发复核");
                fired?.Add("trailing");
                r.Action = "review";
            }
        }

        // S3 分批止盈：只提示。仓位不足 3 手时减 1/3 不到一手，说实话比硬算个数字有用
        if (r.HasQuote && r.CostPrice > 0 && r.Price >= r.CostPrice * (1m + t.TakeProfitRatio))
        {
            var cutShares = Math.Floor(r.Shares / 3m / 100m) * 100m;
            var gainPct = (r.Price / r.CostPrice - 1m) * 100m;
            var line = $"+{t.TakeProfitRatio * 100m:F0}%";
            r.Alerts.Add(cutShares > 0
                ? $"浮盈 {gainPct:F1}% 已过 {line}：机械做法是减 1/3（{cutShares:N0} 股）锁定一部分，有计划目标价则按计划"
                : $"浮盈 {gainPct:F1}% 已过 {line}：不足 3 手，减 1/3 不到一手，要么整笔了结要么继续拿");
            fired?.Add("takeprofit");
        }

        // S4 时间止损：只覆盖「小亏但拿太久」这一段，跌破止损线的已经在 S1 报过了，别重复
        if (r.HasQuote && r.CostPrice > 0 && r.OpenDate != default)
        {
            var heldDays = ((asOf ?? DateTime.Today) - r.OpenDate.Date).Days;
            if (heldDays >= TimeStopDays && r.Price < r.CostPrice && r.Price >= r.CostPrice * t.StopLossRatio)
            {
                r.Alerts.Add($"已持有 {heldDays} 天（≥{TimeStopDays}）仍浮亏 {(r.Price / r.CostPrice - 1m) * 100m:F1}%：复核当初的买入理由是否还成立");
                fired?.Add("timestop");
                if (r.Action == "hold") r.Action = "review";
            }
        }

        if ((cashRecorded || holdingCount >= t.MinHoldingsForConcentration) && r.Weight > t.MaxSingleWeight)
        {
            r.Alerts.Add($"单票权重 {r.Weight * 100:0.0}% 超过 {t.MaxSingleWeight * 100:0}% 上限，按规则应减到 {t.ReduceTargetWeight * 100:0.#}%");
            fired?.Add("concentration");
            r.Action = "reduce";
        }

        if (minTicketValue > 0 && r.MarketValue > 0 && r.MarketValue < minTicketValue)
            r.Alerts.Add($"持仓市值低于 {minTicketValue:N0} 元，最低佣金 {minCommission:F2} 元摊薄约 {(minCommission / r.MarketValue * 100m):F2}%");
    }

    #region 规则阈值（可调）

    /// <summary>
    /// 每个可调项的合理区间。超出就直接拒绝，而不是悄悄截断到边界：
    /// 「止损线 5%」这种值既没有回放证据，也会让界面显示成一个看不懂的数字。
    /// </summary>
    private static readonly Dictionary<string, (decimal Min, decimal Max)> RuleRanges = new()
    {
        ["concentration"] = (0.10m, 0.90m),
        ["stoploss"] = (0.60m, 0.95m),
        ["trailing"] = (0.03m, 0.40m),
        ["takeprofit"] = (0.10m, 2.00m),
        ["minholdings"] = (1m, 10m),
        ["reducetarget"] = (0.10m, 0.50m)
    };

    private static readonly Dictionary<string, string> RuleLabels = new()
    {
        ["concentration"] = "集中度上限",
        ["stoploss"] = "止损线",
        ["trailing"] = "移动止损回撤",
        ["takeprofit"] = "分批止盈线",
        ["minholdings"] = "最小持仓数",
        ["reducetarget"] = "减仓目标权重"
    };

    private static string FormatRuleValue(string rule, decimal value)
        => rule == "minholdings" ? $"{value:F0} 只" : $"{value * 100m:0.##}%";

    /// <summary>
    /// 把库里的覆盖项与代码默认合成为「当前生效设置」；没有行 = 全默认。
    /// 影子盘也走这里，保证「默认值合成」全仓库只有一处。
    ///
    /// CustomRules 记的是「用户明确选过哪几项」，不是「哪几项不等于默认」：
    /// 用户改过又改回默认值的那一项仍然算自定义——他明确选过这个数，
    /// 以后代码默认再变也不会悄悄跟过去。
    ///
    /// knobs 是另一张表（不进调参表的参数，目前只有减仓目标权重）；没有行时同样回落到默认。
    /// </summary>
    public static StockRuleSettingsDto ToRuleSettings(StockRuleSetting? row, StockRuleKnobSetting? knobs = null)
    {
        var d = StockRuleThresholds.Default;
        var dto = new StockRuleSettingsDto
        {
            MaxSingleWeight = row?.MaxSingleWeight ?? d.MaxSingleWeight,
            StopLossRatio = row?.StopLossRatio ?? d.StopLossRatio,
            TrailingStopRatio = row?.TrailingStopRatio ?? d.TrailingStopRatio,
            TakeProfitRatio = row?.TakeProfitRatio ?? d.TakeProfitRatio,
            MinHoldingsForConcentration = row?.MinHoldingsForConcentration ?? d.MinHoldingsForConcentration,
            ReduceTargetWeight = knobs?.ReduceTargetWeight ?? d.ReduceTargetWeight,
            UpdatedAt = row?.UpdatedAt is { } a && knobs?.UpdatedAt is { } b ? (a > b ? a : b)
                : row?.UpdatedAt ?? knobs?.UpdatedAt
        };
        if (row != null)
        {
            if (row.MaxSingleWeight.HasValue) dto.CustomRules.Add("concentration");
            if (row.StopLossRatio.HasValue) dto.CustomRules.Add("stoploss");
            if (row.TrailingStopRatio.HasValue) dto.CustomRules.Add("trailing");
            if (row.TakeProfitRatio.HasValue) dto.CustomRules.Add("takeprofit");
            if (row.MinHoldingsForConcentration.HasValue) dto.CustomRules.Add("minholdings");
        }
        if (knobs?.ReduceTargetWeight != null) dto.CustomRules.Add("reducetarget");
        return dto;
    }

    /// <summary>这一行是否还有任何覆盖项；全空就删行，免得留下一张只剩时间戳的表</summary>
    private static bool HasOverride(StockRuleSetting row)
        => row.MaxSingleWeight.HasValue || row.StopLossRatio.HasValue || row.TrailingStopRatio.HasValue
           || row.TakeProfitRatio.HasValue || row.MinHoldingsForConcentration.HasValue;

    private static void ClearOverride(StockRuleSetting row, string rule)
    {
        switch (rule)
        {
            case "concentration": row.MaxSingleWeight = null; break;
            case "stoploss": row.StopLossRatio = null; break;
            case "trailing": row.TrailingStopRatio = null; break;
            case "takeprofit": row.TakeProfitRatio = null; break;
            case "minholdings": row.MinHoldingsForConcentration = null; break;
        }
    }

    /// <summary>
    /// 保存后值得说一句、但不算错误的情况：
    /// 1) 移动止损线 = max(成本 × 止损线, 峰值 × (1 − 回撤))，回撤放宽到一定程度时，
    ///    对「刚过前提浮盈」的持仓，峰值线会落到成本线以下——这条规则就退化成 S1，
    ///    同一个下跌会被 S1、S2 各报一次。S2 只对涨幅更大的持仓才有独立作用。
    /// 2) 减仓目标权重 ≥ 单票上限时，集中度触发后算出来的目标比现状还高，等于永远不建议卖。
    /// </summary>
    private static List<string> BuildRuleNotes(StockRuleThresholds t)
    {
        var notes = new List<string>();
        var overlapAt = 1m - t.StopLossRatio / (1m + TrailingMinPeakGain);
        if (t.TrailingStopRatio >= overlapAt)
            notes.Add($"移动止损回撤 {t.TrailingStopRatio * 100:0}% 已宽到会与止损线重合（刚过 +{TrailingMinPeakGain * 100:0}% 浮盈的持仓就是这种）：同一个下跌可能被 S1、S2 各报一次，S2 只对涨幅更大的持仓才有独立作用");
        if (t.ReduceTargetWeight >= t.MaxSingleWeight)
            notes.Add($"减仓目标权重 {t.ReduceTargetWeight * 100:0.#}% 不低于单票上限 {t.MaxSingleWeight * 100:0}%：集中度触发后算出的目标比现状还高，等于不会建议卖出");
        return notes;
    }

    /// <summary>读当前生效的阈值设置（库里的覆盖项 + 代码默认）</summary>
    public async Task<StockRuleSettingsDto> GetRuleSettingsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockRuleSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);
        var knobs = await db.StockRuleKnobSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);
        return ToRuleSettings(row, knobs);
    }

    /// <summary>
    /// 采纳某一档阈值（调参表里点「采用」），或恢复某一项 / 全部默认。
    /// Value 为 null = 把这一项的覆盖清掉，让它重新跟着代码默认走（而不是「改成 0」）。
    /// Rule=all 时清空整行，Value 忽略。
    /// 校验不过时返回原因，不改库、不抛异常——阈值是「调」出来的，调错一次不该 500。
    /// </summary>
    public async Task<StockRuleThresholdUpdateResult> SaveRuleThresholdAsync(
        StockRuleThresholdUpdateRequest request, CancellationToken ct = default)
    {
        var rule = (request.Rule ?? "").Trim().ToLowerInvariant();
        if (rule == "all")
        {
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                var existing = await db.StockRuleSettings.FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);
                if (existing != null) db.StockRuleSettings.Remove(existing);
                var knobs = await db.StockRuleKnobSettings.FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);
                if (knobs != null) db.StockRuleKnobSettings.Remove(knobs);
                await db.SaveChangesAsync(ct);
            }
            _logger.LogInformation("规则阈值已全部恢复默认");
            return new StockRuleThresholdUpdateResult
            {
                Success = true,
                Message = "已全部恢复默认值",
                Settings = await GetRuleSettingsAsync(ct)
            };
        }

        if (!RuleRanges.TryGetValue(rule, out var range))
        {
            return new StockRuleThresholdUpdateResult
            {
                Success = false,
                Message = $"未知的规则项「{request.Rule}」，可选：concentration / stoploss / trailing / takeprofit / minholdings / reducetarget / all"
            };
        }

        // 减仓目标权重存在另一张表（不进调参表），单独一条保存路径
        if (rule == "reducetarget")
            return await SaveReduceTargetAsync(request.Value, range, ct);

        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var row = await db.StockRuleSettings.FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);

            // 恢复该项默认：清掉覆盖即可，不必先存一个「等于默认值」的数
            if (request.Value is not { } value)
            {
                if (row == null)
                {
                    return new StockRuleThresholdUpdateResult
                    {
                        Success = true,
                        Message = $"{RuleLabels[rule]} 本来就是默认值",
                        Settings = await GetRuleSettingsAsync(ct)
                    };
                }

                ClearOverride(row, rule);
                if (!HasOverride(row)) db.StockRuleSettings.Remove(row);
                else row.UpdatedAt = DateTime.Now;
                await db.SaveChangesAsync(ct);
                _logger.LogInformation("规则阈值 {Rule} 已恢复默认", rule);
                return new StockRuleThresholdUpdateResult
                {
                    Success = true,
                    Message = $"{RuleLabels[rule]} 已恢复默认值",
                    Settings = await GetRuleSettingsAsync(ct)
                };
            }

            if (value < range.Min || value > range.Max)
            {
                return new StockRuleThresholdUpdateResult
                {
                    Success = false,
                    Message = $"{RuleLabels[rule]} 要在 {FormatRuleValue(rule, range.Min)} ~ {FormatRuleValue(rule, range.Max)} 之间"
                };
            }

            if (rule == "minholdings" && value != Math.Floor(value))
            {
                return new StockRuleThresholdUpdateResult
                {
                    Success = false,
                    Message = "最小持仓数要是整数"
                };
            }

            if (row == null)
            {
                row = new StockRuleSetting { Id = RuleSettingId };
                db.StockRuleSettings.Add(row);
            }

            switch (rule)
            {
                case "concentration": row.MaxSingleWeight = value; break;
                case "stoploss": row.StopLossRatio = value; break;
                case "trailing": row.TrailingStopRatio = value; break;
                case "takeprofit": row.TakeProfitRatio = value; break;
                case "minholdings": row.MinHoldingsForConcentration = (int)value; break;
            }
            row.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync(ct);

            var settings = await GetRuleSettingsAsync(ct);
            var notes = BuildRuleNotes(settings.ToThresholds());
            _logger.LogInformation("规则阈值已更新：{Rule} = {Value}", rule, FormatRuleValue(rule, value));

            return new StockRuleThresholdUpdateResult
            {
                Success = true,
                Message = $"{RuleLabels[rule]} 已改为 {FormatRuleValue(rule, value)}",
                Settings = settings,
                Notes = notes
            };
        }
    }

    /// <summary>
    /// 减仓目标权重单独一张表（见 <see cref="StockRuleKnobSetting"/>）；null = 清掉覆盖、回到代码默认。
    /// Settings 一律重新读这两张表：只回显单表会让另一张表里的覆盖项在返回里消失。
    /// </summary>
    private async Task<StockRuleThresholdUpdateResult> SaveReduceTargetAsync(
        decimal? value, (decimal Min, decimal Max) range, CancellationToken ct)
    {
        const string rule = "reducetarget";
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockRuleKnobSettings.FirstOrDefaultAsync(x => x.Id == RuleSettingId, ct);

        if (value is not { } v)
        {
            if (row == null)
                return new StockRuleThresholdUpdateResult
                {
                    Success = true,
                    Message = $"{RuleLabels[rule]} 本来就是默认值",
                    Settings = await GetRuleSettingsAsync(ct)
                };

            db.StockRuleKnobSettings.Remove(row);
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("规则阈值 {Rule} 已恢复默认", rule);
            return new StockRuleThresholdUpdateResult
            {
                Success = true,
                Message = $"{RuleLabels[rule]} 已恢复默认值",
                Settings = await GetRuleSettingsAsync(ct)
            };
        }

        if (v < range.Min || v > range.Max)
            return new StockRuleThresholdUpdateResult
            {
                Success = false,
                Message = $"{RuleLabels[rule]} 要在 {FormatRuleValue(rule, range.Min)} ~ {FormatRuleValue(rule, range.Max)} 之间"
            };

        if (row == null)
        {
            row = new StockRuleKnobSetting { Id = RuleSettingId };
            db.StockRuleKnobSettings.Add(row);
        }
        row.ReduceTargetWeight = v;
        row.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync(ct);

        var settings = await GetRuleSettingsAsync(ct);
        _logger.LogInformation("规则阈值已更新：{Rule} = {Value}", rule, FormatRuleValue(rule, v));
        return new StockRuleThresholdUpdateResult
        {
            Success = true,
            Message = $"{RuleLabels[rule]} 已改为 {FormatRuleValue(rule, v)}",
            Settings = settings,
            Notes = BuildRuleNotes(settings.ToThresholds())
        };
    }

    #endregion

    /// <summary>
    /// 建仓以来「系统记录到的最高价」——移动止损的输入。
    ///
    /// 只用本地日快照，不拉 K 线：一次组合查询要为每只持仓发一次外部请求（0.3~2s），
    /// 页面会从「秒开」变成「十几秒」，而且外部接口一抖动整页就没有结论。
    /// 代价是「导入账本之前的波峰」拿不到，所以提示文案写的是「系统记录到的最高价」而不是「历史最高」。
    /// </summary>
    public static Dictionary<(string Code, string Account), decimal> ComputePeakPrices(
        IEnumerable<StockHolding> holdings, IEnumerable<StockSnapshotHolding> snapshots)
    {
        var result = new Dictionary<(string, string), decimal>();
        var rows = snapshots as IList<StockSnapshotHolding> ?? snapshots.ToList();
        foreach (var h in holdings)
        {
            var code = h.Code ?? "";
            var account = h.Account ?? "";
            var open = h.OpenDate.Date;
            var peak = 0m;
            foreach (var s in rows)
            {
                if (s.Price <= peak) continue;
                if (!string.Equals(s.Code, code, StringComparison.Ordinal)) continue;
                if (!string.Equals(s.Account ?? "", account, StringComparison.Ordinal)) continue;
                // 建仓之前的快照不算：那可能是上一轮持仓留下的价格
                if (s.SnapshotDate.Date < open) continue;
                peak = s.Price;
            }
            if (peak > 0m) result[(code, account)] = peak;
        }
        return result;
    }

    /// <summary>
    /// 交易流水分页：四维过滤（代码/账户/起止日期）+ 汇总。
    /// 汇总按**过滤后的全量**算而不是本页——否则翻页时手续费跟着变，用户会以为账错了。
    /// </summary>
    public async Task<StockTradePageDto> GetTradesPageAsync(StockTradeQuery? query, CancellationToken ct = default)
    {
        var (q, hint) = (query ?? new StockTradeQuery()).Normalize();

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var filtered = db.StockTrades.AsNoTracking().AsQueryable();
        if (q.Code is { Length: > 0 }) filtered = filtered.Where(t => t.Code == q.Code);
        if (q.Account is { Length: > 0 }) filtered = filtered.Where(t => t.Account == q.Account);
        if (q.From is { } from) filtered = filtered.Where(t => t.TradeDate >= from);
        // to 是闭区间：用「< 次日零点」而不是「<= to」，否则 to 当天 09:30 的成交会被漏掉
        if (q.To is { } to) filtered = filtered.Where(t => t.TradeDate < to.AddDays(1));

        // 总数与四个汇总一次聚合拿完；GroupBy(_ => 1) 在 SQLite 上翻译成单个聚合查询
        var agg = await filtered
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                BuyAmount = g.Sum(t => t.Side == "buy" ? t.Shares * t.Price : 0m),
                SellAmount = g.Sum(t => t.Side == "sell" ? t.Shares * t.Price : 0m),
                Fee = g.Sum(t => t.Fee),
                RealizedPnl = g.Sum(t => t.RealizedPnl)
            })
            .FirstOrDefaultAsync(ct);

        var result = new StockTradePageDto
        {
            Page = q.Page,
            PageSize = q.PageSize,
            Total = agg?.Total ?? 0,
            BuyAmount = decimal.Round(agg?.BuyAmount ?? 0m, 2, MidpointRounding.AwayFromZero),
            SellAmount = decimal.Round(agg?.SellAmount ?? 0m, 2, MidpointRounding.AwayFromZero),
            Fee = decimal.Round(agg?.Fee ?? 0m, 2, MidpointRounding.AwayFromZero),
            RealizedPnl = decimal.Round(agg?.RealizedPnl ?? 0m, 2, MidpointRounding.AwayFromZero),
            Hint = hint
        };

        // 页码翻过末页时直接给空页，别让 Skip 去算一个天文数字的 offset
        var offset = (long)(q.Page - 1) * q.PageSize;
        if (result.Total == 0 || offset >= result.Total) return result;

        result.Items = await filtered
            .OrderByDescending(t => t.TradeDate).ThenByDescending(t => t.Id)
            .Skip((int)offset).Take(q.PageSize)
            .Select(t => new StockTradeDto
            {
                Id = t.Id,
                Code = t.Code,
                Account = t.Account,
                Side = t.Side,
                Shares = t.Shares,
                Price = t.Price,
                Fee = t.Fee,
                RealizedPnl = t.RealizedPnl,
                TradeDate = t.TradeDate,
                Note = t.Note
            })
            .ToListAsync(ct);

        return result;
    }

    /// <summary>已有账户名（供录入/导入下拉，避免「招行」「招行 」「招商」写成三个账户）</summary>
    public async Task<List<string>> GetAccountsAsync(CancellationToken ct = default)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var fromHoldings = await db.StockHoldings
            .Where(h => h.Account != "")
            .Select(h => h.Account)
            .Distinct()
            .ToListAsync(ct);
        var fromTrades = await db.StockTrades
            .Where(t => t.Account != "")
            .Select(t => t.Account)
            .Distinct()
            .ToListAsync(ct);
        return fromHoldings.Union(fromTrades).OrderBy(a => a, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 出入金分页：账户 / 类型 / 起止日期过滤 + 汇总。
    /// 旧实现是「倒序 Take(200)」，超过 200 条的老记录会静默消失——本金与真实收益都靠这张表算，
    /// 丢数据比丢流水更危险。汇总按**过滤后的全量**算（翻页不变），且只计 deposit / withdraw，
    /// transfer_in / transfer_out 是账户间内部调拨，不改变本金。
    /// </summary>
    public async Task<StockCapitalFlowPageDto> GetCapitalFlowsPageAsync(StockCapitalFlowQuery? query, CancellationToken ct = default)
    {
        var (q, hint) = (query ?? new StockCapitalFlowQuery()).Normalize();

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var filtered = db.StockCapitalFlows.AsNoTracking().AsQueryable();
        if (q.Account is { Length: > 0 }) filtered = filtered.Where(f => f.Account == q.Account);
        if (q.Type is { Length: > 0 }) filtered = filtered.Where(f => f.Type == q.Type);
        if (q.From is { } from) filtered = filtered.Where(f => f.FlowDate >= from);
        // to 是闭区间：用「< 次日零点」，否则 to 当天 09:30 记的一笔会被漏掉
        if (q.To is { } to) filtered = filtered.Where(f => f.FlowDate < to.AddDays(1));

        // 总数与两个金额一次聚合拿完；GroupBy(_ => 1) 在 SQLite 上翻译成单个聚合查询
        var agg = await filtered
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Total = g.Count(),
                Deposit = g.Sum(f => f.Type == "deposit" ? f.Amount : 0m),
                Withdraw = g.Sum(f => f.Type == "withdraw" ? f.Amount : 0m)
            })
            .FirstOrDefaultAsync(ct);

        var result = new StockCapitalFlowPageDto
        {
            Page = q.Page,
            PageSize = q.PageSize,
            Total = agg?.Total ?? 0,
            DepositAmount = decimal.Round(agg?.Deposit ?? 0m, 2, MidpointRounding.AwayFromZero),
            WithdrawAmount = decimal.Round(agg?.Withdraw ?? 0m, 2, MidpointRounding.AwayFromZero),
            Hint = hint
        };

        // 页码翻过末页时直接给空页，别让 Skip 去算一个天文数字的 offset
        var offset = (long)(q.Page - 1) * q.PageSize;
        if (result.Total == 0 || offset >= result.Total) return result;

        result.Items = await filtered
            .OrderByDescending(f => f.FlowDate).ThenByDescending(f => f.Id)
            .Skip((int)offset).Take(q.PageSize)
            .Select(f => new StockCapitalFlowDto
            {
                Id = f.Id,
                Account = f.Account,
                Type = f.Type,
                Amount = f.Amount,
                FlowDate = f.FlowDate,
                Note = f.Note
            })
            .ToListAsync(ct);

        return result;
    }

    /// <summary>
    /// 记一笔出入金：入金加到该账户现金，出金从现金扣（现金不足直接拒绝，避免账面对不上）。
    /// 金额恒为正，方向由类型决定；这笔记录同时决定「本金」。
    /// </summary>
    public Task<StockMutationResult> RecordCapitalFlowAsync(StockCapitalFlowRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => RecordCapitalFlowCoreAsync(req, ct), ct);

    private async Task<StockMutationResult> RecordCapitalFlowCoreAsync(StockCapitalFlowRequest req, CancellationToken ct)
    {
        var account = (req.Account ?? "").Trim();
        var type = (req.Type ?? "deposit").Trim().ToLowerInvariant();
        if (type is not ("deposit" or "withdraw"))
            return Fail("类型只能是入金（deposit）或出金（withdraw）；账户间挪钱请用「账户调拨」");
        if (req.Amount <= 0) return Fail("金额必须大于 0");
        if (req.Amount > 1_000_000_000m) return Fail("金额过大，请确认单位是元");

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var cashRow = await db.StockAccountCashes.FirstOrDefaultAsync(c => c.Account == account, ct);

        if (type == "withdraw")
        {
            var available = cashRow?.Cash ?? 0m;
            if (available < req.Amount)
                return Fail($"该账户可用现金不足（记录为 {available:N0} 元），请先核对/更新现金再出金");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.StockCapitalFlows.Add(new StockCapitalFlow
        {
            Account = account,
            Type = type,
            Amount = req.Amount,
            FlowDate = req.FlowDate ?? DateTime.Today,
            Note = (req.Note ?? "").Trim(),
            CreatedAt = DateTime.UtcNow
        });

        var signed = type == "deposit" ? req.Amount : -req.Amount;
        if (cashRow == null)
            db.StockAccountCashes.Add(new StockAccountCash { Account = account, Cash = signed, UpdatedAt = DateTime.UtcNow });
        else
        {
            cashRow.Cash += signed;
            cashRow.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var acc = account.Length > 0 ? $"账户「{account}」" : "默认账户";
        var verb = type == "deposit" ? "入金" : "出金";
        return new StockMutationResult { Success = true, Message = $"已记录{acc}{verb} {req.Amount:N0} 元" };
    }

    /// <summary>
    /// 账户间调拨：一次写两条（transfer_out / transfer_in），两边现金一减一加。
    /// 不计入本金、也不作为 TWR 的现金流——内部搬运既不是「新投的钱」，也不是「赚到的钱」。
    /// 用「A 出金 + B 入金」记同一件事会把两边本金都改掉，账户收益率直接失真，所以单独开一条路径。
    /// </summary>
    public Task<StockMutationResult> TransferCapitalAsync(
        StockCapitalTransferRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => TransferCapitalCoreAsync(req, ct), ct);

    private async Task<StockMutationResult> TransferCapitalCoreAsync(
        StockCapitalTransferRequest req, CancellationToken ct)
    {
        var from = (req.FromAccount ?? "").Trim();
        var to = (req.ToAccount ?? "").Trim();
        if (from.Length == 0 || to.Length == 0) return Fail("请指定转出账户与转入账户");
        if (from == to) return Fail("转出与转入是同一个账户，不需要调拨");
        if (req.Amount <= 0) return Fail("金额必须大于 0");
        if (req.Amount > 1_000_000_000m) return Fail("金额过大，请确认单位是元");

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var fromRow = await db.StockAccountCashes.FirstOrDefaultAsync(c => c.Account == from, ct);
        var available = fromRow?.Cash ?? 0m;
        if (available < req.Amount)
            return Fail($"转出账户「{from}」可用现金不足（记录为 {available:N0} 元），请先核对现金再调拨");

        var date = (req.FlowDate ?? DateTime.Today).Date;
        var note = (req.Note ?? "").Trim();
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // 两条腿共用同一个时间戳：删除时靠「金额 + 日期 + 相反类型 + 同一 CreatedAt」定位配对，
        // 两次 DateTime.UtcNow 可能相差几毫秒，会让同一天两笔等额调拨无法区分。
        var transferAt = DateTime.UtcNow;
        db.StockCapitalFlows.Add(new StockCapitalFlow
        {
            Account = from, Type = "transfer_out", Amount = req.Amount, FlowDate = date,
            Note = note.Length > 0 ? note : $"调拨至「{to}」", CreatedAt = transferAt
        });
        db.StockCapitalFlows.Add(new StockCapitalFlow
        {
            Account = to, Type = "transfer_in", Amount = req.Amount, FlowDate = date,
            Note = note.Length > 0 ? note : $"由「{from}」调入", CreatedAt = transferAt
        });

        fromRow!.Cash -= req.Amount;
        fromRow.UpdatedAt = DateTime.UtcNow;

        var toRow = await db.StockAccountCashes.FirstOrDefaultAsync(c => c.Account == to, ct);
        if (toRow == null)
            db.StockAccountCashes.Add(new StockAccountCash { Account = to, Cash = req.Amount, UpdatedAt = DateTime.UtcNow });
        else
        {
            toRow.Cash += req.Amount;
            toRow.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new StockMutationResult
        {
            Success = true,
            Message = $"已从「{from}」调拨 {req.Amount:N0} 元到「{to}」：两边现金已更新，本金与真实收益不受影响"
        };
    }

    /// <summary>删除一条出入金记录，并把金额反向冲回账户现金（记错了用它修，不要直接改库）</summary>
    public Task<StockMutationResult> DeleteCapitalFlowAsync(int id, CancellationToken ct = default)
        => RunExclusiveAsync(() => DeleteCapitalFlowCoreAsync(id, ct), ct);

    private async Task<StockMutationResult> DeleteCapitalFlowCoreAsync(int id, CancellationToken ct)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var flow = await db.StockCapitalFlows.FirstOrDefaultAsync(f => f.Id == id, ct);
        if (flow == null) return Fail("记录不存在或已删除");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var legs = new List<StockCapitalFlow> { flow };

        // 调拨是成对写的：删一条就必须连另一条一起删，否则两边现金会一多一少。
        // 配对条件必须唯一：同一天可能有多笔等额调拨（A→B、C→D 各 5000），只按金额+日期取 First
        // 会把「另一笔调拨的反向腿」删掉，B 多了钱、C 少了钱，而且没有任何提示。
        if (flow.Type is "transfer_in" or "transfer_out")
        {
            var opposite = flow.Type == "transfer_out" ? "transfer_in" : "transfer_out";
            var candidates = await db.StockCapitalFlows
                .Where(f => f.Id != flow.Id && f.Type == opposite && f.Amount == flow.Amount
                            && f.FlowDate == flow.FlowDate && f.Account != flow.Account)
                .ToListAsync(ct);
            StockCapitalFlow? pair = null;
            if (candidates.Count == 1)
            {
                pair = candidates[0];
            }
            else if (candidates.Count > 1)
            {
                // 新写入的两条腿共用同一 CreatedAt，先按它收窄；仍不唯一就拒绝删除，
                // 宁可让用户手工核对，也不要静默改错账户。
                var sameInstant = candidates.Where(c => c.CreatedAt == flow.CreatedAt).ToList();
                if (sameInstant.Count == 1)
                {
                    pair = sameInstant[0];
                }
                else
                {
                    return Fail($"同一天检测到 {candidates.Count} 笔等额反向调拨，无法唯一确定与这条流水的配对，" +
                                "已取消删除以免改错账户；请先在流水中核对后再删");
                }
            }
            if (pair != null) legs.Add(pair);
        }

        foreach (var leg in legs)
        {
            var reverse = leg.Type is "deposit" or "transfer_in" ? -leg.Amount : leg.Amount;
            var cashRow = await db.StockAccountCashes.FirstOrDefaultAsync(c => c.Account == leg.Account, ct);
            if (cashRow == null)
                db.StockAccountCashes.Add(new StockAccountCash { Account = leg.Account, Cash = reverse, UpdatedAt = DateTime.UtcNow });
            else
            {
                cashRow.Cash += reverse;
                cashRow.UpdatedAt = DateTime.UtcNow;
            }

            db.StockCapitalFlows.Remove(leg);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var verb = flow.Type switch
        {
            "deposit" => "入金",
            "withdraw" => "出金",
            _ => "调拨"
        };
        var extra = legs.Count > 1 ? "（调拨的另一条也一并删除）" : "";
        return new StockMutationResult { Success = true, Message = $"已删除{verb} {flow.Amount:N0} 元记录，现金已冲回{extra}" };
    }

    /// <summary>
    /// 外部净流入：只算入金/出金。账户间调拨（transfer_in/transfer_out）是账户内部搬运，
    /// 既不改组合本金、也不进 TWR 的现金流，否则一次转账会被算成「赚钱了」。
    /// </summary>
    private static decimal ExternalNetFlow(IEnumerable<StockCapitalFlow> flows)
        => flows.Sum(f => (f.Type ?? "").ToLowerInvariant() switch
        {
            "deposit" => f.Amount,
            "withdraw" => -f.Amount,
            _ => 0m
        });

    /// <summary>
    /// 账户视角的净投入：外部入金/出金 + 调拨进/出。用于算「该账户的真实收益」——
    /// 调拨进来的钱对这个账户是「投入」，对组合不是新的钱（两条腿相加为 0）。
    /// </summary>
    private static decimal AccountNetContribution(IEnumerable<StockCapitalFlow> flows)
        => flows.Sum(f => (f.Type ?? "").ToLowerInvariant() switch
        {
            "deposit" or "transfer_in" => f.Amount,
            "withdraw" or "transfer_out" => -f.Amount,
            _ => 0m
        });

    /// <summary>各账户可用现金（Cash > 0 的记录）</summary>
    public async Task<List<StockCashDto>> GetCashesAsync(CancellationToken ct = default)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.StockAccountCashes
            .Where(c => c.Cash > 0)
            .OrderBy(c => c.Id)
            .Select(c => new StockCashDto { Account = c.Account, Cash = c.Cash })
            .ToListAsync(ct);
    }

    /// <summary>设置账户可用现金；传 0 表示清除该账户的现金记录（退回「占持仓市值」口径）</summary>
    public Task<StockMutationResult> SetCashAsync(StockCashRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => SetCashCoreAsync(req, ct), ct);

    private async Task<StockMutationResult> SetCashCoreAsync(StockCashRequest req, CancellationToken ct)
    {
        var account = (req.Account ?? "").Trim();
        if (req.Cash < 0) return Fail("现金不能为负数");
        if (req.Cash > 1_000_000_000m) return Fail("现金金额过大，请确认单位是元");

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockAccountCashes.FirstOrDefaultAsync(c => c.Account == account, ct);
        if (req.Cash == 0)
        {
            if (row != null)
            {
                db.StockAccountCashes.Remove(row);
                await db.SaveChangesAsync(ct);
            }
            return new StockMutationResult { Success = true, Message = account.Length > 0 ? $"已清除账户「{account}」的现金记录" : "已清除现金记录" };
        }

        if (row == null)
        {
            db.StockAccountCashes.Add(new StockAccountCash
            {
                Account = account,
                Cash = req.Cash,
                UpdatedAt = DateTime.UtcNow
            });
        }
        else
        {
            row.Cash = req.Cash;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        var label = account.Length > 0 ? $"账户「{account}」" : "默认账户";
        return new StockMutationResult { Success = true, Message = $"已记录{label}可用现金 {req.Cash:N0} 元" };
    }

    /// <summary>
    /// 记一笔现金分红：写流水（Side=dividend，RealizedPnl=到账金额）+ 计入该账户可用现金。
    /// 成本价不动（保持与券商「参考成本价」一致），分红收益通过现金与总资产体现。
    /// </summary>
    public Task<StockMutationResult> RecordDividendAsync(StockDividendRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => RecordDividendCoreAsync(req, ct), ct);

    private async Task<StockMutationResult> RecordDividendCoreAsync(StockDividendRequest req, CancellationToken ct)
    {
        var code = (req.Code ?? "").Trim();
        var account = (req.Account ?? "").Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^[0-9]{6}$")) return Fail("股票代码须为 6 位数字");
        if (req.Amount <= 0) return Fail("分红金额必须大于 0");
        if (req.Amount > 100_000_000m) return Fail("分红金额过大，请确认单位是元");

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var holding = await db.StockHoldings.FirstOrDefaultAsync(h => h.Code == code && h.Account == account, ct);
        var shares = holding?.Shares ?? 0m;
        // 分红刻意不摊薄成本，但也走唯一入口：让「成本价不变」在流水里可追溯，而不是只靠代码注释约定
        var before = holding != null ? StockCostLedger.State.From(holding) : StockCostLedger.State.Empty;
        var after = StockCostLedger.Apply(before, StockCostLedger.Dividend());

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.StockTrades.Add(new StockTrade
        {
            Code = code,
            Account = account,
            Side = "dividend",
            Shares = shares,
            // 每股分红（仅作展示用；没有持仓记录时留 0，金额以 RealizedPnl 为准）
            Price = shares > 0 ? Math.Round(req.Amount / shares, 6) : 0m,
            Fee = 0m,
            RealizedPnl = req.Amount,
            TradeDate = DateTime.Today,
            Note = WithCostNote(
                string.IsNullOrWhiteSpace(req.Note) ? "现金分红（计入可用现金，成本价不变）" : req.Note.Trim(),
                StockCostLedger.Describe(before, after, "现金分红，不摊薄成本")),
            CreatedAt = DateTime.UtcNow
        });

        var cashRow = await db.StockAccountCashes.FirstOrDefaultAsync(c => c.Account == account, ct);
        if (cashRow == null)
        {
            db.StockAccountCashes.Add(new StockAccountCash { Account = account, Cash = req.Amount, UpdatedAt = DateTime.UtcNow });
        }
        else
        {
            cashRow.Cash += req.Amount;
            cashRow.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var acc = account.Length > 0 ? $"账户「{account}」" : "默认账户";
        return new StockMutationResult { Success = true, Message = $"已记录 {code} 分红 {req.Amount:N0} 元，计入{acc}可用现金" };
    }

    #endregion

    /// <summary>
    /// 数据体检：把「会让结论算错」的录入缺口一次列出来（未记现金/本金、成本异常、无买入流水、快照太稀）。
    /// 只读账本与当前行情，不做任何买卖建议。
    /// </summary>
    public async Task<StockDiagnosticsDto> GetDiagnosticsAsync(CancellationToken ct = default)
    {
        var result = new StockDiagnosticsDto { GeneratedAt = DateTime.Now };
        var p = await GetPortfolioAsync(ct);

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var holdings = await db.StockHoldings.ToListAsync(ct);
        var trades = await db.StockTrades.ToListAsync(ct);
        var snapshotDates = await db.StockDailySnapshots
            .Where(s => s.SnapshotDate >= DateTime.Today.AddDays(-90))
            .Select(s => s.SnapshotDate)
            .Distinct()
            .ToListAsync(ct);

        result.AccountCount = p.Accounts.Count;
        result.HoldingCount = holdings.Count;
        result.TradeCount = trades.Count;
        result.SnapshotDays = snapshotDates.Count;

        static string AccName(string? account) => string.IsNullOrEmpty(account) ? "未指定账户" : $"账户「{account}」";

        // 1) 未记现金：权重与集中度的分母会漏现金，是最容易误判的一条
        foreach (var a in p.Accounts.Where(a => !a.CashRecorded))
        {
            result.Items.Add(new StockDiagnosticItemDto
            {
                Level = "warn",
                Code = "CASH_MISSING",
                Account = a.Account,
                Title = $"{AccName(a.Account)}未记可用现金",
                Detail = "权重和集中度按「市值 / 账户总资产」算；不记现金时分母偏小，权重虚高，可能被误判成超配。",
                Suggestion = "在「现金」面板补录该账户可用现金（确实是 0 也建议记一次 0）"
            });
        }

        // 2) 现金为负：不是「手动录了负数」（SetCashAsync 拒绝），而是买入扣款超过已记现金/入金
        foreach (var a in p.Accounts.Where(a => a.Cash < 0))
        {
            result.Items.Add(new StockDiagnosticItemDto
            {
                Level = "warn",
                Code = "CASH_NEGATIVE",
                Account = a.Account,
                Title = $"{AccName(a.Account)}现金为负 {a.Cash:N2} 元",
                Detail = $"买入扣款超过已记现金/入金 {Math.Abs(a.Cash):N2} 元；权重分母变成「市值 − 欠款」，可能出现 >100% 的权重。",
                Suggestion = "补录入金或核对买入流水与现金记录"
            });
        }

        // 3) 有持仓但没记本金/出入金：真实收益等于总资产，只是名义数字
        foreach (var a in p.Accounts.Where(a => a.HoldingsCount > 0 && a.Principal == 0))
        {
            result.Items.Add(new StockDiagnosticItemDto
            {
                Level = "info",
                Code = "PRINCIPAL_MISSING",
                Account = a.Account,
                Title = $"{AccName(a.Account)}没有本金/出入金记录",
                Detail = "真实收益 = 总资产 − 本金；本金为 0 时「真实收益」等于总资产，不能用来判断赚了还是亏了。",
                Suggestion = "在「出入金」面板补一笔本金入金，覆盖真实成本"
            });
        }

        // 4) 成本价异常
        var badCost = holdings.Where(h => h.CostPrice <= 0).ToList();
        if (badCost.Count > 0)
        {
            result.Items.Add(new StockDiagnosticItemDto
            {
                Level = "warn",
                Code = "COST_INVALID",
                Title = $"{badCost.Count} 条持仓成本价 ≤ 0",
                Detail = $"涉及 {string.Join("、", badCost.Take(6).Select(h => h.Code))}；盈亏比例会除零或显示成 0。",
                Suggestion = "修正常成本价（含费用的摊薄成本），或走「送股/配股」重算"
            });
        }

        // 5) 没有买入流水：持仓是导入/手工录的，已实现盈亏无法按流水拆分
        if (holdings.Count > 0)
        {
            var buyKeys = trades
                .Where(t => t.Side == "buy")
                .Select(t => (t.Account ?? "", t.Code))
                .ToHashSet();
            var noTrade = holdings
                .Where(h => !buyKeys.Contains((h.Account ?? "", h.Code)))
                .ToList();
            if (noTrade.Count > 0)
            {
                result.Items.Add(new StockDiagnosticItemDto
                {
                    Level = "info",
                    Code = "TRADE_MISSING",
                    Title = $"{noTrade.Count} 条持仓没有买入流水",
                    Detail = $"涉及 {string.Join("、", noTrade.Take(6).Select(h => h.Code))}；持仓余额可靠，但成本构成与已实现盈亏无法按流水核对（通常是券商导入或手工录入）。",
                    Suggestion = "如需精确成本/已实现盈亏，补录买入流水；否则把它当作「券商快照」使用即可"
                });
            }
        }

        // 6) 快照覆盖
        if (holdings.Count > 0)
        {
            if (result.SnapshotDays == 0)
            {
                result.Items.Add(new StockDiagnosticItemDto
                {
                    Level = "warn",
                    Code = "SNAPSHOT_NONE",
                    Title = "最近 90 天没有任何日终快照",
                    Detail = "没有快照就没有净值曲线，也没有规则复盘与阈值调参的样本。",
                    Suggestion = "点一次「记快照」；之后 15:10 会自动记，盘中持仓变化也会补记"
                });
            }
            else if (result.SnapshotDays < 5)
            {
                var latest = snapshotDates.Max();
                result.Items.Add(new StockDiagnosticItemDto
                {
                    Level = "info",
                    Code = "SNAPSHOT_SPARSE",
                    Title = $"最近 90 天只有 {result.SnapshotDays} 天快照（最近 {latest:yyyy-MM-dd}）",
                    Detail = "复盘与调参的样本量等于快照天数 × 当日持仓条数，天数太少时结论只能当参考。",
                    Suggestion = "保持每日 15:10 自动快照，多攒一两周再看复盘"
                });
            }
            else
            {
                var latest = snapshotDates.Max();
                if ((DateTime.Today - latest.Date).TotalDays > 7)
                {
                    result.Items.Add(new StockDiagnosticItemDto
                    {
                        Level = "info",
                        Code = "SNAPSHOT_STALE",
                        Title = $"最近一次快照是 {latest:yyyy-MM-dd}，已超过一周",
                        Detail = "净值曲线会出现断层，区间收益的起点也会偏旧。",
                        Suggestion = "点一次「记快照」补上今天"
                    });
                }
            }
        }

        // 7) 跨账户同码：卖出必须指定账户
        var cross = p.CodeExposures.Where(e => e.AccountCount > 1).ToList();
        if (cross.Count > 0)
        {
            result.Items.Add(new StockDiagnosticItemDto
            {
                Level = "info",
                Code = "CROSS_ACCOUNT",
                Title = $"{cross.Count} 个代码分布在多个账户",
                Detail = $"涉及 {string.Join("、", cross.Take(6).Select(e => e.Code))}；合计敞口按各账户市值相加，卖出时需明确账户。",
                Suggestion = "卖出时选账户；只想看合计敞口就看「跨账户敞口」表"
            });
        }

        // 8) 少于 3 只：集中度规则按设计不触发，避免「1 只票 100% 权重必然报警」
        if (holdings.Count is > 0 and < 3)
        {
            result.Items.Add(new StockDiagnosticItemDto
            {
                Level = "info",
                Code = "FEW_HOLDINGS",
                Title = $"只有 {holdings.Count} 只持仓",
                Detail = "少于 3 只时「占比高」是结构必然，集中度规则按设计不判超配。",
                Suggestion = "不需要处理；等持仓变多这条会自动生效"
            });
        }

        if (result.Items.Count == 0)
        {
            result.Items.Add(result.AccountCount == 0
                ? new StockDiagnosticItemDto
                {
                    Level = "ok",
                    Code = "OK",
                    Title = "账本还是空的",
                    Detail = "还没有任何持仓/现金/出入金记录，没有可体检的对象。",
                    Suggestion = "录入持仓或从券商导入后再看这里的结论"
                }
                : new StockDiagnosticItemDto
                {
                    Level = "ok",
                    Code = "OK",
                    Title = "没有发现明显的数据缺口",
                    Detail = "现金、本金、成本、流水与快照都齐了，规则结论可以按当前口径信任。"
                });
        }

        result.WarnCount = result.Items.Count(i => i.Level == "warn");
        return result;
    }

    /// <summary>
    /// 持仓 ⇄ 流水对账：把「持仓台账（券商快照）」与「流水（手工登记）」两套账逐笔重放后对比。
    /// 只比对，不自动改数：差异可能来自导入（导入不生成流水）或手工修正，谁对谁错需要人判断。
    /// </summary>
    public async Task<StockReconciliationDto> GetReconciliationAsync(CancellationToken ct = default)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var holdings = await db.StockHoldings.AsNoTracking().ToListAsync(ct);
        var trades = await db.StockTrades.AsNoTracking()
            .OrderBy(t => t.TradeDate).ThenBy(t => t.Id)
            .ToListAsync(ct);
        return BuildReconciliation(holdings, trades);
    }

    /// <summary>把成本价变更说明接到流水备注后面；没有备注时不留前导分隔符。</summary>
    private static string WithCostNote(string note, string costNote)
        => string.IsNullOrWhiteSpace(note) ? costNote : $"{note}；{costNote}";

    /// <summary>持仓⇄流水重放的唯一实现：对账接口与导出自体检共用，避免两处口径分叉</summary>
    private static StockReconciliationDto BuildReconciliation(List<StockHolding> holdings, List<StockTrade> trades)
    {
        // 按 (账户, 代码) 分组，先按时间顺序重放：买/送股/配股/台账修正加股，卖减股
        var groups = trades
            .GroupBy(t => (t.Account ?? "", t.Code))
            .Select(g => (Key: g.Key, Trades: g.ToList()))
            .ToList();

        var items = new List<StockReconciliationItemDto>();

        foreach (var (key, list) in groups)
        {
            var account = key.Item1;
            var code = key.Item2;
            // 重放不再手写 switch：与所有写入路径共用 StockCostLedger 的同一份算式。
            // 以前这里与快照补录各写一套，adjust 在两处被解释成不同的成本口径。
            var state = StockCostLedger.State.Empty;
            foreach (var t in list)
                state = StockCostLedger.Apply(state, StockCostLedger.FromTrade(t));

            var replayShares = decimal.Round(state.Shares, 2, MidpointRounding.AwayFromZero);
            var replayCost = Math.Max(0m, state.TotalCost);

            var holding = holdings.FirstOrDefault(h => h.Code == code && h.Account == account);
            // 完全清仓（台账无持仓、流水重放也归零）：对得上，不进列表
            if (holding == null && replayShares <= 0) continue;

            var holdingShares = holding?.Shares ?? 0m;
            var holdingCost = holding?.CostPrice ?? 0m;
            var ledgerCost = replayShares > 0
                ? (decimal?)decimal.Round(replayCost / replayShares, 6, MidpointRounding.AwayFromZero)
                : null;
            var shareDiff = decimal.Round(holdingShares - replayShares, 2, MidpointRounding.AwayFromZero);
            var costDiff = ledgerCost.HasValue ? Math.Abs(holdingCost - ledgerCost.Value) : 0m;
            // 只比单价会漏掉「股数很大、单价只差一点点」：100 万股差 0.005 元就是 5000 元成本。
            // 容差按股数放大，专门覆盖写入时把成本价取整到 6 位带来的噪声（≤ 1e-6 × 股数）。
            var holdingCostValue = holdingCost * holdingShares;
            decimal? ledgerCostValue = replayShares > 0 ? (decimal?)replayCost : null;
            var costValueDiff = ledgerCostValue.HasValue ? Math.Abs(holdingCostValue - ledgerCostValue.Value) : 0m;
            var costValueTolerance = Math.Max(0.01m, replayShares * 0.000001m);
            var costOk = costDiff <= 0.01m && costValueDiff <= costValueTolerance;

            var item = new StockReconciliationItemDto
            {
                Account = account,
                Code = code,
                Name = holding?.Name ?? list.Select(t => t.Code).FirstOrDefault() ?? "",
                HoldingShares = holdingShares,
                LedgerShares = replayShares,
                ShareDiff = shareDiff,
                HoldingCostPrice = holdingCost,
                LedgerCostPrice = ledgerCost,
                HoldingCostValue = holdingCostValue,
                LedgerCostValue = ledgerCostValue,
                CostValueDiff = costValueDiff
            };

            if (holding == null)
            {
                item.Status = "holding_missing";
                item.Note = $"流水重放后仍有 {replayShares:N0} 股，但台账里没有这条持仓；若只是删掉了记录，请用「卖出」登记一次清仓";
            }
            else if (shareDiff == 0 && costOk)
            {
                item.Status = "ok";
            }
            else if (shareDiff != 0)
            {
                item.Status = "shares";
                item.Note = shareDiff > 0
                    ? $"台账比流水多 {shareDiff:N0} 股（导入/手工改数量不会进流水），以此为准的话不用管，否则补登记"
                    : $"流水比台账多 {-shareDiff:N0} 股（可能有卖出/送股只记了流水没更新持仓），建议按券商实际数量修正持仓";
            }
            else
            {
                item.Status = "cost";
                item.Note = costDiff > 0.01m
                    ? $"股数一致但成本价差 {costDiff:F4}（成本总额差 {costValueDiff:N2} 元）；可能是外部直接改库或旧版本留下的未登记修正，以券商对账单为准重新导入可对齐"
                    : $"股数一致、单价只差 {costDiff:F4}，但成本总额差 {costValueDiff:N2} 元（股数大时小数差会被放大）；请核对「成本价 × 股数」与流水重放结果";
            }

            items.Add(item);
        }

        // 只有持仓、完全没有流水的（多半来自导入或早期手录）：单独列出，说明为什么算不出成本
        foreach (var h in holdings)
        {
            if (groups.Any(g => g.Key.Item1 == h.Account && g.Key.Item2 == h.Code)) continue;
            items.Add(new StockReconciliationItemDto
            {
                Account = h.Account,
                Code = h.Code,
                Name = h.Name,
                HoldingShares = h.Shares,
                LedgerShares = 0m,
                ShareDiff = h.Shares,
                HoldingCostPrice = h.CostPrice,
                LedgerCostPrice = null,
                HoldingCostValue = h.Shares * h.CostPrice,
                Status = "no_ledger",
                Note = "这条持仓没有任何流水（导入/手录不生成流水），成本只能以台账为准，无法核验"
            });
        }

        // 差异优先，其次按账户/代码
        items = items.OrderBy(i => i.Status == "ok" ? 1 : 0)
            .ThenBy(i => i.Account).ThenBy(i => i.Code)
            .ToList();

        var diffCount = items.Count(i => i.Status != "ok");
        var summary = items.Count == 0
            ? "还没有可比对的持仓与流水"
            : diffCount == 0
                ? $"{items.Count} 组持仓与流水完全对得上"
                : $"{items.Count} 组里有 {diffCount} 组对不上，先看差异条目再决定改哪边";

        return new StockReconciliationDto
        {
            GeneratedAt = DateTime.Now,
            CheckedCount = items.Count,
            DiffCount = diffCount,
            Summary = summary,
            Items = items
        };
    }

    /// <summary>
    /// 收益归因：把「真实收益（总资产 − 本金）」拆成「浮动 + 已实现 + 分红」三处，看能不能对上。
    /// 对不上说明有收入/支出没进账（分红未记、出入金漏记、导入成本与流水不一致），差额本身就是要查的信号。
    /// </summary>
    public async Task<StockPnlAttributionDto> GetPnlAttributionAsync(CancellationToken ct = default)
    {
        var p = await GetPortfolioAsync(ct);
        var result = new StockPnlAttributionDto { GeneratedAt = DateTime.Now };

        List<StockTrade> trades;
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
            trades = await db.StockTrades.AsNoTracking().ToListAsync(ct);

        // 原因分类：先按账户算出三项，再与账户级「真实收益」比较
        var accounts = p.Accounts;

        foreach (var a in accounts)
        {
            var key = a.Account ?? "";
            var holdingsRows = p.Holdings.Where(h => (h.Account ?? "") == key).ToList();
            var unrealized = holdingsRows.Sum(h => h.MarketValue - h.CostValue);
            var realized = trades
                .Where(t => (t.Account ?? "") == key && string.Equals(t.Side, "sell", StringComparison.OrdinalIgnoreCase))
                .Sum(t => t.RealizedPnl);
            // 分红流水把金额存在 RealizedPnl（股数不为 0 时也按金额记账），送股/配股的 RealizedPnl 为 0
            var dividend = trades
                .Where(t => (t.Account ?? "") == key && string.Equals(t.Side, "dividend", StringComparison.OrdinalIgnoreCase))
                .Sum(t => t.RealizedPnl);

            var total = unrealized + realized + dividend;
            var item = new StockPnlAttributionItemDto
            {
                Account = key,
                Unrealized = decimal.Round(unrealized, 2, MidpointRounding.AwayFromZero),
                Realized = decimal.Round(realized, 2, MidpointRounding.AwayFromZero),
                Dividend = decimal.Round(dividend, 2, MidpointRounding.AwayFromZero),
                TotalPnl = decimal.Round(total, 2, MidpointRounding.AwayFromZero),
                Principal = a.Principal,
                RealProfit = a.RealProfit,
                // 没记本金的账户，「真实收益 = 总资产」，比对没有意义：差额置 0 并单独说明，
                // 否则一个漏记本金的账户会把汇总差额拉爆、误报「有收支没进账」
                Variance = a.Principal > 0
                    ? decimal.Round(total - a.RealProfit, 2, MidpointRounding.AwayFromZero)
                    : 0m
            };

            if (a.Principal == 0)
            {
                item.Note = holdingsRows.Count > 0 || item.Unrealized != 0
                    ? "这个账户没记本金，无法比对差额（真实收益暂按「总资产」计，含本金本身），不计入汇总"
                    : "这个账户只有现金、没记本金，不参与差额比对";
            }
            else if (Math.Abs(item.Variance) > 1m)
            {
                item.Note = "差额可能来自：分红没登记、出入金漏记、或手工填过现金/用「导入·手录」建仓（成本与现金没走流水）";
            }

            result.Items.Add(item);
        }

        result.Unrealized = result.Items.Sum(i => i.Unrealized);
        result.Realized = result.Items.Sum(i => i.Realized);
        result.Dividend = result.Items.Sum(i => i.Dividend);
        result.TotalPnl = result.Items.Sum(i => i.TotalPnl);
        result.Principal = result.Items.Sum(i => i.Principal);
        var skipped = result.Items.Count(i => i.Principal <= 0);
        // 汇总只统计「有本金」的账户，否则没记本金的账户会把真实收益虚增、把差额报成误报
        var comparable = result.Items.Where(i => i.Principal > 0).ToList();
        result.Principal = comparable.Sum(i => i.Principal);
        result.RealProfit = comparable.Sum(i => i.RealProfit);
        result.Variance = decimal.Round(comparable.Sum(i => i.Variance), 2, MidpointRounding.AwayFromZero);

        var skippedNote = skipped > 0 ? $"（{skipped} 个账户没记本金，未参与差额）" : "";
        result.Summary = result.Items.Count == 0
            ? "还没有持仓，没有可归因的收益"
            : Math.Abs(result.Variance) <= 1m
                ? $"浮动 {result.Unrealized:N0} + 已实现 {result.Realized:N0} + 分红 {result.Dividend:N0} 与真实收益对得上{skippedNote}"
                : $"三处合计 {result.TotalPnl:N0}，真实收益 {result.RealProfit:N0}，差 {result.Variance:N0} 元——有收支没进账{skippedNote}";

        return result;
    }

    #region 备份 / 恢复

    /// <summary>
    /// 导出账本（对象版）。**生产路径不要用它**：它把流式输出先写进 MemoryStream 再反序列化，
    /// 内存里仍会同时有整份 JSON 字节与整本 DTO。保留它只为让既有测试 / 内部调用拿到 DTO，
    /// 取数与写 JSON 的唯一实现是 <see cref="WriteExportAsync"/>，避免两套逻辑字段漂移。
    ///
    /// 默认 full（整本七表，能单独恢复）；传 sinceUtc 得到增量档（只带该时点之后新增的记录），
    /// 增量档**必须**用 merge 恢复，replace 会把 since 之前的历史删掉。持仓与现金是当前状态，
    /// 增量时仍取全量，否则恢复出来是个残缺账本。
    /// </summary>
    public async Task<StockLedgerExportDto> GetExportAsync(DateTime? sinceUtc = null, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await WriteExportAsync(ms, StockLedgerExportStyle.Api, sinceUtc, ct);
        ms.Position = 0;
        return await System.Text.Json.JsonSerializer.DeserializeAsync<StockLedgerExportDto>(ms, LedgerApiJson, ct)
               ?? new StockLedgerExportDto();
    }

    /// <summary>
    /// 备份文件的 JSON 口径：PascalCase + 缩进。**不要**改成 camelCase——
    /// 备份文件是给「人」和「别的脚本」读的，用最朴素的 JsonSerializer.Deserialize（大小写敏感）
    /// 读 PascalCase 能直接读出来，读 camelCase 会静默得到一堆空集合，比报错更难发现。
    /// </summary>
    public static System.Text.Json.JsonSerializerOptions LedgerFileJson => new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>HTTP 响应的 JSON 口径：camelCase，与页面其它接口保持一致（前端按 Web 默认读，两种都能读）</summary>
    public static System.Text.Json.JsonSerializerOptions LedgerApiJson => new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// 把账本直接写进目标流（HTTP 响应 / 备份文件）——取数与序列化是**同一份流式实现**：
    /// 七张表在 Serializable 事务里逐行写进 Utf8JsonWriter，内存不再随表大小增长。
    ///
    /// 两个例外如实说明：持仓与全量流水仍需读入内存，因为导出自体检
    /// （<see cref="BuildReconciliation"/>）要按 (账户,代码) 分组重放，没法逐行算；
    /// 其余五表（尤其按天膨胀的快照明细）逐行写。另外流式写入让事务持续时间与输出大小
    /// 成正比，大账本下写事务会比「先取完再写」占得久，换来的就是内存不再 O(全表)。
    ///
    /// 行对象交给 JsonSerializer 写，字段命名与 DateTime 格式自动跟 options 走，
    /// 不手写几十个字段名——手写最容易出现「新增字段忘了同步」的静默丢数据。
    /// 外层 15 个属性名按 style 转换；恢复端大小写不敏感，两种口径都能灌回来。
    /// </summary>
    public async Task<StockLedgerExportMeta> WriteExportAsync(
        Stream stream,
        StockLedgerExportStyle style = StockLedgerExportStyle.Api,
        DateTime? sinceUtc = null,
        CancellationToken ct = default)
    {
        var cutoff = sinceUtc?.ToUniversalTime() ?? DateTime.MinValue;
        var incremental = sinceUtc.HasValue;
        var isFile = style == StockLedgerExportStyle.File;
        var options = isFile ? LedgerFileJson : LedgerApiJson;
        string N(string name) => isFile ? name : System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name);

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        // SQLite WAL 下每条查询默认各取快照；整个写入过程包在一个事务里，
        // 否则可能导出「持仓是新的、流水是旧的」这种恢复后必炸的备份。
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        var holdingRows = await db.StockHoldings.AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct);
        var tradeRows = await db.StockTrades.AsNoTracking().OrderBy(x => x.Id).ToListAsync(ct);
        // 计划与持仓同属「当前状态」：不加 since 过滤，增量档也整段带上，否则恢复出来的增量档会显示成「没设计划」
        var planMap = (await db.StockHoldingPlans.AsNoTracking().ToListAsync(ct))
            .ToDictionary(p => (p.Code, p.Account ?? ""), p => p);
        var warnings = BuildExportWarnings(holdingRows, tradeRows, incremental, cutoff);
        var exportedAt = DateTime.Now;
        var counts = new Dictionary<string, int>();

        var writerOptions = new System.Text.Json.JsonWriterOptions
        {
            Indented = isFile,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        // 关键：writer 挂在 IBufferWriter 上，**不直接挂目标流**。
        // JsonSerializer.Serialize(writer, ...) 内部会调 writer.Flush()（同步），而 ASP.NET Core 的
        // Response.Body 默认 AllowSynchronousIO=false —— 直接挂流会抛
        // "Synchronous operations are disallowed"，且单测用 MemoryStream 不禁同步 IO，测不出来。
        // 现在 Flush 只写内存 buffer，我们再按批异步 WriteAsync 到目标流：真流式 + 全程无同步 IO。
        const int FlushThreshold = 64 * 1024;
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(FlushThreshold);
        await using var writer = new System.Text.Json.Utf8JsonWriter(buffer, writerOptions);

        async Task DrainAsync(bool force = false)
        {
            writer.Flush();   // 只把 writer 内部缓冲提交给 IBufferWriter，不碰目标流
            if (buffer.WrittenCount > 0 && (force || buffer.WrittenCount >= FlushThreshold))
            {
                await stream.WriteAsync(buffer.WrittenMemory, ct);
                buffer.Clear();
            }
        }

        async Task WriteRowAsync<TRow>(TRow row)
        {
            System.Text.Json.JsonSerializer.Serialize(writer, row, options);
            await DrainAsync();
        }

        async Task WriteValueAsync<T>(string property, T value)
        {
            writer.WritePropertyName(N(property));
            await WriteRowAsync(value);
        }

        // 已在内存的两张表（对账要用）用同步遍历；其余表用 IAsyncEnumerable 逐行读。
        async Task<int> WriteListAsync<TEntity, TRow>(string property, IEnumerable<TEntity> source, Func<TEntity, TRow> map)
        {
            writer.WritePropertyName(N(property));
            writer.WriteStartArray();
            var n = 0;
            foreach (var e in source) { await WriteRowAsync(map(e)); n++; }
            writer.WriteEndArray();
            await DrainAsync();
            return n;
        }

        async Task<int> WriteStreamAsync<TEntity, TRow>(
            string property, IAsyncEnumerable<TEntity> source, Func<TEntity, TRow> map)
        {
            writer.WritePropertyName(N(property));
            writer.WriteStartArray();
            var n = 0;
            await foreach (var e in source.WithCancellation(ct)) { await WriteRowAsync(map(e)); n++; }
            writer.WriteEndArray();
            await DrainAsync();
            return n;
        }

        writer.WriteStartObject();
        writer.WriteString(N("Source"), "baihua-stock-ledger");
        writer.WriteNumber(N("Version"), 1);
        await WriteValueAsync("ExportedAt", exportedAt);
        writer.WriteString(N("Mode"), incremental ? ExportModes.Incremental : ExportModes.Full);
        await WriteValueAsync("Since", incremental ? cutoff : (DateTime?)null);

        counts["holdings"] = await WriteListAsync("Holdings", holdingRows, h =>
        {
            planMap.TryGetValue((h.Code, h.Account ?? ""), out var plan);
            return new StockHoldingExportRow
            {
                Code = h.Code, Name = h.Name, Shares = h.Shares, CostPrice = h.CostPrice,
                OpenDate = h.OpenDate, Account = h.Account ?? "", Note = h.Note ?? "",
                PlanHoldUntil = plan?.HoldUntil,
                PlanTargetPrice = plan?.TargetPrice,
                PlanExitNote = string.IsNullOrWhiteSpace(plan?.ExitNote) ? null : plan!.ExitNote,
                CreatedAt = h.CreatedAt, UpdatedAt = h.UpdatedAt
            };
        });

        IEnumerable<StockTrade> exportTrades = incremental
            ? tradeRows.Where(t => t.CreatedAt >= cutoff)
            : tradeRows;
        counts["trades"] = await WriteListAsync("Trades", exportTrades, t => new StockTradeExportRow
        {
            Code = t.Code, Account = t.Account, Side = t.Side, Shares = t.Shares, Price = t.Price,
            Fee = t.Fee, RealizedPnl = t.RealizedPnl, TradeDate = t.TradeDate, Note = t.Note, CreatedAt = t.CreatedAt
        });

        counts["cashes"] = await WriteStreamAsync("Cashes",
            db.StockAccountCashes.AsNoTracking().OrderBy(x => x.Account).AsAsyncEnumerable(),
            c => new StockCashExportRow { Account = c.Account, Cash = c.Cash, UpdatedAt = c.UpdatedAt });

        counts["capitalFlows"] = await WriteStreamAsync("CapitalFlows",
            db.StockCapitalFlows.AsNoTracking().Where(x => x.CreatedAt >= cutoff)
                .OrderBy(x => x.Id).AsAsyncEnumerable(),
            f => new StockCapitalFlowExportRow
            {
                Account = f.Account, Type = f.Type, Amount = f.Amount, FlowDate = f.FlowDate,
                Note = f.Note, CreatedAt = f.CreatedAt
            });

        counts["snapshots"] = await WriteStreamAsync("Snapshots",
            db.StockDailySnapshots.AsNoTracking().Where(x => x.CreatedAt >= cutoff)
                .OrderBy(x => x.SnapshotDate).ThenBy(x => x.Account).AsAsyncEnumerable(),
            s => new StockSnapshotExportRow
            {
                SnapshotDate = s.SnapshotDate, Account = s.Account, HoldingCount = s.HoldingCount,
                CostValue = s.CostValue, MarketValue = s.MarketValue, Cash = s.Cash, Equity = s.Equity,
                Principal = s.Principal, RealProfit = s.RealProfit, CreatedAt = s.CreatedAt
            });

        counts["snapshotHoldings"] = await WriteStreamAsync("SnapshotHoldings",
            db.StockSnapshotHoldings.AsNoTracking().Where(x => x.CreatedAt >= cutoff)
                .OrderBy(x => x.SnapshotDate).ThenBy(x => x.Account).ThenBy(x => x.Code).AsAsyncEnumerable(),
            s => new StockSnapshotHoldingExportRow
            {
                SnapshotDate = s.SnapshotDate, Account = s.Account, Code = s.Code, Name = s.Name,
                Shares = s.Shares, CostPrice = s.CostPrice, Price = s.Price,
                MarketValue = s.MarketValue, CreatedAt = s.CreatedAt
            });

        counts["ruleSignals"] = await WriteStreamAsync("RuleSignals",
            db.StockRuleSignals.AsNoTracking().Where(x => x.CreatedAt >= cutoff)
                .OrderBy(x => x.SignalDate).ThenBy(x => x.Code).AsAsyncEnumerable(),
            s => new StockRuleSignalExportRow
            {
                SignalDate = s.SignalDate, Code = s.Code, Name = s.Name, Account = s.Account,
                Weight = s.Weight, Price = s.Price, Action = s.Action, Alert = s.Alert, CreatedAt = s.CreatedAt
            });

        var policyRow = await db.StockAllocationPolicies.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == 1, ct);
        await WriteValueAsync("Allocation", policyRow == null ? null : new StockAllocationPolicyExportRow
        {
            Principal = policyRow.Principal, TermYears = policyRow.TermYears,
            MaxDrawdownPct = policyRow.MaxDrawdownPct,
            StockPct = policyRow.StockPct, BondPct = policyRow.BondPct, CashPct = policyRow.CashPct,
            Note = policyRow.Note, UpdatedAt = policyRow.UpdatedAt
        });

        await WriteValueAsync("Fees", Fees);
        await WriteValueAsync("Counts", counts);
        await WriteValueAsync("Warnings", warnings);
        writer.WriteEndObject();

        await DrainAsync(force: true);
        await stream.FlushAsync(ct);
        await tx.CommitAsync(ct);

        return new StockLedgerExportMeta
        {
            Counts = counts,
            ExportedAt = exportedAt,
            Mode = incremental ? ExportModes.Incremental : ExportModes.Full,
            Since = incremental ? cutoff : null,
            Warnings = warnings
        };
    }

    /// <summary>导出文件的自体检与增量警示：流式与对象版共用同一份口径，避免两处文案分叉</summary>
    private static List<string> BuildExportWarnings(
        List<StockHolding> holdings, List<StockTrade> trades, bool incremental, DateTime cutoff)
    {
        var warnings = new List<string>();
        var recon = BuildReconciliation(holdings, trades);
        if (recon.DiffCount > 0)
        {
            var sample = recon.Items.Where(i => i.Status != "ok").Take(3)
                .Select(i => $"{i.Code} {i.Note}");
            warnings.Add($"导出自体检：{recon.Summary}（{string.Join("；", sample)}）；本备份仍可用，恢复后请先到「对账」面板核对这些条目");
        }
        if (incremental)
        {
            warnings.Insert(0,
                $"这是增量档：只含 {cutoff.ToLocalTime():yyyy-MM-dd HH:mm} 之后新增的记录，必须用 merge 恢复；" +
                "若用 replace，此前的流水/快照会被删掉。持仓与现金是当前状态，已按全量带上");
        }
        return warnings;
    }

    /// <summary>
    /// 从备份恢复账本。支持两种模式：replace（先清空七表再整体写入）、merge（保留库里已有数据，只补不冲突的部分，唯一键与流水签名重复的一律跳过、库里优先）。
    /// 必须 Confirm=true 才真正落地；未确认时只返回「将写入多少条 / 跳过多少条」，不在磁盘上动一个字。
    /// </summary>
    public Task<StockLedgerRestoreResult> RestoreAsync(StockLedgerRestoreRequest request, CancellationToken ct = default)
        => RunExclusiveAsync(() => RestoreCoreAsync(request, ct), ct);

    private async Task<StockLedgerRestoreResult> RestoreCoreAsync(StockLedgerRestoreRequest request, CancellationToken ct)
    {
        var result = new StockLedgerRestoreResult { Mode = request.Mode ?? "replace" };
        var ledger = request.Ledger;
        if (ledger == null)
            return FailRestore(result, "没有收到账本内容");
        if (!string.Equals(ledger.Source, "baihua-stock-ledger", StringComparison.Ordinal))
            return FailRestore(result, "这份 JSON 不是本系统的账本备份（缺少 source 标识），为安全起见不导入");
        if (ledger.Version is < 1 or > 1)
            return FailRestore(result, $"备份格式版本 {ledger.Version} 不认识，当前只支持 1");
        if (!string.Equals(result.Mode, "replace", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(result.Mode, "merge", StringComparison.OrdinalIgnoreCase))
            return FailRestore(result, $"不认识恢复模式「{result.Mode}」，只支持 replace（整本替换）与 merge（合并）");

        // 增量档只有「since 之后新增的记录」，replace 会先清空七表再灌——等于把历史删干净。
        // 这属于文件本身有歧义、用户又改不了的错，直接拒绝，别让人点一次恢复把账本弄丢。
        if (string.Equals(ledger.Mode, ExportModes.Incremental, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(result.Mode, "merge", StringComparison.OrdinalIgnoreCase))
        {
            var start = ledger.Since?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "未知时点";
            return FailRestore(result,
                $"这是一份增量备份（只含 {start} 之后新增的记录），只能用「合并」恢复；" +
                "用「整本替换」会把该时点之前的历史全部删掉。请改用 merge，或改用当时的全量备份");
        }

        // 先做去重与轻校验，宁可少写一条也不让唯一索引把人卡死
        var snapshots = (ledger.Snapshots ?? new()).GroupBy(s => (s.SnapshotDate, s.Account ?? ""))
            .Select(g => g.Last()).ToList();
        var snapshotHoldings = (ledger.SnapshotHoldings ?? new()).GroupBy(s => (s.SnapshotDate, s.Account ?? "", s.Code ?? ""))
            .Select(g => g.Last()).ToList();
        var holdings = (ledger.Holdings ?? new()).Where(h => h.Code?.Length == 6 && h.Shares > 0 && h.CostPrice > 0).ToList();
        var trades = (ledger.Trades ?? new()).ToList();
        var cashes = (ledger.Cashes ?? new()).GroupBy(c => c.Account ?? "").Select(g => g.Last()).ToList();
        var flows = (ledger.CapitalFlows ?? new()).ToList();
        var signals = (ledger.RuleSignals ?? new()).ToList();

        if (holdings.Count != (ledger.Holdings?.Count ?? 0))
            result.Warnings.Add($"{(ledger.Holdings?.Count ?? 0) - holdings.Count} 条持仓因代码/股数/成本价异常被跳过");
        if (snapshots.Count != (ledger.Snapshots?.Count ?? 0))
            result.Warnings.Add($"{ledger.Snapshots!.Count - snapshots.Count} 条重复快照被合并（同日期同账户只留最后一条）");
        if (snapshotHoldings.Count != (ledger.SnapshotHoldings?.Count ?? 0))
            result.Warnings.Add($"{ledger.SnapshotHoldings!.Count - snapshotHoldings.Count} 条重复快照明细被合并");
        if (cashes.Count != (ledger.Cashes?.Count ?? 0))
            result.Warnings.Add($"{ledger.Cashes!.Count - cashes.Count} 条重复账户现金被合并");

        var merge = string.Equals(result.Mode, "merge", StringComparison.OrdinalIgnoreCase);
        var onConflict = (request.OnConflict ?? "keep").Trim().ToLowerInvariant();
        if (onConflict is not ("keep" or "overwrite"))
            return FailRestore(result, $"不认识冲突策略「{request.OnConflict}」，只支持 keep（库里优先）与 overwrite（备份覆盖股数/成本/现金/总资产）");
        var overwrite = merge && onConflict == "overwrite";
        result.OnConflict = onConflict;
        var skipped = new Dictionary<string, int>
        {
            ["holdings"] = 0, ["trades"] = 0, ["cashes"] = 0, ["capitalFlows"] = 0,
            ["snapshots"] = 0, ["snapshotHoldings"] = 0, ["ruleSignals"] = 0
        };
        var overwritten = new Dictionary<string, int>
        {
            ["holdings"] = 0, ["cashes"] = 0, ["snapshots"] = 0
        };
        var conflicts = new List<StockLedgerConflictDto>();
        var overwriteHoldings = new List<(StockHolding Entity, StockHoldingExportRow Backup)>();
        var overwriteCashes = new List<(StockAccountCash Entity, StockCashExportRow Backup)>();
        var overwriteSnapshots = new List<(StockDailySnapshot Entity, StockSnapshotExportRow Backup)>();
        static string Num(decimal v) => v.ToString("0.########", CultureInfo.InvariantCulture);

        using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 库里现有数据：replace 要清掉（回显「换掉多少」），merge 用来去重（回显「跳过多少」）
        var oldHoldings = await db.StockHoldings.AsNoTracking().ToListAsync(ct);
        var oldTrades = await db.StockTrades.AsNoTracking().ToListAsync(ct);
        var oldCashes = await db.StockAccountCashes.AsNoTracking().ToListAsync(ct);
        var oldFlows = await db.StockCapitalFlows.AsNoTracking().ToListAsync(ct);
        var oldSnapshots = await db.StockDailySnapshots.AsNoTracking().ToListAsync(ct);
        var oldSnapshotHoldings = await db.StockSnapshotHoldings.AsNoTracking().ToListAsync(ct);
        var oldSignals = await db.StockRuleSignals.AsNoTracking().ToListAsync(ct);
        // 计划不单独统计条数（它摊平在持仓行里），但 replace 时必须一起清掉：
        // 留着就会出现「持仓换成了备份里的，计划还是上一本的」这种对不上的状态
        var oldPlans = await db.StockHoldingPlans.ToListAsync(ct);

        result.Replaced = new Dictionary<string, int>
        {
            ["holdings"] = oldHoldings.Count,
            ["trades"] = oldTrades.Count,
            ["cashes"] = oldCashes.Count,
            ["capitalFlows"] = oldFlows.Count,
            ["snapshots"] = oldSnapshots.Count,
            ["snapshotHoldings"] = oldSnapshotHoldings.Count,
            ["ruleSignals"] = oldSignals.Count
        };

        if (merge)
        {
            // 唯一键相同 = 同一条；值不同的字段列进 Conflicts。
            // keep（默认）库里优先、整行跳过；overwrite 只改非唯一键字段（Shares/CostPrice/Cash/Equity），不改键、不重复插入。
            var holdingByKey = oldHoldings.ToDictionary(h => ((h.Code ?? "").Trim(), (h.Account ?? "").Trim()));
            var cashByKey = oldCashes.ToDictionary(c => (c.Account ?? "").Trim());
            var snapshotByKey = oldSnapshots.ToDictionary(s => (s.SnapshotDate.Date, (s.Account ?? "").Trim()));
            var detailKeys = oldSnapshotHoldings.Select(s => (s.SnapshotDate.Date, (s.Account ?? "").Trim(), (s.Code ?? "").Trim())).ToHashSet();
            var signalKeys = oldSignals.Select(s => (s.SignalDate.Date, (s.Code ?? "").Trim(), (s.Account ?? "").Trim())).ToHashSet();
            var tradeSigs = oldTrades.Select(TradeSignature).ToHashSet(StringComparer.Ordinal);
            var flowSigs = oldFlows.Select(FlowSignature).ToHashSet(StringComparer.Ordinal);

            var keptHoldings = new List<StockHoldingExportRow>();
            foreach (var h in holdings)
            {
                var key = ((h.Code ?? "").Trim(), (h.Account ?? "").Trim());
                if (!holdingByKey.TryGetValue(key, out var old)) { keptHoldings.Add(h); continue; }
                var sharesDiff = old.Shares != h.Shares;
                var costDiff = old.CostPrice != h.CostPrice;
                if (sharesDiff || costDiff)
                {
                    var keyText = $"{key.Item2}|{key.Item1}";
                    if (sharesDiff) conflicts.Add(new StockLedgerConflictDto { Table = "holdings", Key = keyText, Field = "Shares", DbValue = Num(old.Shares), BackupValue = Num(h.Shares), Suggestion = onConflict });
                    if (costDiff) conflicts.Add(new StockLedgerConflictDto { Table = "holdings", Key = keyText, Field = "CostPrice", DbValue = Num(old.CostPrice), BackupValue = Num(h.CostPrice), Suggestion = onConflict });
                    if (overwrite) { overwriteHoldings.Add((old, h)); overwritten["holdings"]++; continue; }
                }
                skipped["holdings"]++;
            }
            holdings = keptHoldings;

            var keptCashes = new List<StockCashExportRow>();
            foreach (var c in cashes)
            {
                var key = (c.Account ?? "").Trim();
                if (!cashByKey.TryGetValue(key, out var old)) { keptCashes.Add(c); continue; }
                if (old.Cash != c.Cash)
                {
                    conflicts.Add(new StockLedgerConflictDto { Table = "cashes", Key = key, Field = "Cash", DbValue = Num(old.Cash), BackupValue = Num(c.Cash), Suggestion = onConflict });
                    if (overwrite) { overwriteCashes.Add((old, c)); overwritten["cashes"]++; continue; }
                }
                skipped["cashes"]++;
            }
            cashes = keptCashes;

            var keptSnapshots = new List<StockSnapshotExportRow>();
            foreach (var s in snapshots)
            {
                var key = (NormalizeDate(s.SnapshotDate), (s.Account ?? "").Trim());
                if (!snapshotByKey.TryGetValue(key, out var old)) { keptSnapshots.Add(s); continue; }
                if (old.Equity != s.Equity)
                {
                    conflicts.Add(new StockLedgerConflictDto { Table = "snapshots", Key = key.Item1.ToString("yyyy-MM-dd") + "|" + key.Item2, Field = "Equity", DbValue = Num(old.Equity), BackupValue = Num(s.Equity), Suggestion = onConflict });
                    if (overwrite) { overwriteSnapshots.Add((old, s)); overwritten["snapshots"]++; continue; }
                }
                skipped["snapshots"]++;
            }
            snapshots = keptSnapshots;

            var keptDetails = new List<StockSnapshotHoldingExportRow>();
            foreach (var s in snapshotHoldings)
            {
                if (detailKeys.Add((NormalizeDate(s.SnapshotDate), (s.Account ?? "").Trim(), (s.Code ?? "").Trim()))) keptDetails.Add(s);
                else skipped["snapshotHoldings"]++;
            }
            snapshotHoldings = keptDetails;

            var keptSignals = new List<StockRuleSignalExportRow>();
            foreach (var s in signals)
            {
                if (signalKeys.Add((NormalizeDate(s.SignalDate), (s.Code ?? "").Trim(), (s.Account ?? "").Trim()))) keptSignals.Add(s);
                else skipped["ruleSignals"]++;
            }
            signals = keptSignals;

            var keptTrades = new List<StockTradeExportRow>();
            foreach (var t in trades)
            {
                if (tradeSigs.Add(TradeSignatureOf(t))) keptTrades.Add(t);
                else skipped["trades"]++;
            }
            trades = keptTrades;

            var keptFlows = new List<StockCapitalFlowExportRow>();
            foreach (var f in flows)
            {
                if (flowSigs.Add(FlowSignatureOf(f))) keptFlows.Add(f);
                else skipped["capitalFlows"]++;
            }
            flows = keptFlows;

            result.Conflicts = conflicts;
            result.Overwritten = overwritten;
            var totalSkipped = skipped.Values.Sum();
            if (totalSkipped > 0)
                result.Warnings.Add("合并时跳过 " + totalSkipped + " 条与库里重复的数据（"
                    + string.Join("、", skipped.Where(kv => kv.Value > 0).Select(kv => kv.Key + " " + kv.Value))
                    + (overwrite ? "）；同键不同值的字段按备份覆盖" : "），库里的原有值优先"));
            if (conflicts.Count > 0)
                result.Warnings.Add($"发现 {conflicts.Count} 处同键不同值（{string.Join("、", conflicts.GroupBy(c => c.Table).Select(g => g.Key + " " + g.Count()))}），清单见 Conflicts；当前策略 {onConflict}");
        }

        result.Skipped = skipped;
        result.Counts = new Dictionary<string, int>
        {
            ["holdings"] = holdings.Count,
            ["trades"] = trades.Count,
            ["cashes"] = cashes.Count,
            ["capitalFlows"] = flows.Count,
            ["snapshots"] = snapshots.Count,
            ["snapshotHoldings"] = snapshotHoldings.Count,
            ["ruleSignals"] = signals.Count
        };

        if (!request.Confirm)
        {
            result.Success = true;
            var modeText = merge
                ? $"合并（冲突策略 {onConflict}：{(overwrite ? "同键不同值覆盖股数/成本/现金/总资产" : "库里已有的一律保留")}）"
                : "整本替换";
            result.Message = $"预检通过：{modeText}；将写入 {holdings.Count} 条持仓、{trades.Count} 条流水、{cashes.Count} 个账户现金、{flows.Count} 条出入金、{snapshots.Count} 条快照、{snapshotHoldings.Count} 条快照明细、{signals.Count} 条规则信号"
                + (merge ? $"，跳过 {skipped.Values.Sum()} 条重复、发现 {conflicts.Count} 处同键不同值" : "") + "。未确认，未改动任何数据。";
            return result;
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // overwrite：只改库内已有行的非唯一键字段，键本身与流水不动
        foreach (var (e, b) in overwriteHoldings) { e.Shares = b.Shares; e.CostPrice = b.CostPrice; e.UpdatedAt = DateTime.UtcNow; db.StockHoldings.Update(e); }
        foreach (var (e, b) in overwriteCashes) { e.Cash = b.Cash; e.UpdatedAt = DateTime.UtcNow; db.StockAccountCashes.Update(e); }
        foreach (var (e, b) in overwriteSnapshots) { e.Equity = b.Equity; db.StockDailySnapshots.Update(e); }

        if (!merge)
        {
            db.StockHoldings.RemoveRange(oldHoldings);
            db.StockTrades.RemoveRange(oldTrades);
            db.StockAccountCashes.RemoveRange(oldCashes);
            db.StockCapitalFlows.RemoveRange(oldFlows);
            db.StockDailySnapshots.RemoveRange(oldSnapshots);
            db.StockSnapshotHoldings.RemoveRange(oldSnapshotHoldings);
            db.StockRuleSignals.RemoveRange(oldSignals);
            db.StockHoldingPlans.RemoveRange(oldPlans);
            await db.SaveChangesAsync(ct);
        }

        db.StockHoldings.AddRange(holdings.Select(h => new StockHolding
        {
            Code = h.Code.Trim(), Name = h.Name ?? "", Shares = h.Shares, CostPrice = h.CostPrice,
            OpenDate = NormalizeDate(h.OpenDate), Account = (h.Account ?? "").Trim(), Note = h.Note ?? "",
            CreatedAt = h.CreatedAt, UpdatedAt = h.UpdatedAt
        }));
        db.StockTrades.AddRange(trades.Select(t => new StockTrade
        {
            Code = (t.Code ?? "").Trim(), Account = (t.Account ?? "").Trim(), Side = string.IsNullOrWhiteSpace(t.Side) ? "buy" : t.Side,
            Shares = t.Shares, Price = t.Price, Fee = t.Fee, RealizedPnl = t.RealizedPnl,
            TradeDate = NormalizeDate(t.TradeDate), Note = t.Note ?? "", CreatedAt = t.CreatedAt
        }));
        db.StockAccountCashes.AddRange(cashes.Select(c => new StockAccountCash
        {
            Account = (c.Account ?? "").Trim(), Cash = c.Cash, UpdatedAt = c.UpdatedAt
        }));
        db.StockCapitalFlows.AddRange(flows.Select(f => new StockCapitalFlow
        {
            Account = (f.Account ?? "").Trim(), Type = string.IsNullOrWhiteSpace(f.Type) ? "deposit" : f.Type,
            Amount = f.Amount, FlowDate = NormalizeDate(f.FlowDate), Note = f.Note ?? "", CreatedAt = f.CreatedAt
        }));
        db.StockDailySnapshots.AddRange(snapshots.Select(s => new StockDailySnapshot
        {
            SnapshotDate = NormalizeDate(s.SnapshotDate), Account = (s.Account ?? "").Trim(),
            HoldingCount = s.HoldingCount, CostValue = s.CostValue, MarketValue = s.MarketValue, Cash = s.Cash,
            Equity = s.Equity, Principal = s.Principal, RealProfit = s.RealProfit, CreatedAt = s.CreatedAt
        }));
        db.StockSnapshotHoldings.AddRange(snapshotHoldings.Select(s => new StockSnapshotHolding
        {
            SnapshotDate = NormalizeDate(s.SnapshotDate), Account = (s.Account ?? "").Trim(),
            Code = (s.Code ?? "").Trim(), Name = s.Name ?? "", Shares = s.Shares, CostPrice = s.CostPrice,
            Price = s.Price, MarketValue = s.MarketValue, CreatedAt = s.CreatedAt
        }));
        db.StockRuleSignals.AddRange(signals.Select(s => new StockRuleSignal
        {
            SignalDate = NormalizeDate(s.SignalDate), Code = (s.Code ?? "").Trim(), Name = s.Name ?? "",
            Account = (s.Account ?? "").Trim(), Weight = s.Weight, Price = s.Price,
            Action = string.IsNullOrWhiteSpace(s.Action) ? "hold" : s.Action, Alert = s.Alert ?? "", CreatedAt = s.CreatedAt
        }));

        // 计划摊平在持仓行里，三步：三个字段全空的行不造计划（老备份没有这三个字段，
        // 恢复出来就是「没设计划」，与「有计划但全空」是同一个意思）；
        // 只按真正落库的持仓算——merge 时被跳过、被 overwrite 的行不进 holdings，
        // 它们的计划也一并不动，跟「库里优先」这条规则保持一致；
        // 再按 (代码,账户) 去重，免得备份里的重复行撞唯一索引。
        var planRows = holdings
            .Where(h => h.PlanHoldUntil.HasValue || h.PlanTargetPrice.HasValue || !string.IsNullOrWhiteSpace(h.PlanExitNote))
            .GroupBy(h => ((h.Code ?? "").Trim(), (h.Account ?? "").Trim()))
            .Select(g => g.Last())
            .Select(h => new StockHoldingPlan
            {
                Code = (h.Code ?? "").Trim(), Account = (h.Account ?? "").Trim(),
                HoldUntil = h.PlanHoldUntil?.Date, TargetPrice = h.PlanTargetPrice,
                ExitNote = (h.PlanExitNote ?? "").Trim(),
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            })
            .ToList();
        if (planRows.Count > 0) db.StockHoldingPlans.AddRange(planRows);

        // 政策单只有一行、不进条数统计：备份里有就写回；老备份没有这一段则保持库里现状
        if (ledger.Allocation != null)
        {
            var pol = await db.StockAllocationPolicies.FirstOrDefaultAsync(x => x.Id == 1, ct);
            if (pol == null)
            {
                pol = new StockAllocationPolicy { Id = 1 };
                db.StockAllocationPolicies.Add(pol);
            }
            pol.Principal = ledger.Allocation.Principal;
            pol.TermYears = ledger.Allocation.TermYears;
            pol.MaxDrawdownPct = ledger.Allocation.MaxDrawdownPct;
            pol.StockPct = ledger.Allocation.StockPct;
            pol.BondPct = ledger.Allocation.BondPct;
            pol.CashPct = ledger.Allocation.CashPct;
            pol.Note = ledger.Allocation.Note ?? "";
            pol.UpdatedAt = ledger.Allocation.UpdatedAt == default ? DateTime.Now : ledger.Allocation.UpdatedAt;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        // 费率不在库里（是 JSON 设置文件），放到事务外单独写；失败不影响账本已恢复的事实
        if (_feeSettings != null && ledger.Fees != null)
        {
            try { _feeSettings.Save(ledger.Fees); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "恢复费率设置失败，账本已恢复");
                result.Warnings.Add("费率设置没写进去（账本本身已恢复）");
            }
        }

        result.Success = true;
        result.Applied = true;
        result.Message = merge
            ? $"已合并：保留库里原有 {result.Replaced.Values.Sum()} 条，写入 {result.Counts.Values.Sum()} 条，跳过 {result.Skipped.Values.Sum()} 条重复，覆盖 {result.Overwritten.Values.Sum()} 处同键不同值。"
            : $"已整本替换：清掉 {result.Replaced.Values.Sum()} 条旧数据，写入 {result.Counts.Values.Sum()} 条。";
        return result;
    }

    private static StockLedgerRestoreResult FailRestore(StockLedgerRestoreResult result, string message)
    {
        result.Success = false;
        result.Applied = false;
        result.Message = message;
        return result;
    }

    /// <summary>流水「同一笔」的判据：账户、代码、方向、数量、价格、费用、盈亏、日期、备注全一致</summary>
    private static string TradeSignature(string? code, string? account, string? side, decimal shares,
        decimal price, decimal fee, decimal realized, DateTime date, string? note)
        => $"{code?.Trim()}|{account?.Trim()}|{(string.IsNullOrWhiteSpace(side) ? "buy" : side).ToLowerInvariant()}|"
           + $"{shares:0.######}|{price:0.######}|{fee:0.######}|{realized:0.######}|{date.Date:yyyyMMdd}|{note?.Trim()}";

    private static string TradeSignature(StockTrade t)
        => TradeSignature(t.Code, t.Account, t.Side, t.Shares, t.Price, t.Fee, t.RealizedPnl, t.TradeDate, t.Note);

    private static string TradeSignatureOf(StockTradeExportRow t)
        => TradeSignature(t.Code, t.Account, t.Side, t.Shares, t.Price, t.Fee, t.RealizedPnl, t.TradeDate, t.Note);

    /// <summary>
    /// 成交导入去重签名：与 TradeSignature 同一组核心字段，价格按分取整容忍解析误差；
    /// 不含 Note/RealizedPnl（导入时由持仓成本推导，不能作为同一笔的判据），但必须含 Fee，
    /// 否则同日同价同量但费用不同的两笔真实成交会被误吞。
    /// </summary>
    private static string TradeImportSignature(string? code, string? account, string? side, decimal shares,
        decimal price, decimal fee, DateTime date)
        => $"{code?.Trim()}|{account?.Trim()}|{(string.IsNullOrWhiteSpace(side) ? "buy" : side).ToLowerInvariant()}|"
           + $"{shares:0.######}|{decimal.Round(price, 2, MidpointRounding.AwayFromZero):0.00}|{fee:0.######}|{date.Date:yyyyMMdd}";

    private static string TradeImportSignature(StockTrade t)
        => TradeImportSignature(t.Code, t.Account, t.Side, t.Shares, t.Price, t.Fee, t.TradeDate);

    private static string FlowSignature(string? account, string? type, decimal amount, DateTime date, string? note)
        => $"{account?.Trim()}|{(string.IsNullOrWhiteSpace(type) ? "deposit" : type).ToLowerInvariant()}|"
           + $"{amount:0.######}|{date.Date:yyyyMMdd}|{note?.Trim()}";

    private static string FlowSignature(StockCapitalFlow f)
        => FlowSignature(f.Account, f.Type, f.Amount, f.FlowDate, f.Note);

    private static string FlowSignatureOf(StockCapitalFlowExportRow f)
        => FlowSignature(f.Account, f.Type, f.Amount, f.FlowDate, f.Note);

    /// <summary>快照/交易日一律归一到当天 00:00（本地时间），跨时区备份也能对齐唯一键</summary>
    private static DateTime NormalizeDate(DateTime value) => value.Date;

    #endregion

    #region 写入

    /// <summary>录入持仓。同代码同账户重复录入按加权成本合并，不同账户分别建仓。</summary>
    public Task<StockMutationResult> AddAsync(StockHoldingRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => AddCoreAsync(req, ct), ct);

    private async Task<StockMutationResult> AddCoreAsync(StockHoldingRequest req, CancellationToken ct)
    {
        var code = (req.Code ?? "").Trim();
        var account = (req.Account ?? "").Trim();
        if (code.Length != 6 || !code.All(char.IsDigit))
            return Fail("股票代码必须是 6 位数字");
        if (req.Shares <= 0)
            return Fail("数量必须大于 0");
        // 交易单位按板块区分：主板 100 股整数倍、科创板 200 股起 1 股递增、北交所 100 股起 1 股递增
        var lotError = StockTradingUnit.Validate(req.Shares, code);
        if (lotError != null) return Fail(lotError);
        if (req.CostPrice <= 0)
            return Fail("成本价必须大于 0");

        using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 名称：优先用传入值，其次用行情接口补全
        var name = (req.Name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            try
            {
                var quotes = await _market.FetchQuotesAsync(new[] { code }, ct);
                name = quotes.FirstOrDefault(q => q.Code == code)?.Name ?? "";
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "补全名称失败: {Code}", code);
            }
        }

        // 多账户：同一代码在同一账户内合并，不同账户各自成行
        var existing = await db.StockHoldings.FirstOrDefaultAsync(h => h.Code == code && h.Account == account, ct);
        var before = existing != null ? StockCostLedger.State.From(existing) : StockCostLedger.State.Empty;

        // CostPrice 是券商口径的摊薄成本（含买入费用）。流水里倒推出净成交价，
        // 保证「净成交金额 + 费用 = 持仓成本金额」，事后归因不会把买入费算两遍。
        var amount = req.Shares * req.CostPrice;
        var fee = BuyFee(amount, code);
        var netPrice = req.Shares > 0 ? Math.Max(0m, (amount - fee) / req.Shares) : 0m;
        // 成本价由唯一入口推演：写入的 CostPrice 与 buy 流水被重放后的单价同源，
        // 不再另写一份加权平均算式。取整到 6 位，抹掉净成交价除不尽时的 decimal 尾差。
        var after = StockCostLedger.Apply(before, StockCostLedger.Buy(req.Shares, netPrice, fee));
        var newCost = decimal.Round(after.CostPrice, 6, MidpointRounding.AwayFromZero);
        var costNote = StockCostLedger.Describe(before, after, "买入");

        if (existing != null)
        {
            existing.Shares = after.Shares;
            existing.CostPrice = newCost;
            if (!string.IsNullOrWhiteSpace(name)) existing.Name = name;
            if (req.OpenDate.HasValue && req.OpenDate.Value < existing.OpenDate) existing.OpenDate = req.OpenDate.Value;
        }
        else
        {
            existing = new StockHolding
            {
                Code = code,
                Name = name,
                Shares = after.Shares,
                CostPrice = newCost,
                OpenDate = req.OpenDate ?? DateTime.Today,
                Account = account,
                Note = (req.Note ?? "").Trim(),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            db.StockHoldings.Add(existing);
        }

        db.StockTrades.Add(new StockTrade
        {
            Code = code,
            Account = account,
            Side = "buy",
            Shares = req.Shares,
            Price = netPrice,
            Fee = fee,
            TradeDate = req.OpenDate ?? DateTime.Today,
            Note = WithCostNote((req.Note ?? "").Trim(), costNote),
            CreatedAt = DateTime.UtcNow
        });

        // 已记账的账户里，买入自动扣现金（金额 = 持仓成本金额，含买入费用）；
        // 没记过现金的账户不动，避免凭空产生负现金。导入/修改持仓不扣，保持「导入是快照」的语义。
        await AdjustCashAsync(db, account, -amount, ct);
        await ApplyPlanAsync(db, req, code, account, null, ct);

        await db.SaveChangesAsync(ct);
        return new StockMutationResult { Success = true, Id = existing.Id, Message = $"已录入 {code} {req.Shares} 股 @ {req.CostPrice:F2}" };
    }

    /// <summary>修改持仓（数量/成本/账户/备注）；不支持改代码，换标的请删除后重录。</summary>
    public Task<StockMutationResult> UpdateAsync(int id, StockHoldingRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => UpdateCoreAsync(id, req, ct), ct);

    private async Task<StockMutationResult> UpdateCoreAsync(int id, StockHoldingRequest req, CancellationToken ct)
    {
        if (req.Shares <= 0) return Fail("数量必须大于 0");
        if (req.CostPrice <= 0) return Fail("成本价必须大于 0");

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var holding = await db.StockHoldings.FirstOrDefaultAsync(h => h.Id == id, ct);
        if (holding == null) return Fail("持仓不存在");

        // 修改是「按券商快照修正」，允许任意整数股（送股/配股/撤单后零股都要能改成真实数量）；
        // 只拦非整数，买入申报的交易单位在 AddAsync 与真实下单环节校验
        if (req.Shares != decimal.Truncate(req.Shares))
            return Fail($"数量必须是整数股（当前 {req.Shares}）");

        // 多账户：改账户时需确认目标账户没有同代码持仓（联合唯一键约束）
        var account = (req.Account ?? holding.Account).Trim();
        if (!string.Equals(account, holding.Account, StringComparison.Ordinal))
        {
            var clash = await db.StockHoldings.AnyAsync(
                h => h.Code == holding.Code && h.Account == account && h.Id != id, ct);
            if (clash) return Fail($"账户「{account}」已存在 {holding.Code} 的持仓，不能重复");
        }

        // 成本状态由唯一入口给出；adjust 事件同时驱动「写什么流水」与「重放会算出什么」。
        var before = StockCostLedger.State.From(holding);
        var after = new StockCostLedger.State(req.Shares, req.Shares * req.CostPrice);
        var adjust = StockCostLedger.Adjust(after.Shares - before.Shares, after.TotalCost - before.TotalCost);
        var costNote = StockCostLedger.Describe(before, after, "按券商快照修正");

        var oldShares = before.Shares;
        var oldAccount = holding.Account;

        holding.Shares = req.Shares;
        holding.CostPrice = req.CostPrice;
        holding.Account = account;
        holding.Note = (req.Note ?? holding.Note).Trim();
        if (req.OpenDate.HasValue) holding.OpenDate = req.OpenDate.Value;

        // 改动股数 / 成本价 / 账户都要留「台账修正」流水：否则持仓台账与流水会静默漂移。
        // 尤其「只改成本价、股数不变」——旧实现完全不写流水，对账只能回一句
        // 「手工改过成本价，流水不会跟着变」，等于承认两套账修不回来。
        var accountChanged = !string.Equals(account, oldAccount, StringComparison.Ordinal);
        if (accountChanged)
        {
            // 账户变了：老账户出一笔「转出」把成本总额归零，新账户进一笔「转入」，两边账都能对上
            var outFields = StockCostLedger.ToAdjustFields(
                StockCostLedger.Adjust(-before.Shares, -before.TotalCost));
            var inFields = StockCostLedger.ToAdjustFields(
                StockCostLedger.Adjust(after.Shares, after.TotalCost));
            db.StockTrades.Add(new StockTrade
            {
                Code = holding.Code,
                Account = oldAccount,
                Side = "adjust",
                Shares = outFields.Shares,
                Price = outFields.Price,
                Fee = 0m,
                RealizedPnl = 0m,
                TradeDate = DateTime.Today,
                Note = WithCostNote($"台账修正：账户「{oldAccount}」→「{account}」转出（非成交）", costNote),
                CreatedAt = DateTime.UtcNow
            });
            db.StockTrades.Add(new StockTrade
            {
                Code = holding.Code,
                Account = account,
                Side = "adjust",
                Shares = inFields.Shares,
                Price = inFields.Price,
                Fee = 0m,
                RealizedPnl = 0m,
                TradeDate = DateTime.Today,
                Note = WithCostNote($"台账修正：账户「{oldAccount}」→「{account}」转入（非成交）", costNote),
                CreatedAt = DateTime.UtcNow
            });
        }
        else if (adjust.Shares != 0m || adjust.CostDelta != 0m)
        {
            // Shares==0 是纯改成本价：ToAdjustFields 会把 Price 写成「成本总额增量」，
            // FromTrade 重放时按同一约定还原，股数不动、成本总额跟着变。
            var fields = StockCostLedger.ToAdjustFields(adjust);
            db.StockTrades.Add(new StockTrade
            {
                Code = holding.Code,
                Account = account,
                Side = "adjust",
                Shares = fields.Shares,
                Price = fields.Price,
                Fee = 0m,
                RealizedPnl = 0m,
                TradeDate = DateTime.Today,
                Note = WithCostNote(
                    adjust.Shares == 0m
                        ? "台账修正：按券商快照只改成本价（股数不变，Price 为成本总额增量）"
                        : $"台账修正：{oldShares:N0} → {req.Shares:N0} 股（非成交，按券商快照对齐）",
                    costNote),
                CreatedAt = DateTime.UtcNow
            });
        }

        await ApplyPlanAsync(db, req, holding.Code, account, oldAccount, ct);

        await db.SaveChangesAsync(ct);
        return new StockMutationResult { Success = true, Id = holding.Id, Message = "已更新" };
    }

    /// <summary>
    /// 写入持仓计划（仅当请求带 UpdatePlan）。
    /// 三项全空 = 删除计划行；账户发生迁移时把老账户的计划一起搬过去，
    /// 否则「换个券商」就会看不见当初写的退出条件。
    /// </summary>
    private static async Task ApplyPlanAsync(
        FamilyDbContext db, StockHoldingRequest req, string code, string account, string? oldAccount, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(oldAccount) && !string.Equals(oldAccount, account, StringComparison.Ordinal))
        {
            var stale = await db.StockHoldingPlans
                .FirstOrDefaultAsync(p => p.Code == code && p.Account == oldAccount, ct);
            if (stale != null)
            {
                var clash = await db.StockHoldingPlans.AnyAsync(p => p.Code == code && p.Account == account, ct);
                if (clash) db.StockHoldingPlans.Remove(stale);
                else stale.Account = account;
            }
        }

        if (!req.UpdatePlan) return;

        var hasAny = req.PlanHoldUntil.HasValue
                     || req.PlanTargetPrice.HasValue
                     || !string.IsNullOrWhiteSpace(req.PlanExitNote);

        var existing = await db.StockHoldingPlans
            .FirstOrDefaultAsync(p => p.Code == code && p.Account == account, ct);

        if (!hasAny)
        {
            if (existing != null) db.StockHoldingPlans.Remove(existing);
            return;
        }

        if (existing == null)
        {
            existing = new StockHoldingPlan { Code = code, Account = account, CreatedAt = DateTime.UtcNow };
            db.StockHoldingPlans.Add(existing);
        }

        existing.HoldUntil = req.PlanHoldUntil?.Date;
        existing.TargetPrice = req.PlanTargetPrice;
        existing.ExitNote = (req.PlanExitNote ?? "").Trim();
        existing.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>卖出登记：按 (代码, 账户) 定位持仓，扣减数量、写流水、算已实现盈亏；清零后删除持仓行。</summary>
    public Task<StockMutationResult> SellAsync(StockSellRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => SellCoreAsync(req, ct), ct);

    private async Task<StockMutationResult> SellCoreAsync(StockSellRequest req, CancellationToken ct)
    {
        var code = (req.Code ?? "").Trim();
        var account = (req.Account ?? "").Trim();
        if (req.Shares <= 0) return Fail("卖出数量必须大于 0");
        // 买入要求整手，卖出不要求：A 股允许卖出零股（送股、配股、历史余量），
        // 按 100 整数倍拦截会让导入来的零股永远卖不掉、清不干净。
        if (req.Price <= 0) return Fail("卖出价必须大于 0");
        if (req.Fee is < 0) return Fail("费用不能为负数");

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        // 只读快照：真正的扣减走下面的条件 UPDATE，避免「读到 1000 股、两个请求各卖 600」的丢失更新
        var holding = await db.StockHoldings.AsNoTracking()
            .FirstOrDefaultAsync(h => h.Code == code && h.Account == account, ct);
        if (holding == null)
        {
            // 同一代码跨多个账户持有时，不指定账户就会「找不到持仓」，给出可执行的提示而不是空账户名
            var others = await db.StockHoldings.Where(h => h.Code == code).Select(h => h.Account).ToListAsync(ct);
            if (account.Length == 0 && others.Count > 0)
                return Fail($"{code} 在账户「{string.Join("、", others)}」持有，卖出时请指定账户");
            return Fail($"{code} 不在账户「{account}」的持仓中");
        }
        if (req.Shares > holding.Shares) return Fail($"卖出数量超过持仓（当前 {holding.Shares} 股）");

        var fee = req.Fee ?? SellFee(req.Shares * req.Price, holding.Code);
        var realized = (req.Price - holding.CostPrice) * req.Shares - fee;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // 条件扣减：WHERE 带 Shares >= 本次卖出量，由数据库在更新那一刻判定。
        // 并发下第二个请求会看到已被扣过的余额，条件不成立 → affected = 0，不会超卖。
        var affected = await db.StockHoldings
            .Where(h => h.Id == holding.Id && h.Shares >= req.Shares)
            .ExecuteUpdateAsync(s => s
                .SetProperty(h => h.Shares, h => h.Shares - req.Shares)
                .SetProperty(h => h.UpdatedAt, DateTime.UtcNow), ct);
        if (affected == 0)
        {
            await tx.RollbackAsync(ct);
            return Fail($"{code} 持仓已被其他操作修改（可能刚刚卖出或导入过），请刷新后重试");
        }

        var remaining = await db.StockHoldings
            .Where(h => h.Id == holding.Id)
            .Select(h => h.Shares)
            .FirstAsync(ct);
        if (remaining <= 0)
            await db.StockHoldings.Where(h => h.Id == holding.Id).ExecuteDeleteAsync(ct);

        db.StockTrades.Add(new StockTrade
        {
            Code = code,
            Account = holding.Account,
            Side = "sell",
            Shares = req.Shares,
            Price = req.Price,
            Fee = fee,
            RealizedPnl = realized,
            TradeDate = req.TradeDate ?? DateTime.Today,
            Note = (req.Note ?? "").Trim(),
            CreatedAt = DateTime.UtcNow
        });

        // 已记账的账户里，卖出净额自动回到现金（成交金额 − 费用）
        await AdjustCashAsync(db, holding.Account, req.Shares * req.Price - fee, ct);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new StockMutationResult
        {
            Success = true,
            Message = $"已卖出 {req.Shares} 股，本次实现盈亏 {realized:F2} 元（含费用 {fee:F2}）"
        };
    }

    public Task<StockMutationResult> DeleteAsync(int id, CancellationToken ct = default)
        => RunExclusiveAsync(() => DeleteCoreAsync(id, ct), ct);

    private async Task<StockMutationResult> DeleteCoreAsync(int id, CancellationToken ct)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var holding = await db.StockHoldings.FirstOrDefaultAsync(h => h.Id == id, ct);
        if (holding == null) return Fail("持仓不存在");

        // 删行同时记一笔反向「台账修正」，否则流水里留着买入、台账里没有持仓，
        // 对账永远差一条，且「已实现盈亏」会凭空少掉一段成本。
        var before = StockCostLedger.State.From(holding);
        var fields = StockCostLedger.ToAdjustFields(
            StockCostLedger.Adjust(-before.Shares, -before.TotalCost));
        db.StockTrades.Add(new StockTrade
        {
            Code = holding.Code,
            Account = holding.Account,
            Side = "adjust",
            Shares = fields.Shares,
            Price = fields.Price,
            Fee = 0m,
            RealizedPnl = 0m,
            TradeDate = DateTime.Today,
            Note = "台账修正：删除持仓记录（非成交）",
            CreatedAt = DateTime.UtcNow
        });

        // 计划跟着持仓走：留着会在同代码再买入时显示上一轮的「计划持到 2026-06」，
        // 那比没有计划更容易误导
        var plan = await db.StockHoldingPlans
            .FirstOrDefaultAsync(p => p.Code == holding.Code && p.Account == holding.Account, ct);
        if (plan != null) db.StockHoldingPlans.Remove(plan);

        db.StockHoldings.Remove(holding);
        await db.SaveChangesAsync(ct);
        return new StockMutationResult { Success = true, Message = "已删除" };
    }

    /// <summary>
    /// 粘贴导入：把券商客户端「资金股票」列表整块粘进来，解析成持仓快照。
    /// 只覆盖数量与成本价，不生成交易流水（成本以券商对账单为准）。
    /// </summary>
    public Task<StockImportResult> ImportAsync(StockImportRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => ImportCoreAsync(req, ct), ct);

    private async Task<StockImportResult> ImportCoreAsync(StockImportRequest req, CancellationToken ct)
    {
        var (rows, errors) = StockImportParser.Parse(req.Text);
        var warnings = new List<string>();
        // 券商持仓可能含送股/卖出后零股：仍按原样导入，但显式提示，与手工录入的交易单位校验区分开
        foreach (var row in rows)
        {
            var lotError = StockTradingUnit.Validate(row.Shares, row.Code);
            if (lotError != null)
                warnings.Add($"{row.Code}：{row.Shares:N0} 股不符合交易单位（{StockTradingUnit.Rule(row.Code)}）——券商数据可能是送股/零股，已按原样导入；卖出不受此限制");
        }
        if (rows.Count == 0)
        {
            return new StockImportResult
            {
                Success = false,
                Message = "没有解析到有效数据。请确认复制的是「资金股票」列表（含表头），且行内列之间是 Tab 或多空格分隔",
                Errors = errors,
                Warnings = warnings
            };
        }

        var account = (req.Account ?? "").Trim();
        using var db = await _dbFactory.CreateDbContextAsync(ct);

        var codes = rows.Select(r => r.Code).ToList();

        // 同代码已在其他账户持有：本次导入会在新账户下再建一条，页面显示两只、总敞口翻倍。
        // 多券商同票是合法场景，但必须显式提示，否则用户会以为导入没生效或仓位被放大。
        var otherAccounts = await db.StockHoldings
            .Where(h => codes.Contains(h.Code) && h.Account != account)
            .Select(h => new { h.Code, h.Account })
            .ToListAsync(ct);
        foreach (var o in otherAccounts)
        {
            var other = string.IsNullOrEmpty(o.Account) ? "未指定" : o.Account;
            var self = string.IsNullOrEmpty(account) ? "未指定" : account;
            warnings.Add($"{o.Code} 已在账户「{other}」持有，本次将另建一条「{self}」记录（合计敞口会翻倍）；若应合并，请把账户填成一致");
        }

        // 覆盖导入要删的代码：先查出来，预测差异与真正删除用同一份数据
        var stale = req.Replace && account.Length > 0
            ? await db.StockHoldings
                .Where(h => h.Account == account && !codes.Contains(h.Code))
                .ToListAsync(ct)
            : new List<StockHolding>();

        // 多账户：按 (代码, 账户) 匹配；同代码不同账户各自成行，可共存
        var existing = await db.StockHoldings
            .Where(h => rows.Select(r => r.Code).Contains(h.Code))
            .ToListAsync(ct);
        // 防御历史脏数据（唯一键建立前的重复行）：分组取首条，避免 ToDictionary 直接抛异常
        var byKey = existing
            .GroupBy(h => (h.Code, h.Account ?? ""))
            .ToDictionary(g => g.Key, g => g.First());

        // 差异预览：新增 / 更新 / 不变 / 删除
        var added = 0;
        var updated = 0;
        var unchanged = 0;
        foreach (var row in rows)
        {
            if (byKey.TryGetValue((row.Code, account), out var cur))
            {
                if (cur.Shares == row.Shares && cur.CostPrice == row.CostPrice) unchanged++;
                else updated++;
            }
            else added++;
        }

        if (req.DryRun)
        {
            return new StockImportResult
            {
                Success = true,
                DryRun = true,
                Skipped = errors.Count,
                Added = added,
                Updated = updated,
                Removed = stale.Count,
                Unchanged = unchanged,
                Errors = errors,
                Warnings = warnings,
                Rows = rows,
                Message = $"预览（未写库）：新增 {added} 条、更新 {updated} 条、删除 {stale.Count} 条、不变 {unchanged} 条"
            };
        }

        // 删除+新增必须原子化，中途失败不能留下半份账本
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (stale.Count > 0)
        {
            // 覆盖语义 = 账户快照，但只删「本次没出现的代码」，出现的代码走 upsert：
            // 否则每天覆盖导入都会把长期持仓的 OpenDate 重置成当天，持有期/年化全部失真。
            // 删除必须先落库：否则下面的按代码查询会从数据库读回刚标记删除的实体，
            // upsert 命中 Deleted 状态实例，SaveChanges 仍发 DELETE，导致导入行被误删。
            db.StockHoldings.RemoveRange(stale);
            await db.SaveChangesAsync(ct);
        }

        var imported = 0;
        foreach (var row in rows)
        {
            if (byKey.TryGetValue((row.Code, account), out var holding))
            {
                holding.Shares = row.Shares;
                holding.CostPrice = row.CostPrice;
                if (!string.IsNullOrWhiteSpace(row.Name)) holding.Name = row.Name;
                holding.Account = account;
                imported++;
            }
            else
            {
                db.StockHoldings.Add(new StockHolding
                {
                    Code = row.Code,
                    Name = row.Name,
                    Shares = row.Shares,
                    CostPrice = row.CostPrice,
                    OpenDate = DateTime.Today,
                    Account = account,
                    Note = "粘贴导入",
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
                imported++;
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var scope = req.Replace
            ? (account.Length > 0 ? $"（已按账户「{account}」覆盖：本次未出现的代码已移除，同代码保留原建仓日）" : "（未指定账户，未覆盖任何原有持仓）")
            : "（同一代码按导入值更新）";
        return new StockImportResult
        {
            Success = true,
            Imported = imported,
            Skipped = errors.Count,
            Added = added,
            Updated = updated,
            Removed = stale.Count,
            Unchanged = unchanged,
            Errors = errors,
            Warnings = warnings,
            Rows = rows,
            Message = $"已导入 {imported} 条持仓（新增 {added} / 更新 {updated} / 删除 {stale.Count}）" + scope
        };
    }

    /// <summary>
    /// 成交明细导入：把券商「成交」列表粘进来，按笔落流水并同步持仓与现金。
    /// 与「持仓导入」的分工：持仓导入只对齐数量/成本、不生成流水；这里生成流水，因此能长期积累成本构成。
    /// 同一笔（账户+代码+日期+方向+股数+价格按分取整+费用）视为重复，跳过不重复落账。
    /// </summary>
    public Task<StockTradeImportResult> ImportTradesAsync(StockTradeImportRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => ImportTradesCoreAsync(req, ct), ct);

    private async Task<StockTradeImportResult> ImportTradesCoreAsync(StockTradeImportRequest req, CancellationToken ct)
    {
        var result = new StockTradeImportResult { DryRun = req.DryRun };
        var account = (req.Account ?? "").Trim();
        var (rows, errors) = StockTradeParser.Parse(req.Text);
        result.Errors.AddRange(errors);

        if (rows.Count == 0)
        {
            result.Success = false;
            result.Message = errors.Count > 0
                ? $"没有可导入的成交行（{errors.Count} 行解析失败）"
                : "没有识别到成交行，请确认已粘贴「成交明细」而不是「持仓」";
            return result;
        }

        using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 已存在流水：用于去重（同一天同一笔重复粘贴不该记两遍）
        var codes = rows.Select(r => r.Code).Distinct().ToList();
        var existingTrades = await db.StockTrades
            .Where(t => t.Account == account && codes.Contains(t.Code))
            .ToListAsync(ct);
        var existingSigs = existingTrades.Select(TradeImportSignature).ToHashSet(StringComparer.Ordinal);
        var holdings = await db.StockHoldings
            .Where(h => h.Account == account && codes.Contains(h.Code))
            .ToListAsync(ct);

        await using var tx = req.DryRun ? null : await db.Database.BeginTransactionAsync(ct);

        // 同一次导入内也要按时间顺序处理，否则先卖后买会判「持仓不足」
        foreach (var row in rows.OrderBy(r => r.TradeDate).ThenBy(r => r.LineNo))
        {
            var fee = row.Fee ?? (row.Side == "buy"
                ? BuyFee(row.Shares * row.Price, row.Code)
                : SellFee(row.Shares * row.Price, row.Code));
            var sig = TradeImportSignature(row.Code, account, row.Side, row.Shares, row.Price, fee, row.TradeDate);
            if (existingSigs.Contains(sig))
            {
                result.Skipped++;
                result.Rows.Add(new StockTradeImportRowResult
                {
                    LineNo = row.LineNo, Code = row.Code, Side = row.Side,
                    Shares = row.Shares, Price = row.Price,
                    Status = "skipped", Message = "同一天已有相同方向的同价同量成交，视为重复粘贴"
                });
                continue;
            }

            var holding = holdings.FirstOrDefault(h => h.Code == row.Code && h.Account == account);
            var rowResult = new StockTradeImportRowResult
            {
                LineNo = row.LineNo, Code = row.Code, Side = row.Side,
                Shares = row.Shares, Price = row.Price
            };

            if (row.Side == "buy")
            {
                var totalCost = row.Shares * row.Price + fee;
                // 与 AddAsync / 对账重放共用同一份成本推演，不再另写加权平均算式
                var before = holding != null ? StockCostLedger.State.From(holding) : StockCostLedger.State.Empty;
                var after = StockCostLedger.Apply(before, StockCostLedger.Buy(row.Shares, row.Price, fee));
                var newCost = decimal.Round(after.CostPrice, 6, MidpointRounding.AwayFromZero);
                if (holding != null)
                {
                    holding.CostPrice = newCost;
                    holding.Shares = after.Shares;
                    holding.UpdatedAt = DateTime.UtcNow;
                    rowResult.Message = $"加仓 {row.Shares:N0} 股，成本价重算为 {holding.CostPrice:F2}";
                }
                else
                {
                    holding = new StockHolding
                    {
                        Code = row.Code,
                        Name = "",
                        Shares = after.Shares,
                        CostPrice = newCost,
                        OpenDate = row.TradeDate,
                        Account = account,
                        Note = "成交明细导入",
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    };
                    db.StockHoldings.Add(holding);
                    holdings.Add(holding);
                    rowResult.Message = $"建仓 {row.Shares:N0} 股，成本价 {holding.CostPrice:F2}";
                }

                await AdjustCashAsync(db, account, -totalCost, ct);
            }
            else
            {
                if (holding == null)
                {
                    result.Rejected++;
                    rowResult.Status = "rejected";
                    rowResult.Message = $"卖出 {row.Shares:N0} 股，但账户「{account}」没有 {row.Code} 持仓（先导入持仓或补一笔买入）";
                    result.Rows.Add(rowResult);
                    continue;
                }
                if (holding.Shares < row.Shares)
                {
                    result.Rejected++;
                    rowResult.Status = "rejected";
                    rowResult.Message = $"卖出 {row.Shares:N0} 股超过持仓 {holding.Shares:N0} 股（请先导入更早的买入）";
                    result.Rows.Add(rowResult);
                    continue;
                }
                var realized = (row.Price - holding.CostPrice) * row.Shares - fee;
                holding.Shares -= row.Shares;
                holding.UpdatedAt = DateTime.UtcNow;
                rowResult.Message = $"卖出 {row.Shares:N0} 股，实现盈亏 {realized:F2}";
                if (holding.Shares <= 0) holdings.Remove(holding);
                await AdjustCashAsync(db, account, row.Shares * row.Price - fee, ct);
                result.Rows.Add(rowResult);
                result.Applied++;
                db.StockTrades.Add(new StockTrade
                {
                    Code = row.Code, Account = account, Side = "sell",
                    Shares = row.Shares, Price = row.Price, Fee = fee, RealizedPnl = realized,
                    TradeDate = row.TradeDate, Note = "成交明细导入", CreatedAt = DateTime.UtcNow
                });
                existingSigs.Add(sig);
                continue;
            }

            rowResult.Status = "applied";
            result.Rows.Add(rowResult);
            result.Applied++;
            db.StockTrades.Add(new StockTrade
            {
                Code = row.Code, Account = account, Side = "buy",
                Shares = row.Shares, Price = row.Price, Fee = fee, RealizedPnl = 0m,
                TradeDate = row.TradeDate, Note = "成交明细导入", CreatedAt = DateTime.UtcNow
            });
            existingSigs.Add(sig);
        }

        if (req.DryRun)
        {
            result.Message = $"预览（未写库）：将记 {result.Applied} 笔成交、跳过 {result.Skipped} 笔重复、拒 {result.Rejected} 笔" +
                             (errors.Count > 0 ? $"；{errors.Count} 行解析失败" : "");
            return result;
        }

        if (result.Applied > 0)
        {
            await db.SaveChangesAsync(ct);
            await tx!.CommitAsync(ct);
        }
        else
        {
            await db.SaveChangesAsync(ct);   // no-op 时也保持会话一致
            await tx!.RollbackAsync(ct);
        }

        // 新建持仓的名称留空：走一次行情补全，失败不影响导入结果
        foreach (var h in holdings.Where(h => string.IsNullOrWhiteSpace(h.Name)))
        {
            try
            {
                var q = await _market.FetchQuotesAsync(new[] { h.Code }, ct);
                var name = q.FirstOrDefault(x => x.Code == h.Code)?.Name ?? "";
                if (!string.IsNullOrWhiteSpace(name))
                {
                    h.Name = name;
                    await db.SaveChangesAsync(ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "导入成交后补全名称失败: {Code}", h.Code);
            }
        }

        result.Message = $"已导入 {result.Applied} 笔成交（跳过重复 {result.Skipped}、拒绝 {result.Rejected}）" +
                         (errors.Count > 0 ? $"；{errors.Count} 行解析失败见错误列表" : "");
        return result;
    }

    /// <summary>
    /// 送股 / 转增 / 配股登记：股数增加，成本价重算。
    /// 送股（Price=0）：成本总额不变 → 成本价被摊薄；不花钱，现金不动。
    /// 配股（Price&gt;0）：花费 = 认购数量 × 配股价 计入成本，并从「已记现金」的账户里扣（无现金记录则不动）。
    /// 送股/配股都可能产生零股，所以这里不校验交易单位。
    /// </summary>
    public Task<StockMutationResult> RecordBonusAsync(StockBonusRequest req, CancellationToken ct = default)
        => RunExclusiveAsync(() => RecordBonusCoreAsync(req, ct), ct);

    private async Task<StockMutationResult> RecordBonusCoreAsync(StockBonusRequest req, CancellationToken ct)
    {
        var code = (req.Code ?? "").Trim();
        var account = (req.Account ?? "").Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^[0-9]{6}$")) return Fail("股票代码须为 6 位数字");
        if (req.Shares <= 0) return Fail("新增股数必须大于 0");
        if (req.Shares != decimal.Truncate(req.Shares)) return Fail("新增股数必须是整数股");
        if (req.Price < 0) return Fail("配股价不能为负数");
        if (req.Shares > 10_000_000m) return Fail("新增股数过大，请确认单位是股");

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var holding = await db.StockHoldings.FirstOrDefaultAsync(h => h.Code == code && h.Account == account, ct);
        if (holding == null)
        {
            var others = await db.StockHoldings.Where(h => h.Code == code).Select(h => h.Account).ToListAsync(ct);
            if (account.Length == 0 && others.Count > 0)
                return Fail($"{code} 在账户「{string.Join("、", others)}」持有，登记送股/配股时请指定账户");
            return Fail($"{code} 不在账户「{account}」的持仓中，请先录入持仓");
        }

        var isRights = req.Price > 0;
        // 送股（成本总额不变）/ 配股（认购花费进成本）都由唯一入口推演，
        // 写出的 bonus/rights 流水被 FromTrade 还原后必须得到同一个状态。
        var before = StockCostLedger.State.From(holding);
        var bonusEvent = isRights
            ? StockCostLedger.Rights(req.Shares, req.Price)
            : StockCostLedger.Bonus(req.Shares);
        var after = StockCostLedger.Apply(before, bonusEvent);
        var oldShares = before.Shares;
        var newShares = after.Shares;
        var costNote = StockCostLedger.Describe(before, after,
            isRights ? "配股（认购花费进成本）" : "送股/转增（成本总额不变，摊薄单价）");

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        holding.Shares = newShares;
        holding.CostPrice = decimal.Round(after.CostPrice, 6, MidpointRounding.AwayFromZero);
        holding.UpdatedAt = DateTime.UtcNow;

        db.StockTrades.Add(new StockTrade
        {
            Code = code,
            Account = account,
            Side = isRights ? "rights" : "bonus",
            Shares = req.Shares,
            Price = isRights ? req.Price : 0m,
            Fee = 0m,
            RealizedPnl = 0m,
            TradeDate = req.TradeDate ?? DateTime.Today,
            Note = WithCostNote(
                string.IsNullOrWhiteSpace(req.Note)
                    ? (isRights ? $"配股 {req.Shares:N0} 股 @ {req.Price:F2}（扣款计入成本）" : $"送股/转增 {req.Shares:N0} 股（成本总额不变，成本价摊薄）")
                    : req.Note.Trim(),
                costNote),
            CreatedAt = DateTime.UtcNow
        });

        if (isRights)
            await AdjustCashAsync(db, account, -(req.Shares * req.Price), ct);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var kind = isRights ? "配股" : "送股/转增";
        var acc = account.Length > 0 ? $"账户「{account}」" : "默认账户";
        return new StockMutationResult
        {
            Success = true,
            Id = holding.Id,
            Message = $"已登记 {code} {kind} {req.Shares:N0} 股（{acc}）：{oldShares:N0} → {newShares:N0} 股，成本价 {before.CostPrice:F2} → {holding.CostPrice:F2}"
        };
    }

    #endregion

    #region 费用估算

    /// <summary>买入费用（按当前费率设置）：佣金 max(费率×金额, 最低佣金) + 过户费</summary>
    public decimal BuyFee(decimal amount) => BuyFee(Fees, amount);

    /// <summary>买入费用（带代码，按板块取费率）</summary>
    public decimal BuyFee(decimal amount, string? code) => BuyFee(Fees, amount, code);

    /// <summary>卖出费用（按当前费率设置）：佣金 + 过户费 + 印花税</summary>
    public decimal SellFee(decimal amount) => SellFee(Fees, amount);

    /// <summary>卖出费用（带代码，按板块取费率）</summary>
    public decimal SellFee(decimal amount, string? code) => SellFee(Fees, amount, code);

    /// <summary>默认口径买入费用（纯函数，便于单测与历史值对照）</summary>
    public static decimal EstimateBuyFee(decimal amount) => BuyFee(new StockFeeSettings(), amount);

    /// <summary>默认口径卖出费用（纯函数，便于单测与历史值对照）</summary>
    public static decimal EstimateSellFee(decimal amount) => SellFee(new StockFeeSettings(), amount);

    /// <summary>按给定费率算买入费用</summary>
    public static decimal BuyFee(StockFeeSettings f, decimal amount) => StockFeeMath.BuyFee(f, amount);

    /// <summary>按给定费率算买入费用（按代码识别板块）</summary>
    public static decimal BuyFee(StockFeeSettings f, decimal amount, string? code) => StockFeeMath.BuyFee(f, amount, code);

    /// <summary>按给定费率算卖出费用</summary>
    public static decimal SellFee(StockFeeSettings f, decimal amount) => StockFeeMath.SellFee(f, amount);

    /// <summary>按给定费率算卖出费用（按代码识别板块）</summary>
    public static decimal SellFee(StockFeeSettings f, decimal amount, string? code) => StockFeeMath.SellFee(f, amount, code);

    private static StockMutationResult Fail(string message) => new() { Success = false, Message = message };

    /// <summary>
    /// 已记账账户里自动调整现金（买入扣、卖出加）。
    /// 该账户没有现金记录时不动：现金是用户选择跟踪的，凭空生成负现金只会让账更乱。
    /// </summary>
    private async Task AdjustCashAsync(FamilyDbContext db, string account, decimal delta, CancellationToken ct)
    {
        if (delta == 0m) return;
        var row = await db.StockAccountCashes.FirstOrDefaultAsync(c => c.Account == account, ct);
        if (row == null) return;
        row.Cash += delta;
        row.UpdatedAt = DateTime.UtcNow;
        // 负现金只可能由买入扣款超过已记现金/入金产生（SetCashAsync 明确拒绝负数录入）
        if (row.Cash < 0)
            _logger.LogWarning("账户「{Account}」现金为负 {Cash:N2} 元：买入扣款超过已记现金/入金", account, row.Cash);
    }

    #endregion
}
