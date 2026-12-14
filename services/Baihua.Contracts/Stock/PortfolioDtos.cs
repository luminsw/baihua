namespace Baihua.Contracts.Stock;

/// <summary>
/// 权重分母口径：snapshot = 有快照总资产（市值+现金）；cashMissing = 无现金记录/无快照，分母只有市值；
/// cashNegative = 那天现金为负（分母含负现金，权重可能 &gt;100%，是上限值）；signal = 早期信号样本，分母不可考。
/// 用字符串常量而非 enum，避免前后端 JSON 序列化出现数字。
/// </summary>
public static class StockWeightBase
{
    public const string Snapshot = "snapshot";
    public const string CashMissing = "cashMissing";
    public const string CashNegative = "cashNegative";
    public const string Signal = "signal";
}

/// <summary>
/// 样本可信度分档。同一批样本里，「有快照总资产做分母 + 股数被快照明细校验过」的最可信，
/// 「市值做分母 + 倒推股数对不上」的几乎不可信——把两者混在一起算均值，结论会被脏样本带跑。
/// 调参与回放共用同一套判定，避免两个接口各打各的档。
/// </summary>
public static class StockSampleQuality
{
    /// <summary>分母是当天快照总资产，且股数被快照明细校验过（对得上）</summary>
    public const string High = "high";

    /// <summary>分母或股数有一项不完整：快照分母但当天没明细可校验，或缺现金但股数对得上</summary>
    public const string Medium = "medium";

    /// <summary>分母不可信（现金为负 / 只有早期信号）或股数对不上、或窗口锚点反推为负</summary>
    public const string Low = "low";

    /// <summary>
    /// 按「分母口径 + 股数是否被快照明细校验过」定档。
    /// <paramref name="sharesVerified"/> / <paramref name="sharesMismatch"/> 只在回放里有意义
    /// （样本股数是倒推的，需要明细校验）；调参样本直接取自快照明细，股数天然可信，传 verified: true。
    /// 「对不上」必须比「没校验」更低一档：已知股数是错的，比不知道更不可信。
    /// </summary>
    public static string Of(string weightBase, bool sharesVerified, bool anchorReliable = true,
        bool sharesMismatch = false)
    {
        if (!anchorReliable || sharesMismatch) return Low;
        return weightBase switch
        {
            StockWeightBase.Signal => Low,           // 早期信号样本，分母不可考
            StockWeightBase.CashNegative => Low,     // 权重是上限值，可能 >100%
            StockWeightBase.Snapshot => sharesVerified ? High : Medium,
            StockWeightBase.CashMissing => sharesVerified ? Medium : Low,
            _ => Low
        };
    }

    /// <summary>三档按可信度从低到高排序，用于计数与展示</summary>
    public static readonly string[] All = { High, Medium, Low };
}

/// <summary>录入/修改持仓的请求（P1：不做交易撮合，只记成本与数量）</summary>
public class StockHoldingRequest
{
    /// <summary>6 位证券代码</summary>
    public string Code { get; set; } = "";

    /// <summary>名称（可空，服务端会尝试用行情接口补全）</summary>
    public string? Name { get; set; }

    /// <summary>股数，必须为 100 的整数倍</summary>
    public decimal Shares { get; set; }

    /// <summary>摊薄成本价（含费用）</summary>
    public decimal CostPrice { get; set; }

    public DateTime? OpenDate { get; set; }

    public string? Account { get; set; }

    public string? Note { get; set; }

    /// <summary>
    /// 是否处理下面的计划字段。只有表单会把它置 true：导入、粘贴、交易流水导入这些路径
    /// 不该顺手把用户写过的计划清掉。
    /// </summary>
    public bool UpdatePlan { get; set; }

    /// <summary>计划持到什么时候（null = 清除期限）</summary>
    public DateTime? PlanHoldUntil { get; set; }

    /// <summary>目标价（null = 清除）</summary>
    public decimal? PlanTargetPrice { get; set; }

    /// <summary>退出条件（自由文本；空串 = 清除）</summary>
    public string? PlanExitNote { get; set; }

}

/// <summary>卖出登记（减仓/清仓；用于算已实现盈亏与交易流水）</summary>
public class StockSellRequest
{
    public string Code { get; set; } = "";
    public decimal Shares { get; set; }
    public decimal Price { get; set; }

    /// <summary>本次费用（佣金+印花税+过户费），不传则按 5 万账户默认口径估算</summary>
    public decimal? Fee { get; set; }

    public DateTime? TradeDate { get; set; }

    /// <summary>账户标识（多账户下按 (Code, Account) 定位持仓）</summary>
    public string? Account { get; set; }

    public string? Note { get; set; }
}

/// <summary>持仓行（已合并实时行情与规则结论）</summary>
public class StockHoldingDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Shares { get; set; }

    /// <summary>摊薄成本价</summary>
    public decimal CostPrice { get; set; }

    /// <summary>成本金额 = 数量 × 成本价</summary>
    public decimal CostValue { get; set; }

    /// <summary>现价（取不到行情时为 0）</summary>
    public decimal Price { get; set; }

    public decimal MarketValue { get; set; }

    /// <summary>浮动盈亏（金额）</summary>
    public decimal Pnl { get; set; }

    /// <summary>浮动盈亏（%）</summary>
    public decimal PnlPct { get; set; }

    /// <summary>当日涨跌幅 %</summary>
    public decimal DayChangePct { get; set; }

    /// <summary>占持仓口径权重（无现金记录时 = 占持仓总市值；有现金时 = 占账户总资产）</summary>
    public decimal Weight { get; set; }

    /// <summary>同一代码跨所有账户的合计权重（占组合总资产）；只在一个账户持有时等于账户内权重</summary>
    public decimal CrossAccountWeight { get; set; }

    /// <summary>持有该代码的账户数</summary>
    public int AccountCount { get; set; }

    /// <summary>规则结论：hold / review / reduce</summary>
    public string Action { get; set; } = "hold";

    /// <summary>S5 减仓目标：权重降到减仓目标权重（默认 1/3）时应持有的股数（按 100 股向下取整；不触发减仓时为 0）</summary>
    public decimal TargetShares { get; set; }

    /// <summary>S5 建议卖出股数 = 当前 − 目标（卖出不要求整手，零股也能卖）</summary>
    public decimal SuggestSellShares { get; set; }

    /// <summary>按建议股数卖出后的预估金额（按现价估算）</summary>
    public decimal SuggestSellValue { get; set; }

    /// <summary>触发的规则提示（S1 止损线 / S5 集中度 / 最低佣金…）</summary>
    public List<string> Alerts { get; set; } = new();

    /// <summary>是否取到实时行情</summary>
    public bool HasQuote { get; set; }

    /// <summary>计划持到什么时候（null = 没设）</summary>
    public DateTime? PlanHoldUntil { get; set; }

    /// <summary>目标价（null = 没设）</summary>
    public decimal? PlanTargetPrice { get; set; }

    /// <summary>退出条件（null = 没写）</summary>
    public string? PlanExitNote { get; set; }

    /// <summary>计划持有期已到（或已过）：只是提醒复核，不是卖出信号</summary>
    public bool PlanDue { get; set; }

    public DateTime OpenDate { get; set; }
    public string Account { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>持仓组合总览</summary>
public class StockPortfolioResponse
{
    public List<StockHoldingDto> Holdings { get; set; } = new();

    /// <summary>持仓总成本</summary>
    public decimal TotalCost { get; set; }

    /// <summary>持仓总市值</summary>
    public decimal TotalMarketValue { get; set; }

    public decimal TotalPnl { get; set; }
    public decimal TotalPnlPct { get; set; }

    /// <summary>可用现金合计（未录入账户现金时为 0）</summary>
    public decimal TotalCash { get; set; }

    /// <summary>账户总资产 = 持仓市值 + 现金</summary>
    public decimal TotalAssets { get; set; }

    /// <summary>是否录入了现金：决定权重分母和集中度规则走哪个口径</summary>
    public bool CashRecorded { get; set; }

    /// <summary>累计入金</summary>
    public decimal TotalDeposit { get; set; }

    /// <summary>累计出金</summary>
    public decimal TotalWithdraw { get; set; }

    /// <summary>本金 = 累计入金 − 累计出金（净入金）</summary>
    public decimal TotalPrincipal { get; set; }

    /// <summary>真实收益 = 总资产（市值 + 现金）− 本金；不受入金/出金干扰</summary>
    public decimal RealProfit { get; set; }

    /// <summary>真实收益率 = 真实收益 / 本金</summary>
    public decimal RealReturnPct { get; set; }

    /// <summary>仓位占比 = 持仓市值 / 总资产</summary>
    public decimal PositionRatio { get; set; }

    /// <summary>各账户现金明细</summary>
    public List<StockCashDto> Cashes { get; set; } = new();

    /// <summary>按账户汇总（每个账户的权重分母是它自己的「市值 + 现金」）</summary>
    public List<StockAccountSummaryDto> Accounts { get; set; } = new();

    /// <summary>按代码跨账户合并的敞口（同一票分散在多个券商时，这才是真实集中度）</summary>
    public List<StockCodeExposureDto> CodeExposures { get; set; } = new();

    /// <summary>组合级提示（持仓数过多、集中度、最低佣金等）</summary>
    public List<string> Warnings { get; set; } = new();

    public DateTime GeneratedAt { get; set; } = DateTime.Now;
}

/// <summary>交易流水（跨 Web / 后端共享，不直接序列化数据实体）</summary>
public class StockTradeDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";

    /// <summary>账户标识</summary>
    public string Account { get; set; } = "";

    /// <summary>buy / sell / dividend</summary>
    public string Side { get; set; } = "";

    public decimal Shares { get; set; }
    public decimal Price { get; set; }
    public decimal Fee { get; set; }
    public decimal RealizedPnl { get; set; }
    public DateTime TradeDate { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>
/// 账本列表分页的公共规则：页码 / 每页条数 / 日期区间的归一化，以及「改过什么」的提示文案。
/// 交易流水与出入金共用，避免两份边界口径各自漂移。
/// </summary>
public static class StockPaging
{
    /// <summary>默认每页条数（一屏能扫完，又够看出一周的操作）</summary>
    public const int DefaultPageSize = 100;

    /// <summary>每页上限：再大就不是「翻页」而是「导数据」，该走导出</summary>
    public const int MaxPageSize = 500;

    public static int ClampPage(int page, List<string> hints)
    {
        if (page >= 1) return page;
        hints.Add("页码从 1 开始，已按第 1 页查");
        return 1;
    }

    public static int ClampPageSize(int pageSize, List<string> hints)
    {
        if (pageSize <= 0)
        {
            hints.Add($"每页条数无效，已按默认 {DefaultPageSize} 条");
            return DefaultPageSize;
        }
        if (pageSize > MaxPageSize)
        {
            hints.Add($"每页最多 {MaxPageSize} 条，已钳到上限（要拿全量请用导出）");
            return MaxPageSize;
        }
        return pageSize;
    }

    /// <summary>两端归一到日历日；起止反了自动对调（调用方用「&lt; to+1 天」做闭区间）。</summary>
    public static (DateTime? From, DateTime? To) NormalizeRange(DateTime? from, DateTime? to, List<string> hints)
    {
        var originalFrom = from;
        var originalTo = to;
        if (from.HasValue && to.HasValue && from.Value.Date > to.Value.Date)
        {
            (from, to) = (to, from);
            hints.Add($"起止日期反了（{originalFrom:yyyy-MM-dd} → {originalTo:yyyy-MM-dd}），已自动对调");
        }
        return (from?.Date, to?.Date);
    }
}

/// <summary>
/// 采样上限的统一判定。调用方按 <c>max + 1</c> 取数，再用 <see cref="Trim{T}"/> 裁掉多取的那条。
/// 不能用「取到的条数 &gt;= 上限」判断截断：恰好等于上限时一条没丢，却会误报「只统计最近 N 条」。
/// </summary>
public static class StockSampling
{
    /// <summary>裁到 max 条；返回是否真的有更早的数据被丢弃。</summary>
    public static bool Trim<T>(List<T> rows, int max)
    {
        if (rows.Count <= max) return false;
        rows.RemoveRange(max, rows.Count - max);
        return true;
    }
}

/// <summary>
/// 流水查询条件：四维过滤 + 分页。字段全可空，不传就是不限。
/// 日期按 <see cref="StockTradeDto.TradeDate"/> 的日历日闭区间过滤（传 12-05 含 12-05 全天），
/// 因为用户说「到 12 月 5 日」时想的是含 5 日，而不是 5 日零点之前。
/// </summary>
public class StockTradeQuery
{
    public const int DefaultPageSize = StockPaging.DefaultPageSize;
    public const int MaxPageSize = StockPaging.MaxPageSize;

    public string? Code { get; set; }
    public string? Account { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = DefaultPageSize;

    /// <summary>
    /// 归一化非法入参：page&lt;1 归 1、pageSize 钳到 1..MaxPageSize、区间反了就换回来。
    /// 静默纠正比抛 400 好——翻页翻到头、手抖写反日期都是常见操作，不该让整页报错。
    /// 纠正了什么会写进 <see cref="StockTradePageDto.Hint"/>，不让用户以为查的是原始条件。
    /// </summary>
    public (StockTradeQuery Query, string? Hint) Normalize()
    {
        var hints = new List<string>();
        var page = StockPaging.ClampPage(Page, hints);
        var pageSize = StockPaging.ClampPageSize(PageSize, hints);
        var (from, to) = StockPaging.NormalizeRange(From, To, hints);

        return (new StockTradeQuery
        {
            Code = string.IsNullOrWhiteSpace(Code) ? null : Code.Trim(),
            Account = string.IsNullOrWhiteSpace(Account) ? null : Account.Trim(),
            From = from,
            To = to,
            Page = page,
            PageSize = pageSize
        }, hints.Count == 0 ? null : string.Join("；", hints));
    }
}

/// <summary>
/// 交易流水分页结果。汇总字段（买入额/卖出额/手续费/已实现盈亏）按**过滤后的全量**算，
/// 不是本页——否则翻到第 3 页手续费就变了，看着像账错了。
/// </summary>
public class StockTradePageDto
{
    public List<StockTradeDto> Items { get; set; } = new();

    /// <summary>命中过滤条件的总条数（不是本页条数）</summary>
    public int Total { get; set; }

    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = StockTradeQuery.DefaultPageSize;

    public int TotalPages => PageSize <= 0 ? 0 : (Total + PageSize - 1) / PageSize;
    public bool HasPrev => Page > 1;
    public bool HasNext => Page < TotalPages;

    /// <summary>买入成交额（股数 × 价格，不含费用）</summary>
    public decimal BuyAmount { get; set; }

    /// <summary>卖出成交额（股数 × 价格，不含费用）</summary>
    public decimal SellAmount { get; set; }

    public decimal Fee { get; set; }

    /// <summary>已实现盈亏（卖出结转，含分红则为正数）</summary>
    public decimal RealizedPnl { get; set; }

    /// <summary>入参被纠正过时的说明（日期对调、pageSize 钳制等）</summary>
    public string? Hint { get; set; }

    public DateTime GeneratedAt { get; set; } = DateTime.Now;
}

/// <summary>写操作结果（把校验失败的原因带回前端，而不是抛 500）</summary>
public class StockMutationResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int? Id { get; set; }
}

/// <summary>
/// 账户间资金调拨请求：一次写 transfer_out / transfer_in 两条配对流水。
/// 与「出金 + 入金」的区别：调拨不计入本金，两边账户收益率都不会被这次搬运改坏。
/// </summary>
public class StockCapitalTransferRequest
{
    public string FromAccount { get; set; } = "";
    public string ToAccount { get; set; } = "";
    public decimal Amount { get; set; }
    public DateTime? FlowDate { get; set; }
    public string? Note { get; set; }
}

/// <summary>
/// 历史快照补录请求：按指定日期重算每账户的市值/现金/总资产/本金，写回那一天的快照。
/// 与「立即记录快照」的区别：价格用该日收盘价，持仓按流水倒推，不依赖今天的行情。
/// </summary>
public class StockSnapshotBackfillRequest
{
    /// <summary>要补的日期（yyyy-MM-dd，只接受今天之前）</summary>
    public DateTime Date { get; set; }

    /// <summary>只补某个账户；留空 = 全部账户</summary>
    public string? Account { get; set; }

    /// <summary>只预览不写库</summary>
    public bool DryRun { get; set; }
}

/// <summary>基准历史回填请求</summary>
public class StockBenchmarkBackfillRequest
{
    /// <summary>回填最近多少天（默认 180；上限由服务端限制为 400）</summary>
    public int Days { get; set; } = 180;
}

/// <summary>补录结果：每个账户一行，外加不可信代码与降级说明</summary>
public class StockSnapshotBackfillResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public DateTime Date { get; set; }
    public bool DryRun { get; set; }
    public int Inserted { get; set; }
    public int Updated { get; set; }
    public decimal TotalMarketValue { get; set; }
    public decimal TotalCash { get; set; }
    public decimal TotalEquity { get; set; }
    public decimal TotalPrincipal { get; set; }
    public List<StockSnapshotBackfillRow> Rows { get; set; } = new();
    /// <summary>倒推股数为负、当天被跳过的代码（多半是流水不全或窗口外交易）</summary>
    public List<string> SkippedCodes { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public class StockSnapshotBackfillRow
{
    public string Account { get; set; } = "";
    public int HoldingsCount { get; set; }
    public decimal CostValue { get; set; }
    public decimal MarketValue { get; set; }
    public decimal Cash { get; set; }
    public decimal Equity { get; set; }
    public decimal Principal { get; set; }
    public decimal RealProfit { get; set; }
    public bool CashRecorded { get; set; }
    /// <summary>当天已有快照（会被覆盖）</summary>
    public bool Exists { get; set; }
}

/// <summary>粘贴导入请求：券商客户端「资金股票」列表整块复制</summary>
public class StockImportRequest
{
    /// <summary>原始文本（含表头与数据行）</summary>
    public string Text { get; set; } = "";

    /// <summary>true = 先清空现有持仓再导入（当作快照覆盖）</summary>
    public bool Replace { get; set; }

    public string? Account { get; set; }

    /// <summary>true = 只预览差异（新增/更新/删除条数），不写库。覆盖导入前先看一眼再确认</summary>
    public bool DryRun { get; set; }
}

/// <summary>解析出的一行持仓</summary>
public class StockImportRow
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Shares { get; set; }
    public decimal CostPrice { get; set; }

    /// <summary>行情列表里的"市价"，仅用于回显校验，不写库</summary>
    public decimal MarketPrice { get; set; }
}

/// <summary>导入结果：成功写入条数 + 解析失败的行（带行号，便于回原文核对）</summary>
public class StockImportResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";
    public int Imported { get; set; }
    public int Skipped { get; set; }

    /// <summary>本次新增条数（覆盖导入时用于对比差异）</summary>
    public int Added { get; set; }

    /// <summary>本次更新条数（同代码同账户、数量或成本有变化）</summary>
    public int Updated { get; set; }

    /// <summary>本次删除条数（仅覆盖导入：该账户下本次未出现的代码）</summary>
    public int Removed { get; set; }

    /// <summary>同代码同账户、数值完全一致（不改库）</summary>
    public int Unchanged { get; set; }

    /// <summary>true 表示这是预览结果，没有写库</summary>
    public bool DryRun { get; set; }

    public List<StockImportRow> Rows { get; set; } = new();

    /// <summary>解析失败/被跳过的行（带行号）</summary>
    public List<string> Errors { get; set; } = new();

    /// <summary>导入成功但需要提醒的情况（零股、同代码已在其他账户持有…）</summary>
    public List<string> Warnings { get; set; } = new();
}

/// <summary>账户可用现金（读）</summary>
public class StockCashDto
{
    public string Account { get; set; } = "";
    public decimal Cash { get; set; }
}

/// <summary>
/// 按代码跨账户合并的敞口：600036 在招行 30% + 华泰 25% 时，账户视角两个都不超配，
/// 但合计 55% 已远超单票上限——集中度必须按代码看。
/// </summary>
public class StockCodeExposureDto
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal MarketValue { get; set; }

    /// <summary>占组合总资产（市值 + 现金）的权重</summary>
    public decimal Weight { get; set; }

    /// <summary>持有该代码的账户数</summary>
    public int AccountCount { get; set; }

    /// <summary>各账户分布（"招行 3万 / 华泰 2.5万"）</summary>
    public List<string> Accounts { get; set; } = new();

    /// <summary>是否超过单票 40% 上限</summary>
    public bool Overweight { get; set; }

    /// <summary>超配时的目标总市值（权重降到减仓目标权重对应的市值）；不超配时等于当前市值</summary>
    public decimal TargetMarketValue { get; set; }

    /// <summary>跨账户合计建议卖出的金额（不超配时为 0）</summary>
    public decimal SuggestSellValue { get; set; }
}

/// <summary>单账户汇总：同一个代码分散在不同券商时，各账户各自算仓位、集中度也在账户内判</summary>
public class StockAccountSummaryDto
{
    public string Account { get; set; } = "";
    public int HoldingsCount { get; set; }
    public decimal CostValue { get; set; }
    public decimal MarketValue { get; set; }
    public decimal Cash { get; set; }

    /// <summary>账户总资产 = 该账户持仓市值 + 该账户现金</summary>
    public decimal Equity { get; set; }

    /// <summary>该账户仓位 = 市值 / 总资产</summary>
    public decimal PositionRatio { get; set; }

    public decimal Pnl { get; set; }
    public decimal PnlPct { get; set; }
    public bool CashRecorded { get; set; }

    /// <summary>该账户本金（净入金）与真实收益</summary>
    public decimal Principal { get; set; }
    public decimal RealProfit { get; set; }
    public decimal RealReturnPct { get; set; }
}

/// <summary>账户可用现金（写）；Cash 传 0 表示清除该账户的现金记录</summary>
public class StockCashRequest
{
    public string? Account { get; set; }
    public decimal Cash { get; set; }
}

/// <summary>记一笔现金分红：记入流水（Side=dividend）+ 计入该账户可用现金，成本价不变</summary>
public class StockDividendRequest
{
    public string? Code { get; set; }
    public string? Account { get; set; }

    /// <summary>本次到账的分红总额（元）</summary>
    public decimal Amount { get; set; }

    public string? Note { get; set; }
}

/// <summary>送股 / 转增 / 配股登记：股数增加，成本价按「总额不变」或「按配股价补钱」重算</summary>
public class StockBonusRequest
{
    public string? Code { get; set; }
    public string? Account { get; set; }

    /// <summary>新增股数（送股/转增的赠送数量；配股的认购数量）。允许零股</summary>
    public decimal Shares { get; set; }

    /// <summary>配股价；0 = 送股/转增（不花钱，成本总额不变，成本价被摊薄）。&gt;0 = 配股（按此价从现金扣款并计入成本）</summary>
    public decimal Price { get; set; }

    public DateTime? TradeDate { get; set; }
    public string? Note { get; set; }
}

/// <summary>出入金记录（读）</summary>
public class StockCapitalFlowDto
{
    public int Id { get; set; }
    public string Account { get; set; } = "";

    /// <summary>deposit / withdraw</summary>
    public string Type { get; set; } = "deposit";

    public decimal Amount { get; set; }
    public DateTime FlowDate { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>
/// 出入金查询条件：账户 / 类型 / 起止日期 + 分页，规则与 <see cref="StockTradeQuery"/> 一致。
/// 旧接口是「倒序最多 200 条」，超过 200 条的老记录会**静默消失**——本金与真实收益都靠这张表算，
/// 丢数据比丢流水更危险，所以改成显式分页。
/// </summary>
public class StockCapitalFlowQuery
{
    public const int DefaultPageSize = StockPaging.DefaultPageSize;
    public const int MaxPageSize = StockPaging.MaxPageSize;

    public string? Account { get; set; }

    /// <summary>deposit / withdraw / transfer_in / transfer_out；空 = 全部</summary>
    public string? Type { get; set; }

    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = DefaultPageSize;

    public (StockCapitalFlowQuery Query, string? Hint) Normalize()
    {
        var hints = new List<string>();
        var page = StockPaging.ClampPage(Page, hints);
        var pageSize = StockPaging.ClampPageSize(PageSize, hints);
        var (from, to) = StockPaging.NormalizeRange(From, To, hints);

        return (new StockCapitalFlowQuery
        {
            Account = string.IsNullOrWhiteSpace(Account) ? null : Account.Trim(),
            Type = string.IsNullOrWhiteSpace(Type) ? null : Type.Trim().ToLowerInvariant(),
            From = from,
            To = to,
            Page = page,
            PageSize = pageSize
        }, hints.Count == 0 ? null : string.Join("；", hints));
    }
}

/// <summary>
/// 出入金分页结果。汇总按**过滤后的全量**算（翻页不变）。
/// 口径：只有 deposit / withdraw 影响本金，transfer_in / transfer_out 是账户间内部调拨，
/// 不计入 <see cref="DepositAmount"/> / <see cref="WithdrawAmount"/> / <see cref="NetAmount"/>。
/// </summary>
public class StockCapitalFlowPageDto
{
    public List<StockCapitalFlowDto> Items { get; set; } = new();

    /// <summary>命中过滤条件的总条数（不是本页条数）</summary>
    public int Total { get; set; }

    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = StockCapitalFlowQuery.DefaultPageSize;

    public int TotalPages => PageSize <= 0 ? 0 : (Total + PageSize - 1) / PageSize;
    public bool HasPrev => Page > 1;
    public bool HasNext => Page < TotalPages;

    /// <summary>过滤后全量的入金合计（只算 deposit）</summary>
    public decimal DepositAmount { get; set; }

    /// <summary>过滤后全量的出金合计（只算 withdraw）</summary>
    public decimal WithdrawAmount { get; set; }

    /// <summary>净入金 = 入金 − 出金；转账不计入</summary>
    public decimal NetAmount => DepositAmount - WithdrawAmount;

    /// <summary>入参被纠正过时的说明（日期对调、pageSize 钳制等）</summary>
    public string? Hint { get; set; }

    public DateTime GeneratedAt { get; set; } = DateTime.Now;
}

/// <summary>记一笔出入金：入金同时加到账户现金，出金从账户现金扣（不足则拒绝）</summary>
public class StockCapitalFlowRequest
{
    public string? Account { get; set; }

    /// <summary>deposit / withdraw</summary>
    public string? Type { get; set; }

    /// <summary>金额，恒为正</summary>
    public decimal Amount { get; set; }

    public DateTime? FlowDate { get; set; }
    public string? Note { get; set; }
}

/// <summary>日终快照的一天（已按日期把所有账户汇总）</summary>
public class StockSnapshotDto
{
    /// <summary>快照日期（yyyy-MM-dd）</summary>
    public DateTime Date { get; set; }

    public decimal MarketValue { get; set; }
    public decimal Cash { get; set; }

    /// <summary>总资产 = 市值 + 现金</summary>
    public decimal Equity { get; set; }

    /// <summary>累计本金（净入金）；用于算收益率，不受入金/出金干扰</summary>
    public decimal Principal { get; set; }

    /// <summary>真实收益 = 总资产 − 本金</summary>
    public decimal RealProfit { get; set; }

    /// <summary>累计真实收益率 %（本金为 0 时记 0）</summary>
    public decimal RealReturnPct { get; set; }

    /// <summary>相对上一个快照日的涨跌 %（首日记 0）</summary>
    public decimal DayChangePct { get; set; }

    /// <summary>
    /// 相对序列首日的时间加权收益率 %（首日记 0）。已剔除出入金，与基准的累计涨幅同口径可比。
    /// 与 <see cref="RealReturnPct"/> 的区别：后者是「相对本金」，入金会改变基数，不能拿去做曲线对比。
    /// </summary>
    public decimal TwrPct { get; set; }

    public int HoldingCount { get; set; }
}

/// <summary>基准曲线上的一个点</summary>
public class StockBenchmarkPointDto
{
    public DateTime Date { get; set; }

    /// <summary>指数收盘点位</summary>
    public decimal Close { get; set; }

    /// <summary>相对 <see cref="StockBenchmarkSeriesDto.BaseDate"/> 的累计涨跌 %</summary>
    public decimal ReturnPct { get; set; }
}

/// <summary>
/// 一条基准曲线。归一化的起点是 <see cref="BaseDate"/> 而不是组合序列首日——
/// 基准可能比账本晚开始采集（比如基准表刚建），从更早的日期硬编 0% 会凭空造出一段零波动。
/// 比较时请从 BaseDate 起算；它晚于组合首日时，只能比 BaseDate 之后的那一段。
/// </summary>
public class StockBenchmarkSeriesDto
{
    /// <summary>指数代码（如 000300.SH）</summary>
    public string Code { get; set; } = "";

    /// <summary>指数名称</summary>
    public string Name { get; set; } = "";

    /// <summary>归一化基准日（该日 ReturnPct 恒为 0）</summary>
    public DateTime BaseDate { get; set; }

    /// <summary>基准日收盘点位</summary>
    public decimal BaseClose { get; set; }

    public List<StockBenchmarkPointDto> Points { get; set; } = new();
}

/// <summary>快照序列（按日期升序，供净值曲线/区间收益）</summary>
public class StockSnapshotSeriesDto
{
    public List<StockSnapshotDto> Points { get; set; } = new();

    /// <summary>区间首个与最后一个快照日（无数据时为空）</summary>
    public DateTime? FirstDate { get; set; }
    public DateTime? LastDate { get; set; }

    /// <summary>
    /// 基准曲线（沪深300 / 创业板指），供「组合 vs 大盘」叠图。
    /// 没有基准数据时为空——那说明基准采集还没跑起来，不代表跑赢或跑输。
    /// </summary>
    public List<StockBenchmarkSeriesDto> Benchmarks { get; set; } = new();
}

/// <summary>
/// 交易费率口径。默认（A 股主板）：佣金万 2.5（最低 5 元）+ 过户费 0.001% + 卖出印花税 0.05%。
/// ETF/可转债/港股通各自的费率在 Fund / Bond / HkConnect 里覆盖，不填就沿用主板这套。
/// 免 5 券商把 MinCommission 设 0。
/// </summary>
public class StockFeeSettings
{
    /// <summary>佣金率（0.00025 = 万 2.5）</summary>
    public decimal CommissionRate { get; set; } = 0.00025m;

    /// <summary>单笔最低佣金（元）；免 5 券商传 0</summary>
    public decimal MinCommission { get; set; } = 5m;

    /// <summary>过户费率（0.00001 = 0.001%）</summary>
    public decimal TransferFeeRate { get; set; } = 0.00001m;

    /// <summary>印花税率（仅卖出；0.0005 = 0.05%）</summary>
    public decimal StampDutyRate { get; set; } = 0.0005m;

    /// <summary>「5 元最低佣金摊薄超过 0.05%」的提醒阈值（元），默认 1 万</summary>
    public decimal MinTicketValue { get; set; } = 10000m;

    /// <summary>ETF/LOF 基金：免印花税、免过户费，佣金按券商（常见仍是万 2.5 且最低 5 元）</summary>
    public StockFeeBoardSettings Fund { get; set; } = new()
    {
        CommissionRate = 0.00025m, MinCommission = 5m, TransferFeeRate = 0m, StampDutyRate = 0m
    };

    /// <summary>可转债：免印花税、免过户费，佣金更低（常见万 0.5、无 5 元门槛）</summary>
    public StockFeeBoardSettings Bond { get; set; } = new()
    {
        CommissionRate = 0.00005m, MinCommission = 0.1m, TransferFeeRate = 0m, StampDutyRate = 0m
    };

    /// <summary>港股通：印花税双向 0.1%，另有交易费/结算费等，折算成「其他费率」并入过户费项</summary>
    public StockFeeBoardSettings HkConnect { get; set; } = new()
    {
        CommissionRate = 0.00025m, MinCommission = 5m, TransferFeeRate = 0.000077m, StampDutyRate = 0.001m
    };
}

/// <summary>单个板块的费率覆盖</summary>
public class StockFeeBoardSettings
{
    public decimal CommissionRate { get; set; }
    public decimal MinCommission { get; set; }
    public decimal TransferFeeRate { get; set; }
    public decimal StampDutyRate { get; set; }
}

/// <summary>一个统计区间的收益（用快照计算，并且剔除期间入金/出金的影响）</summary>
public class StockPerformancePeriodDto
{
    /// <summary>区间名：7/30/90/180 日</summary>
    public int Days { get; set; }

    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }

    /// <summary>期初总资产</summary>
    public decimal StartEquity { get; set; }

    /// <summary>期末总资产</summary>
    public decimal EndEquity { get; set; }

    /// <summary>期间净入金（入金 − 出金）</summary>
    public decimal NetFlow { get; set; }

    /// <summary>区间收益 = 期末 − 期初 − 期间净入金（把入金/出金剔掉，才是市场给的收益）</summary>
    public decimal Profit { get; set; }

    /// <summary>区间收益率 %：分母取「期初 + 净入金的在中点算一半」，避免月中入金把分母压太小</summary>
    public decimal ReturnPct { get; set; }

    /// <summary>
    /// 时间加权收益率 %（TWR）：先把每个快照日的入金/出金从资产里剔掉，再逐段连乘。
    /// 与 ReturnPct 的区别：ReturnPct 对入金时点做了「月中记一半」的近似，出入金越频繁越失真；
    /// TWR 在数学上不受入金时点与时点金额影响，是「策略本身赚了多少」的正确口径。
    /// </summary>
    public decimal TwrPct { get; set; }

    /// <summary>区间最大回撤 %（基于 TWR 净值指数，正数表示回撤幅度）</summary>
    public decimal MaxDrawdownPct { get; set; }

    /// <summary>快照天数；不足 2 天时收益率不可信</summary>
    public int PointCount { get; set; }
}

/// <summary>区间收益总览（多周期一次给出）</summary>
public class StockPerformanceDto
{
    public List<StockPerformancePeriodDto> Periods { get; set; } = new();
    public DateTime GeneratedAt { get; set; } = DateTime.Now;
}

/// <summary>一条规则信号（快照时落库，用来事后验证规则准不准）</summary>
public class StockRuleSignalDto
{
    public DateTime Date { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Account { get; set; } = "";
    public decimal Weight { get; set; }
    public decimal Price { get; set; }

    /// <summary>hold / review / reduce</summary>
    public string Action { get; set; } = "hold";
    public string Alert { get; set; } = "";

    /// <summary>信号后 N 个交易日涨跌 %（行情取不到时为 null）</summary>
    public decimal? Forward5Pct { get; set; }
    public decimal? Forward20Pct { get; set; }
}

/// <summary>按动作汇总的规则有效性</summary>
public class StockRuleReviewSummaryDto
{
    public string Action { get; set; } = "";

    /// <summary>信号条数</summary>
    public int Count { get; set; }

    /// <summary>有行情、能算出未来涨跌的条数</summary>
    public int Measured { get; set; }

    /// <summary>其中能算出 20 日涨跌的条数（Measured 是 5 日的条数；为 0 时 20 日列显示「—」）</summary>
    public int Measured20 { get; set; }

    /// <summary>5 日平均涨跌 % / 20 日平均涨跌 %（正值 = 信号之后涨了）</summary>
    public decimal AvgForward5Pct { get; set; }
    public decimal AvgForward20Pct { get; set; }
}

/// <summary>规则有效性复盘：reduce 之后是不是真的跌了</summary>
public class StockRuleReviewDto
{
    public List<StockRuleSignalDto> Items { get; set; } = new();
    public List<StockRuleReviewSummaryDto> Summary { get; set; } = new();

    /// <summary>是否因采样上限丢了更早的信号（true 时结论只覆盖最近一批，不能当成全量复盘）</summary>
    public bool Truncated { get; set; }

    /// <summary>采样局限说明（截断、窗口等）</summary>
    public List<string> Notes { get; set; } = new();

    public DateTime GeneratedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// AI 建议复盘：按方向汇总。
/// 「方向命中」= buy 之后 20 日涨、sell 之后 20 日跌；持平的算没命中（既不涨也不跌不能算猜对）。
/// </summary>
public class StockAiReviewSummaryDto
{
    /// <summary>buy = 选股买入建议 / sell = 卖出或规避建议</summary>
    public string Direction { get; set; } = "";

    /// <summary>批次数（一次模型调用算一批）</summary>
    public int Batches { get; set; }

    /// <summary>建议条数（每批最多 10 条）</summary>
    public int Items { get; set; }

    /// <summary>能算出 5 日涨跌的条数（为 0 时 5 日列显示「—」）</summary>
    public int Measured5 { get; set; }

    /// <summary>能算出 20 日涨跌的条数（为 0 时 20 日列与命中率显示「—」）</summary>
    public int Measured20 { get; set; }

    public decimal AvgForward5Pct { get; set; }
    public decimal AvgForward20Pct { get; set; }

    /// <summary>
    /// 方向命中率 0–1。没有走满 20 个交易日的样本时为 null（页面显示「—」）。
    /// 用 nullable 而不是 0：0% 会被读成「一条都没猜对」，与「还看不出来」是两件事。
    /// </summary>
    public decimal? HitRate20 { get; set; }
}

/// <summary>AI 建议复盘：单批次（一次模型调用）</summary>
public class StockAiReviewBatchDto
{
    public string BatchId { get; set; } = "";
    public DateTime GeneratedAt { get; set; }
    public string Direction { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
    public string? Strategy { get; set; }
    public string? Industry { get; set; }
    public string? Horizon { get; set; }

    /// <summary>批次内建议条数</summary>
    public int Items { get; set; }

    /// <summary>能算出 20 日涨跌的条数</summary>
    public int Measured20 { get; set; }

    public decimal AvgForward20Pct { get; set; }

    /// <summary>该批次的方向命中率；无样本为 null</summary>
    public decimal? HitRate20 { get; set; }

    /// <summary>批次内排名第一的标的，便于快速认出是哪一次</summary>
    public string TopCode { get; set; } = "";
    public string TopName { get; set; } = "";
}

/// <summary>AI 建议复盘：单条建议 + 之后的真实涨跌</summary>
public class StockAiRecommendationReviewItemDto
{
    public DateTime Date { get; set; }
    public string BatchId { get; set; } = "";
    public string Direction { get; set; } = "";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int Rank { get; set; }
    public int Score { get; set; }
    public string Action { get; set; } = "";
    public string Reason { get; set; } = "";

    public decimal? Forward5Pct { get; set; }
    public decimal? Forward20Pct { get; set; }

    /// <summary>方向是否正确；没有 20 日样本时为 null（不是 false）</summary>
    public bool? Hit20 { get; set; }
}

/// <summary>AI 建议复盘响应</summary>
public class StockAiReviewDto
{
    public List<StockAiReviewSummaryDto> Summary { get; set; } = new();
    public List<StockAiReviewBatchDto> Batches { get; set; } = new();
    public List<StockAiRecommendationReviewItemDto> Items { get; set; } = new();

    /// <summary>样本说明（截断、无样本、还没走满 20 日等）</summary>
    public List<string> Notes { get; set; } = new();

    /// <summary>是否因采样上限丢了更早的建议</summary>
    public bool Truncated { get; set; }

    /// <summary>回看窗口（天）</summary>
    public int Days { get; set; }

    public DateTime GeneratedAt { get; set; } = DateTime.Now;
}

/// <summary>一档阈值的回测结果（集中度与止损线共用同一结构）</summary>
public class StockThresholdCandidateDto
{
    /// <summary>阈值；集中度是权重上限（0–1），止损线是「价格/成本」跌破的比例；-1 表示全样本基准</summary>
    public decimal Threshold { get; set; } = -1m;

    /// <summary>该阈值下会被点名的样本条数</summary>
    public int FlaggedCount { get; set; }

    /// <summary>能算出 20 日涨跌的条数</summary>
    public int Measured { get; set; }

    /// <summary>能算出 5 日涨跌的条数（通常 ≥ Measured；为 0 时 5 日列显示「—」而不是 0.00%）</summary>
    public int Measured5 { get; set; }

    public decimal AvgForward5Pct { get; set; }
    public decimal AvgForward20Pct { get; set; }

    /// <summary>被点名标的后 20 日下跌的占比（越高说明这条阈值越能筛出弱票）</summary>
    public decimal DownRate20 { get; set; }

    /// <summary>
    /// 相对全样本基准的超额（负值 = 点名的那批之后确实更差）。
    /// 基准或候选没有完整 20 日样本时为 null，显示「—」；不能用 0 冒充，否则会显示成虚假超额。
    /// </summary>
    public decimal? Edge20Pct { get; set; }

    /// <summary>不满 20 个交易日、截断到最新价的样本条数（与 Measured 互斥）</summary>
    public int MeasuredShort { get; set; }

    /// <summary>短窗样本的平均涨跌幅（截断值，方向参考，不等于 20 日结果）</summary>
    public decimal AvgForward20ShortPct { get; set; }

    /// <summary>
    /// 只用 high 档样本重算的同一档结果（结构与本 DTO 相同）。
    /// 用来回答「结论在干净样本上是否还成立」：全样本结论与 high 档结论方向相反时，
    /// 说明结论是被脏样本带出来的。high 档一条都没有时各计数为 0、超额为 null（显示「—」，不用 0 冒充）。
    /// </summary>
    public StockThresholdCandidateDto? HighOnly { get; set; }
}

/// <summary>一条规则的阈值敏感性（规则名 + 当前值 + 基准 + 各档候选）</summary>
public class StockRuleTuningGroupDto
{
    /// <summary>concentration = 集中度上限；stoploss = 止损线；trailing = 移动止损回撤；takeprofit = 分批止盈线</summary>
    public string Rule { get; set; } = "";

    /// <summary>展示名（集中度上限 / 止损线 / 移动止损回撤 / 分批止盈线）</summary>
    public string Label { get; set; } = "";

    /// <summary>
    /// 这张表怎么读（一句话）。不同规则的「超额为正」含义相反：
    /// 止损类被点名后还跑赢基准 = 误伤；止盈类被点名后还跑赢 = 卖飞。
    /// 界面直接显示这句话，避免用户用同一套直觉去看两种表。
    /// </summary>
    public string Reading { get; set; } = "";

    /// <summary>当前生效的阈值</summary>
    public decimal CurrentValue { get; set; }

    /// <summary>全样本基准（不按该规则筛）</summary>
    public StockThresholdCandidateDto Baseline { get; set; } = new();

    public List<StockThresholdCandidateDto> Candidates { get; set; } = new();
}

/// <summary>集中度阈值敏感性：换不同阈值会多抓/少抓多少，抓到的标的后市如何</summary>
public class StockRuleTuningDto
{
    public DateTime GeneratedAt { get; set; } = DateTime.Now;

    public int Days { get; set; }
    public int SignalCount { get; set; }

    /// <summary>数据来源：holdings = 快照日逐条持仓回放；signals = 退回复盘信号</summary>
    public string Source { get; set; } = "signals";

    /// <summary>参与统计的权重样本条数（holdings 模式 = 快照日 × 当日持仓条数）</summary>
    public int SampleCount { get; set; }

    /// <summary>有明细的快照天数</summary>
    public int SnapshotDateCount { get; set; }

    public int CodeCount { get; set; }
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }

    /// <summary>各档权重分母的样本条数（snapshot / cashMissing / cashNegative / signal）</summary>
    public Dictionary<string, int> WeightBaseCounts { get; set; } = new();

    /// <summary>各可信度档的样本条数（high / medium / low）</summary>
    public Dictionary<string, int> QualityCounts { get; set; } = new();

    /// <summary>各规则的阈值敏感性（集中度、止损线…）</summary>
    public List<StockRuleTuningGroupDto> Groups { get; set; } = new();

    /// <summary>当前生效的阈值（库里的覆盖项 + 代码默认）：界面用它标「自定义」并支持一键采纳</summary>
    public StockRuleSettingsDto Settings { get; set; } = new();

    /// <summary>样本局限说明（少量快照时不要当成结论）</summary>
    public List<string> Notes { get; set; } = new();

    /// <summary>信号或持仓明细是否因采样上限被截断（true 时阈值敏感性只覆盖前一批样本）</summary>
    public bool Truncated { get; set; }
}

/// <summary>一条数据体检结果</summary>
public class StockDiagnosticItemDto
{
    /// <summary>warn = 会算错结论；info = 口径提示；ok = 该项正常</summary>
    public string Level { get; set; } = "info";

    /// <summary>机器可读标识（CASH_MISSING / TRADE_MISSING …），便于前端图标或筛选</summary>
    public string Code { get; set; } = "";

    /// <summary>涉及账户（空 = 全局）</summary>
    public string? Account { get; set; }

    public string Title { get; set; } = "";

    /// <summary>为什么这条会影响结论</summary>
    public string Detail { get; set; } = "";

    /// <summary>怎么补（一句话动作）</summary>
    public string? Suggestion { get; set; }
}

/// <summary>数据体检：账本本身的缺口（不是行情、不是选股建议）</summary>
public class StockDiagnosticsDto
{
    public DateTime GeneratedAt { get; set; } = DateTime.Now;

    public List<StockDiagnosticItemDto> Items { get; set; } = new();

    public int WarnCount { get; set; }
    public int AccountCount { get; set; }
    public int HoldingCount { get; set; }
    public int TradeCount { get; set; }

    /// <summary>最近 90 天有快照的天数</summary>
    public int SnapshotDays { get; set; }
}

/// <summary>一条持仓 ⇄ 流水对账结果（同一 代码+账户）</summary>
public class StockReconciliationItemDto
{
    public string Account { get; set; } = "";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>持仓台账里的股数（券商快照，0 = 台账里没有这条）</summary>
    public decimal HoldingShares { get; set; }

    /// <summary>按流水逐笔重放推出的股数（买 + 送股 + 配股 + 台账修正 − 卖）</summary>
    public decimal LedgerShares { get; set; }

    /// <summary>HoldingShares − LedgerShares</summary>
    public decimal ShareDiff { get; set; }

    public decimal HoldingCostPrice { get; set; }

    /// <summary>流水重放得出的移动加权成本价（重放后无剩余股数时为空）</summary>
    public decimal? LedgerCostPrice { get; set; }

    /// <summary>台账成本总额 = 成本价 × 股数；与 LedgerCostValue 一起构成第二道核对口径</summary>
    public decimal HoldingCostValue { get; set; }

    /// <summary>流水重放得出的成本总额（重放后无剩余股数时为空）</summary>
    public decimal? LedgerCostValue { get; set; }

    /// <summary>|HoldingCostValue − LedgerCostValue|；判定容差 max(0.01, 股数 × 1e-6)，覆盖成本价取整到 6 位的噪声</summary>
    public decimal CostValueDiff { get; set; }

    /// <summary>ok / shares（股数不一致）/ cost（成本价或成本总额不一致）/ no_ledger（持仓完全没有流水）/ holding_missing（有流水但台账没有）</summary>
    public string Status { get; set; } = "ok";

    /// <summary>差异的成因与修法（一句话）</summary>
    public string? Note { get; set; }
}

/// <summary>持仓 ⇄ 流水对账：让「两套账」的漂移可见，而不是假装一致</summary>
public class StockReconciliationDto
{
    public DateTime GeneratedAt { get; set; } = DateTime.Now;

    /// <summary>参与对账的 (代码,账户) 数量</summary>
    public int CheckedCount { get; set; }

    /// <summary>有差异的数量</summary>
    public int DiffCount { get; set; }

    public string Summary { get; set; } = "";

    /// <summary>按差异优先排序（有差异的在前）</summary>
    public List<StockReconciliationItemDto> Items { get; set; } = new();
}

/// <summary>成交明细解析出的一行（解析器输出，服务层再决定是否落库）</summary>
public class StockTradeParseRow
{
    public int LineNo { get; set; }
    public string Code { get; set; } = "";
    /// <summary>buy / sell</summary>
    public string Side { get; set; } = "buy";
    public decimal Price { get; set; }
    public decimal Shares { get; set; }
    /// <summary>解析出的手续费；为空表示文本里没给，落库时按费率规则估算</summary>
    public decimal? Fee { get; set; }
    public DateTime TradeDate { get; set; }
    /// <summary>日期是从文本里解析出来的（false = 用了当天，属推测值）</summary>
    public bool DateParsed { get; set; }
}

/// <summary>成交明细导入请求</summary>
public class StockTradeImportRequest
{
    public string Text { get; set; } = "";
    /// <summary>归属账户（多账户隔离；空串表示默认账户）</summary>
    public string? Account { get; set; }
    /// <summary>true = 只解析并给出将发生什么，不落库</summary>
    public bool DryRun { get; set; }
}

/// <summary>单行导入结果</summary>
public class StockTradeImportRowResult
{
    public int LineNo { get; set; }
    public string Code { get; set; } = "";
    public string Side { get; set; } = "";
    public decimal Shares { get; set; }
    public decimal Price { get; set; }
    /// <summary>applied / skipped / rejected</summary>
    public string Status { get; set; } = "applied";
    public string Message { get; set; } = "";
}

/// <summary>成交明细导入结果</summary>
public class StockTradeImportResult
{
    public bool Success { get; set; } = true;
    public bool DryRun { get; set; }
    public string Message { get; set; } = "";
    public int Applied { get; set; }
    public int Skipped { get; set; }
    public int Rejected { get; set; }
    /// <summary>按行号的明细结果（含被拒原因）</summary>
    public List<StockTradeImportRowResult> Rows { get; set; } = new();
    /// <summary>解析阶段的错误（行号 + 原因）</summary>
    public List<string> Errors { get; set; } = new();
}

/// <summary>一个账户的收益归因：赚的钱来自哪三处，以及和「真实收益」差多少</summary>
public class StockPnlAttributionItemDto
{
    public string Account { get; set; } = "";

    /// <summary>浮动盈亏 = Σ(市值 − 成本金额)；成本金额已含买入费用</summary>
    public decimal Unrealized { get; set; }

    /// <summary>已实现盈亏 = Σ 卖出流水的实现盈亏（已扣卖出费用）</summary>
    public decimal Realized { get; set; }

    /// <summary>累计现金分红（分红流水金额，不含送股/配股）</summary>
    public decimal Dividend { get; set; }

    /// <summary>三项合计 = 浮动 + 已实现 + 分红</summary>
    public decimal TotalPnl { get; set; }

    /// <summary>本金（累计净入金）</summary>
    public decimal Principal { get; set; }

    /// <summary>真实收益 = 总资产 − 本金</summary>
    public decimal RealProfit { get; set; }

    /// <summary>合计 − 真实收益：应为 0；不为 0 说明有收入/支出没进账（分红未记、出入金漏记、导入成本与流水不一致）</summary>
    public decimal Variance { get; set; }

    /// <summary>差额成因提示（Variance 接近 0 时为空）</summary>
    public string? Note { get; set; }
}

/// <summary>收益归因总览：把「真实收益」拆开，看能不能对上</summary>
public class StockPnlAttributionDto
{
    public DateTime GeneratedAt { get; set; } = DateTime.Now;
    public List<StockPnlAttributionItemDto> Items { get; set; } = new();

    public decimal Unrealized { get; set; }
    public decimal Realized { get; set; }
    public decimal Dividend { get; set; }
    public decimal TotalPnl { get; set; }
    public decimal Principal { get; set; }
    public decimal RealProfit { get; set; }
    public decimal Variance { get; set; }

    /// <summary>一句话结论</summary>
    public string Summary { get; set; } = "";
}

/// <summary>账本导出的单条持仓（不带自增 Id，恢复时重建）</summary>
public class StockHoldingExportRow
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Shares { get; set; }
    public decimal CostPrice { get; set; }
    public DateTime OpenDate { get; set; }
    public string Account { get; set; } = "";
    public string Note { get; set; } = "";

    /// <summary>
    /// 计划持有到什么时候。计划在库里是独立一张表（(代码,账户) 唯一），但导出时**摊平进持仓行**：
    /// 一张持仓最多一条计划，摊平后备份读起来是「这只股票当初怎么打算的」，而不是两张表对号。
    /// 三项全空 = 没设计划，恢复时不会凭空造出一行。
    /// </summary>
    public DateTime? PlanHoldUntil { get; set; }

    /// <summary>目标价（null = 没设）</summary>
    public decimal? PlanTargetPrice { get; set; }

    /// <summary>退出条件（null/空串 = 没写）</summary>
    public string? PlanExitNote { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>账本导出的单条流水</summary>
public class StockTradeExportRow
{
    public string Code { get; set; } = "";
    public string Account { get; set; } = "";
    public string Side { get; set; } = "buy";
    public decimal Shares { get; set; }
    public decimal Price { get; set; }
    public decimal Fee { get; set; }
    public decimal RealizedPnl { get; set; }
    public DateTime TradeDate { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>账本导出的账户现金</summary>
public class StockCashExportRow
{
    public string Account { get; set; } = "";
    public decimal Cash { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>账本导出的出入金</summary>
public class StockCapitalFlowExportRow
{
    public string Account { get; set; } = "";
    public string Type { get; set; } = "deposit";
    public decimal Amount { get; set; }
    public DateTime FlowDate { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>账本导出的账户级快照</summary>
public class StockSnapshotExportRow
{
    public DateTime SnapshotDate { get; set; }
    public string Account { get; set; } = "";
    public int HoldingCount { get; set; }
    public decimal CostValue { get; set; }
    public decimal MarketValue { get; set; }
    public decimal Cash { get; set; }
    public decimal Equity { get; set; }
    public decimal Principal { get; set; }
    public decimal RealProfit { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>账本导出的快照持仓明细</summary>
public class StockSnapshotHoldingExportRow
{
    public DateTime SnapshotDate { get; set; }
    public string Account { get; set; } = "";
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Shares { get; set; }
    public decimal CostPrice { get; set; }
    public decimal Price { get; set; }
    public decimal MarketValue { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>账本导出的规则信号</summary>
public class StockRuleSignalExportRow
{
    public DateTime SignalDate { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Account { get; set; } = "";
    public decimal Weight { get; set; }
    public decimal Price { get; set; }
    public string Action { get; set; } = "hold";
    public string Alert { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>导出模式取值，避免 "full" 这类字符串散落在服务、控制器和测试里</summary>
public static class ExportModes
{
    public const string Full = "full";
    public const string Incremental = "incremental";
}

/// <summary>
/// 导出 JSON 的口径。Api = camelCase 无缩进（HTTP 响应）；File = PascalCase 带缩进（备份文件）。
/// 两者**只差属性命名与缩进**，字段集合与顺序完全一致，恢复端按大小写不敏感读，两种都能灌回来。
/// </summary>
public enum StockLedgerExportStyle
{
    Api,
    File
}

/// <summary>
/// 流式导出的附带信息。写完流之后取数方（备份服务 / 测试）只需要条数、模式、警示，
/// 不必再把整本账本 DTO 留在内存里。
/// </summary>
public class StockLedgerExportMeta
{
    public Dictionary<string, int> Counts { get; set; } = new();
    public int Total => Counts.Values.Sum();
    public DateTime ExportedAt { get; set; }
    public string Mode { get; set; } = ExportModes.Full;
    public DateTime? Since { get; set; }
    public List<string> Warnings { get; set; } = new();
}

/// <summary>账本备份：七张表 + 费率设置，一整个 JSON 文件，可跨机器恢复</summary>
public class StockLedgerExportDto
{
    /// <summary>文件标识，恢复时校验，避免把别的 JSON 当账本灌进去</summary>
    public string Source { get; set; } = "baihua-stock-ledger";

    /// <summary>格式版本（当前 1）</summary>
    public int Version { get; set; } = 1;

    public DateTime ExportedAt { get; set; } = DateTime.Now;

    /// <summary>
    /// full = 整本账本（能单独恢复）；incremental = 只含 since 之后新增的记录。
    /// 增量档**必须**叠加在 since 之前的全量档上用 merge 恢复，单独 replace 会删掉历史。
    /// </summary>
    public string Mode { get; set; } = ExportModes.Full;

    /// <summary>增量起点（UTC，含）。仅 Mode=incremental 时有值，用来证明「增量档挂在哪个时点之后」</summary>
    public DateTime? Since { get; set; }

    public List<StockHoldingExportRow> Holdings { get; set; } = new();
    public List<StockTradeExportRow> Trades { get; set; } = new();
    public List<StockCashExportRow> Cashes { get; set; } = new();
    public List<StockCapitalFlowExportRow> CapitalFlows { get; set; } = new();
    public List<StockSnapshotExportRow> Snapshots { get; set; } = new();
    public List<StockSnapshotHoldingExportRow> SnapshotHoldings { get; set; } = new();
    public List<StockRuleSignalExportRow> RuleSignals { get; set; } = new();

    /// <summary>
    /// 投资政策单（可选）。老备份里没有这一段，恢复时按「保持库里现状」处理，
    /// 而不是把用户填过的政策清掉——替换语义针对的是账本条目，不是一条决策记录。
    /// </summary>
    public StockAllocationPolicyExportRow? Allocation { get; set; }

    public StockFeeSettings Fees { get; set; } = new();

    /// <summary>各表条数，方便肉眼核对「备份是不是全的」</summary>
    public Dictionary<string, int> Counts { get; set; } = new();

    /// <summary>导出时顺手跑一次「持仓⇄流水」重放体检的结论（不阻断导出，只提醒恢复后要核对）</summary>
    public List<string> Warnings { get; set; } = new();
}

/// <summary>merge 恢复时同键不同值的裁决建议：keep = 库里优先（默认），overwrite = 用备份值覆盖非唯一键字段</summary>
/// <summary>投资政策单的备份行（字段含义同 <see cref="StockAllocationPolicyDto"/>）</summary>
public class StockAllocationPolicyExportRow
{
    public decimal Principal { get; set; }
    public decimal TermYears { get; set; }
    public decimal MaxDrawdownPct { get; set; }
    public decimal? StockPct { get; set; }
    public decimal? BondPct { get; set; }
    public decimal? CashPct { get; set; }
    public string Note { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

public class StockLedgerConflictDto
{
    /// <summary>冲突所在表：holdings / cashes / snapshots</summary>
    public string Table { get; set; } = "";
    /// <summary>唯一键的可读表示（如「招行|600036」）</summary>
    public string Key { get; set; } = "";
    /// <summary>冲突字段：Shares / CostPrice / Cash / Equity</summary>
    public string Field { get; set; } = "";
    public string DbValue { get; set; } = "";
    public string BackupValue { get; set; } = "";
    /// <summary>本次采用的策略：keep / overwrite</summary>
    public string Suggestion { get; set; } = "keep";
}

/// <summary>账本恢复请求：replace = 先清空七表再整体写入；merge = 只补库里没有的，冲突见 onConflict</summary>
public class StockLedgerRestoreRequest
{
    /// <summary>replace（整本替换）/ merge（合并）</summary>
    public string Mode { get; set; } = "replace";

    /// <summary>merge 下同键不同值的策略：keep（默认，库里优先）/ overwrite（用备份值覆盖非唯一键字段）</summary>
    public string OnConflict { get; set; } = "keep";

    /// <summary>没确认时只做预检（返回将要写入的条数 + 冲突清单），不改任何数据</summary>
    public bool Confirm { get; set; }

    public StockLedgerExportDto Ledger { get; set; } = new();
}

/// <summary>账本恢复结果</summary>
public class StockLedgerRestoreResult
{
    public bool Success { get; set; }
    public string Mode { get; set; } = "replace";
    public bool Applied { get; set; }
    public string Message { get; set; } = "";
    /// <summary>写入（或预检时的「将写入」）各表条数</summary>
    public Dictionary<string, int> Counts { get; set; } = new();
    /// <summary>恢复前被清掉的条数（merge 模式下是「库里原有、保留不动」的条数）</summary>
    public Dictionary<string, int> Replaced { get; set; } = new();
    /// <summary>merge 模式下因与库内已有数据重复/冲突被跳过的条数</summary>
    public Dictionary<string, int> Skipped { get; set; } = new();
    /// <summary>merge 下按 overwrite 覆盖字段的条数（各表）</summary>
    public Dictionary<string, int> Overwritten { get; set; } = new();
    /// <summary>merge 下同键不同值的清单（预检就有）；overwrite 模式下这些字段会被备份值覆盖</summary>
    public List<StockLedgerConflictDto> Conflicts { get; set; } = new();
    /// <summary>实际采用的冲突策略：keep / overwrite</summary>
    public string OnConflict { get; set; } = "keep";
    public List<string> Warnings { get; set; } = new();
}

/// <summary>备份文件列表项</summary>
public class StockBackupFileDto
{
    public string FileName { get; set; } = "";
    public long Bytes { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>自动备份结果</summary>
public class StockBackupResultDto
{
    public bool Success { get; set; }
    public string Reason { get; set; } = "manual";
    public string Message { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Path { get; set; } = "";
    public long Bytes { get; set; }
    /// <summary>本次被轮转删掉的旧文件名</summary>
    public List<string> Removed { get; set; } = new();
    /// <summary>轮转后剩余的备份份数</summary>
    public int KeptCount { get; set; }
    public Dictionary<string, int> Counts { get; set; } = new();
}

/// <summary>备份目录概况 + 文件列表</summary>
public class StockBackupListDto
{
    public string Directory { get; set; } = "";
    public int Keep { get; set; }
    public bool Enabled { get; set; }
    public List<StockBackupFileDto> Files { get; set; } = new();

    /// <summary>库与备份的落盘关系。备份和库在同一块盘上时，这块盘坏了两者一起丢。</summary>
    public StockStorageLayoutDto Layout { get; set; } = new();
}

/// <summary>
/// 数据库与备份目录的位置关系。<see cref="SameVolume"/> 取 same / different / unknown：
/// Linux 上所有挂载点在路径上都表现为 "/"，不额外调用就分辨不出来，宁可知不道也不给假结论。
/// </summary>
public class StockStorageLayoutDto
{
    public string DatabasePath { get; set; } = "";
    public string BackupDirectory { get; set; } = "";
    public string SameVolume { get; set; } = "unknown";
    public string Hint { get; set; } = "";
}

/// <summary>逐日回放里的一天：重建出来的持仓结构与最大权重</summary>
public class StockReplayDayDto
{
    public DateTime Date { get; set; }
    public int HoldingsCount { get; set; }
    public decimal MarketValue { get; set; }
    /// <summary>权重分母是否来自当天快照总资产（false = 只有持仓市值，不含现金）</summary>
    public bool WeightBaseFromSnapshot { get; set; }
    /// <summary>当天权重分母口径（snapshot / cashMissing / cashNegative）</summary>
    public string WeightBase { get; set; } = StockWeightBase.CashMissing;
    /// <summary>当天样本的可信度档（取当天各样本里最需要提醒的一档：low &gt; medium &gt; high）</summary>
    public string Quality { get; set; } = StockSampleQuality.Low;
    public string TopCode { get; set; } = "";
    public decimal TopWeight { get; set; }
}

/// <summary>逐日回放结果：用成交流水重演每个交易日的持仓，补「只在拍快照的日子才有样本」的稀疏</summary>
public class StockTradeReplayDto
{
    public DateTime GeneratedAt { get; set; } = DateTime.Now;
    public int Days { get; set; }
    public decimal Threshold { get; set; } = 0.40m;
    public DateTime? FromDate { get; set; }
    public DateTime? ToDate { get; set; }
    public int DayCount { get; set; }
    public int SampleCount { get; set; }
    public int CodeCount { get; set; }

    /// <summary>用快照明细校验过股数的条数</summary>
    public int DriftChecked { get; set; }
    /// <summary>其中股数对不上的条数（有持仓没流水）</summary>
    public int DriftMismatch { get; set; }
    public decimal DriftMaxShares { get; set; }

    /// <summary>
    /// 窗口起点股数反推为负的代码：流水不全或买卖跨窗口，这些代码的起点不可信（当天不计入回放）。
    /// </summary>
    public List<string> AnchorUnreliableCodes { get; set; } = new();

    /// <summary>实际采用的锚点模式：auto（快照优先、流水兜底）/ ledger（只用流水倒推）/ snapshot（只回放快照日）</summary>
    public string WindowAnchor { get; set; } = "auto";

    /// <summary>用快照明细股数做过锚点的天数</summary>
    public int SnapshotAnchorDays { get; set; }

    /// <summary>各档权重分母的样本条数（snapshot / cashMissing / cashNegative）</summary>
    public Dictionary<string, int> WeightBaseCounts { get; set; } = new();

    /// <summary>各可信度档的样本条数（high / medium / low）</summary>
    public Dictionary<string, int> QualityCounts { get; set; } = new();

    /// <summary>high 档样本条数（分母来自快照总资产、且股数被快照明细校验过）</summary>
    public int HighSampleCount { get; set; }
    /// <summary>high 档里权重超过阈值的样本数</summary>
    public int HighFlaggedCount { get; set; }
    /// <summary>high 档被点名样本里走满 20 个交易日的条数</summary>
    public int HighMeasured20 { get; set; }
    /// <summary>high 档被点名样本的 20 日平均涨跌 %；没有走满 20 日的样本时为 null</summary>
    public decimal? HighAvgForward20Pct { get; set; }
    /// <summary>high 档全样本（不筛选）的 20 日平均涨幅，作为 high 档自己的对照；无样本时为 null</summary>
    public decimal? HighBaselineAvgForward20Pct { get; set; }
    /// <summary>high 档被点名样本 20 日下跌的占比</summary>
    public decimal HighDownRate20 { get; set; }
    /// <summary>权重超过阈值的样本数（会被点名减仓）</summary>
    public int FlaggedCount { get; set; }
    public int Measured20 { get; set; }
    public decimal AvgForward5Pct { get; set; }
    /// <summary>
    /// 被点名样本的 20 日平均涨跌 %；没有一条走满 20 个交易日时为 null，显示「—」。
    /// 不能用 0 冒充，否则会被读成「涨跌幅恰好为 0」——这和无样本是两件事。
    /// </summary>
    public decimal? AvgForward20Pct { get; set; }
    /// <summary>不足 20 个交易日、按当前最新价折算的「短窗」样本数（与 Measured20 互斥）</summary>
    public int Measured20Short { get; set; }
    /// <summary>短窗样本的平均涨跌幅（截断值，不等于 20 日结果）</summary>
    public decimal AvgForward20ShortPct { get; set; }
    /// <summary>短窗样本平均实际走了多少个交易日</summary>
    public decimal AvgShortWindowDays { get; set; }
    public decimal DownRate20 { get; set; }
    /// <summary>全样本（不筛选）20 日平均涨幅，作为对照；没有完整 20 日样本时为 null</summary>
    public decimal? BaselineAvgForward20Pct { get; set; }

    public List<StockReplayDayDto> RecentDays { get; set; } = new();
    public List<string> Notes { get; set; } = new();
}

/// <summary>
/// 买入交易计划：把「买哪只」补成「什么价买、买多少、跌到哪止损」。
///
/// 全部由规则算出（K 线 ATR + 总资产 + 费率），不调模型，所以可复算、可解释。
/// 注意它给的是「按纪律能买多少」，不是「该不该买」——后者是 AI 推荐与规则的结论。
/// </summary>
public class StockTradePlanDto
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>参考价：有实时行情用行情价，否则用最后一根日 K 收盘</summary>
    public decimal Price { get; set; }

    /// <summary>参考价对应的日期（行情价记为今天）</summary>
    public DateTime PriceDate { get; set; }

    /// <summary>参考价是否来自实时行情（false = 用的是收盘价，非交易时段或行情不可用）</summary>
    public bool HasQuote { get; set; }

    /// <summary>ATR14（真实波幅均值，单位：元）</summary>
    public decimal Atr { get; set; }

    /// <summary>ATR / 参考价（%），波动率的相对刻度</summary>
    public decimal AtrPct { get; set; }

    /// <summary>入场区间下沿（回踩到这个价位算便宜）</summary>
    public decimal EntryLow { get; set; }

    /// <summary>入场区间上沿（高过这个价就别追）</summary>
    public decimal EntryHigh { get; set; }

    /// <summary>止损价</summary>
    public decimal StopPrice { get; set; }

    /// <summary>止损幅度（负数，%），如 -7.20 表示跌 7.2% 止损</summary>
    public decimal StopPct { get; set; }

    /// <summary>机械目标位 = 参考价 + 2 倍风险距离（不是估值结论）</summary>
    public decimal TargetPrice { get; set; }

    /// <summary>目标涨幅（%）</summary>
    public decimal TargetPct { get; set; }

    /// <summary>单票预算（元）= min(总资产 × 单票上限 − 已持有市值, 可用现金)</summary>
    public decimal Budget { get; set; }

    /// <summary>建议买入股数（整百股向下取整）</summary>
    public decimal Shares { get; set; }

    /// <summary>按参考价估算的买入金额（不含费用）</summary>
    public decimal EstAmount { get; set; }

    /// <summary>预估买入费用（佣金 + 过户费，港股通含印花税）</summary>
    public decimal EstFee { get; set; }

    /// <summary>预估占用资金 = 金额 + 费用</summary>
    public decimal EstCash { get; set; }

    /// <summary>买完之后该票占组合总资产的权重（%）</summary>
    public decimal WeightAfterPct { get; set; }

    /// <summary>触发止损时的亏损金额（元，不含卖出费用）</summary>
    public decimal RiskAmount { get; set; }

    /// <summary>该亏损占总资产（%），用来判断「这一笔亏得起吗」</summary>
    public decimal RiskPctOfAssets { get; set; }

    /// <summary>是否可执行：0 股、K 线不足、参考价无效时为 false</summary>
    public bool CanBuy { get; set; }

    /// <summary>不可执行的原因，或需要打折看的提示（缺现金记录、止损被截断等）</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>一批交易计划 + 计算时用的资产口径（便于核对「为什么是这么多股」）</summary>
public class StockTradePlanResponse
{
    public List<StockTradePlanDto> Plans { get; set; } = new();

    /// <summary>组合总资产 = 持仓市值 + 现金；无行情时持仓按成本价估算</summary>
    public decimal TotalAssets { get; set; }

    /// <summary>可用现金合计（未录现金时为 0）</summary>
    public decimal AvailableCash { get; set; }

    /// <summary>是否录入了账户现金：false 时预算只是「理论上限」，不代表买得起</summary>
    public bool CashRecorded { get; set; }

    /// <summary>单票建仓上限（占总资产 %）</summary>
    public decimal MaxPositionPct { get; set; }

    public List<string> Notes { get; set; } = new();
    public DateTime GeneratedAt { get; set; } = DateTime.Now;
}
