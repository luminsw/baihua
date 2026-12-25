using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Baihua.Data.Entities;

/// <summary>
/// 股票持仓（家庭投资账本，P1）。
/// 一条 = 一个标的的合并仓位；同一代码再次买入时按加权成本合并，不新增行。
/// </summary>
public class StockHolding
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    /// <summary>证券代码（6 位，如 600036）</summary>
    public string Code { get; set; } = "";

    /// <summary>名称（录入时由行情接口带出，离线时允许手填）</summary>
    public string Name { get; set; } = "";

    /// <summary>持股数量（整手，100 的整数倍）</summary>
    public decimal Shares { get; set; }

    /// <summary>摊薄成本价（含费用）</summary>
    public decimal CostPrice { get; set; }

    /// <summary>建仓日</summary>
    public DateTime OpenDate { get; set; }

    /// <summary>账户标识（招行/华泰…，多账户预留）</summary>
    public string Account { get; set; } = "";

    public string Note { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 股票交易流水：买入/卖出/分红。
/// 用于事后归因（"这笔到底赚了多少、扣了多少费用"），不参与成本计算（成本以持仓摊薄价为准）。
/// </summary>
public class StockTrade
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    public string Code { get; set; } = "";

    /// <summary>账户标识（多账户隔离；空串表示未指定账户）</summary>
    public string Account { get; set; } = "";

    /// <summary>buy / sell / dividend</summary>
    public string Side { get; set; } = "buy";

    public decimal Shares { get; set; }

    public decimal Price { get; set; }

    /// <summary>本次交易费用（佣金 + 印花税 + 过户费）</summary>
    public decimal Fee { get; set; }

    /// <summary>成交实现盈亏（仅 sell 有值，可为负）</summary>
    public decimal RealizedPnl { get; set; }

    public DateTime TradeDate { get; set; }

    public string Note { get; set; } = "";

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 出入金记录（入金 deposit / 出金 withdraw）。
/// 累计净入金就是「本金」，真实收益 = 总资产（市值 + 现金）− 本金；
/// 只靠市值涨跌算收益会把入金/出金当成盈利，长期定投尤其失真。
/// </summary>
public class StockCapitalFlow
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    public string Account { get; set; } = "";

    /// <summary>deposit（入金）/ withdraw（出金）</summary>
    public string Type { get; set; } = "deposit";

    /// <summary>金额，恒为正；方向由 Type 决定</summary>
    public decimal Amount { get; set; }

    public DateTime FlowDate { get; set; }

    public string Note { get; set; } = "";

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 日终快照：每天收盘后把「每账户的市值/现金/总资产/本金/真实收益」落一行。
/// 有了它才能画净值曲线、做回测/区间收益，也让「历史上某天到底赚多少」可复算——
/// 只靠当前持仓推历史，一旦卖出/换仓就没有痕迹了。
/// </summary>
public class StockDailySnapshot
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    /// <summary>快照日期（当天 00:00，本地时区）</summary>
    public DateTime SnapshotDate { get; set; }

    /// <summary>账户标识（空串 = 未指定账户），与持仓/现金同一套命名</summary>
    public string Account { get; set; } = "";

    /// <summary>当日持仓条数</summary>
    public int HoldingCount { get; set; }

    /// <summary>持仓成本金额</summary>
    public decimal CostValue { get; set; }

    /// <summary>持仓市值（收盘价 × 股数）</summary>
    public decimal MarketValue { get; set; }

    /// <summary>账户现金</summary>
    public decimal Cash { get; set; }

    /// <summary>总资产 = 市值 + 现金</summary>
    public decimal Equity { get; set; }

    /// <summary>截至当日累计本金（净入金）</summary>
    public decimal Principal { get; set; }

    /// <summary>真实收益 = 总资产 − 本金</summary>
    public decimal RealProfit { get; set; }

    /// <summary>最近写入时间（UTC）；盘中补记会被收盘快照覆盖，调度器靠它判断「收盘后是否已重记」</summary>
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 基准指数日收盘：每天每个基准一行（沪深300 / 创业板指等）。
///
/// 为什么单独一张表、而不是给 <see cref="StockDailySnapshot"/> 加字段：
/// 1. 基准是**市场级**数据，塞进按账户的快照会按账户数重复存同一份收盘价；
/// 2. 新增表由 <see cref="DatabaseInitializer"/> 自动补齐，不必对已有库做 ALTER——
///    而现有 5MB+ 的库里装着真实账本，能在不碰它的前提下加能力就不碰。
///
/// 有了它，才能回答「我到底是赚了钱，还是只是大盘涨了」：
/// 组合净值曲线上叠一条基准曲线，相对收益才是可归因的。
/// </summary>
public class StockBenchmarkDaily
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    /// <summary>交易日（当天 00:00，本地时区）</summary>
    public DateTime TradeDate { get; set; }

    /// <summary>基准指数代码（带交易所后缀，如 000300.SH）</summary>
    public string Code { get; set; } = "";

    /// <summary>指数名称（如 沪深300）</summary>
    public string Name { get; set; } = "";

    /// <summary>收盘点位。盘中重记时为当时点位，收盘后重记即为收盘价</summary>
    public decimal Close { get; set; }

    /// <summary>最近写入时间（UTC）；同一天重记会被覆盖</summary>
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 规则信号日志：每次日终快照时把每只持仓的规则结论（hold/review/reduce）落一行。
/// 没有它就只能看到「今天该减仓」，永远无法回答「上次让你减仓的那只后来跌了没有」。
/// </summary>
public class StockRuleSignal
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    /// <summary>信号日期（当天 00:00）</summary>
    public DateTime SignalDate { get; set; }

    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Account { get; set; } = "";

    /// <summary>当时该标的的权重（0–1）</summary>
    public decimal Weight { get; set; }

    /// <summary>当时的价格（无行情时按成本价）</summary>
    public decimal Price { get; set; }

    /// <summary>hold / review / reduce</summary>
    public string Action { get; set; } = "hold";

    /// <summary>触发的规则提示（多条用「；」连接）</summary>
    public string Alert { get; set; } = "";

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// AI 选股建议日志：每次真实的模型调用落一批（同一次推荐最多 10 行，共享 <see cref="BatchId"/>）。
/// 没有它就只能看到「今天推了哪 10 只」，永远无法回答「上次推的那批后来涨了没有」——
/// 缓存只是 10 分钟的结果复用，不是可回测的历史样本。
/// 只记录模型真实输出，缓存命中不写，避免一次刷新变成 N 份重复样本。
/// </summary>
public class StockAiRecommendation
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    /// <summary>批次号（同一次推荐共享，用于按批统计命中率）</summary>
    public string BatchId { get; set; } = "";

    /// <summary>生成时间（模型返回时刻，不是 K 线日期）</summary>
    public DateTime GeneratedAt { get; set; }

    /// <summary>建议方向：buy 选股买入 / sell 建议卖出或规避</summary>
    public string Direction { get; set; } = "buy";

    /// <summary>模型供应商标识与模型名（换模型后样本要能分开看）</summary>
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";

    /// <summary>分析条件：策略 / 行业 / 周期（null 表示未限定）</summary>
    public string? Strategy { get; set; }
    public string? Industry { get; set; }
    public string? Horizon { get; set; }

    public string Code { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>批次内排名（1 = 建议度最高）</summary>
    public int Rank { get; set; }

    /// <summary>建议度 / 卖出紧迫度 0–100</summary>
    public int Score { get; set; }

    /// <summary>模型给出的动作（买入/关注/观望/卖出…，原样保存）</summary>
    public string Action { get; set; } = "";

    public string Reason { get; set; } = "";

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 账户可用现金（可选）。有了它，权重分母才是「账户总资产 = 持仓市值 + 现金」，
/// 5 万本金里只买 1 万股票才不会被误判成 100% 集中度；没记录现金时退回「占持仓市值」的老口径。
/// </summary>
public class StockAccountCash
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    /// <summary>账户标识（空串 = 未指定账户，与持仓的 Account 用同一套命名）</summary>
    public string Account { get; set; } = "";

    /// <summary>可用现金（元）</summary>
    public decimal Cash { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 快照日的逐条持仓明细：账户级快照只能算净值，明细才能回答「那天到底持了什么、各占多少」，
/// 也是阈值调参做组合回放的唯一数据来源。
/// </summary>
public class StockSnapshotHolding
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    /// <summary>快照日期（当天 00:00，本地时区）</summary>
    public DateTime SnapshotDate { get; set; }

    /// <summary>账户标识（空串 = 未指定账户）</summary>
    public string Account { get; set; } = "";

    /// <summary>证券代码</summary>
    public string Code { get; set; } = "";

    /// <summary>名称</summary>
    public string Name { get; set; } = "";

    /// <summary>当时持有股数</summary>
    public decimal Shares { get; set; }

    /// <summary>当时摊薄成本价</summary>
    public decimal CostPrice { get; set; }

    /// <summary>快照时用的价格（收盘价；无行情时为成本价占位）</summary>
    public decimal Price { get; set; }

    /// <summary>市值 = 股数 × 价格</summary>
    public decimal MarketValue { get; set; }

    public DateTime CreatedAt { get; set; }
}
/// <summary>
/// 投资政策单（单行表，Id 固定为 1）：把「本金 / 期限 / 能亏多少」换算成股、债、现金的目标比例。
///
/// 为什么独立成表而不是给 StockHoldings 加列：本库的初始化只补「缺失的表」，
/// 不给已存在的表加列（见 <c>DatabaseInitializer</c>）；加列会让老库启动后直接「no such column」。
/// 目标比例本身也不落库——它是政策的函数，存下来改规则之后就有两套真相。
/// </summary>
public class StockAllocationPolicy
{
    /// <summary>固定 1：家庭只有一张政策单（加多档等于又回到「没有政策」）</summary>
    [Key]
    public int Id { get; set; } = 1;

    /// <summary>这笔投资打算放多少钱（用户视角的本金；与总资产的差就是盈亏）</summary>
    public decimal Principal { get; set; }

    /// <summary>计划投资年限（0 = 未填，按 3 年推导）</summary>
    public decimal TermYears { get; set; }

    /// <summary>能承受的最大回撤（正数，如 20 表示跌两成还拿得住）</summary>
    public decimal MaxDrawdownPct { get; set; }

    /// <summary>手动指定的股票比例（%）；三项都填且合计 100 时按手动，否则按规则推导</summary>
    public decimal? StockPct { get; set; }

    /// <summary>手动指定的债券比例（%），含义同 <see cref="StockPct"/></summary>
    public decimal? BondPct { get; set; }

    /// <summary>手动指定的现金比例（%），含义同 <see cref="StockPct"/></summary>
    public decimal? CashPct { get; set; }

    public string Note { get; set; } = "";

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 持仓的投资计划（可空）：打算持到什么时候、到什么价、什么条件放弃。
///
/// 独立成表而不是给 StockHoldings 加列——本库初始化只补「缺失的表」，不给已有表加列。
/// 与持仓按 (代码, 账户) 一一对应；删持仓时一并删掉，避免同代码再买入时看到上一轮的计划。
/// </summary>
public class StockHoldingPlan
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    /// <summary>证券代码</summary>
    public string Code { get; set; } = "";

    /// <summary>账户标识（空串 = 未指定账户）</summary>
    public string Account { get; set; } = "";

    /// <summary>计划持到什么时候（null = 没设期限）；到期只是「提醒复核」，不是卖出信号</summary>
    public DateTime? HoldUntil { get; set; }

    /// <summary>目标价（null = 没设）：到了就是「该按计划处理」，不是自动止盈</summary>
    public decimal? TargetPrice { get; set; }

    /// <summary>退出条件（自由文本）：写下来是为了半年后还能想起当初为什么买</summary>
    public string ExitNote { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 规则阈值的本地覆盖（单行，Id 固定 1）。
///
/// 每个字段都**可空**，null 表示「没改过，跟着代码默认走」——这样代码里的默认值以后调整时，
/// 没动过这一项的用户会自动跟上新默认，而不是被钉在某个历史版本上。
///
/// 独立成表而不是给别的表加列：本库初始化只补「缺失的表」，不给已有表加列。
/// 只存「用户明确采纳过的档位」，所以这里没有「当前生效值」的概念，
/// 生效值 = 库里的非空项 + 代码默认（由 StockRuleThresholds 合成）。
/// </summary>
public class StockRuleSetting
{
    /// <summary>固定 1：一套阈值，全家共用</summary>
    [Key]
    public int Id { get; set; } = 1;

    /// <summary>单票权重上限（0.40 = 40%）；null = 用代码默认</summary>
    public decimal? MaxSingleWeight { get; set; }

    /// <summary>止损线（0.85 = 成本的 85%）；null = 用代码默认</summary>
    public decimal? StopLossRatio { get; set; }

    /// <summary>移动止损的回撤比例（0.10 = 从最高价回落 10%）；null = 用代码默认</summary>
    public decimal? TrailingStopRatio { get; set; }

    /// <summary>分批止盈线（0.30 = 浮盈 30%）；null = 用代码默认</summary>
    public decimal? TakeProfitRatio { get; set; }

    /// <summary>集中度规则的最小持仓数（少于几只不判超配）；null = 用代码默认</summary>
    public int? MinHoldingsForConcentration { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 不进调参表的规则参数：目前只有「减仓目标权重」。
///
/// 单独一张表而不是给 <see cref="StockRuleSetting"/> 加列：本库初始化只补缺失的表、不给已有表加列，
/// 加一列会让所有已存在的库在第一次查询时报「no such column」。
/// 同样只存「用户明确改过的值」，null = 跟代码默认。
/// </summary>
public class StockRuleKnobSetting
{
    /// <summary>固定 1：一套参数，全家共用</summary>
    [Key]
    public int Id { get; set; } = 1;

    /// <summary>集中度触发减仓后要减到的权重（0.3333… = 1/3）；null = 用代码默认</summary>
    public decimal? ReduceTargetWeight { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 行情与持仓分析报告：AI 做完分析后把成果（md / html 全文）存进来，人和其它 AI 回读。
///
/// 为什么独立成表：本库初始化只补「缺失的表」，不给已存在的表加列；而且报告与账本
/// 是完全不同的两类数据——报告不参与任何组合计算，删掉也不会让权重或盈亏算错。
/// 一次保存 = 一条独立快照，不做原地修改（修订就新增一条），所以没有 UpdatedAt。
/// 正文原样保存、不转义：html 报告常带图表与内联脚本，转义会让浏览器打开时变成一堆文本。
/// </summary>
public class StockAnalysisReport
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    /// <summary>标题</summary>
    public string Title { get; set; } = "";

    /// <summary>md / html（小写）</summary>
    public string Format { get; set; } = "md";

    /// <summary>正文全文</summary>
    public string Content { get; set; } = "";

    /// <summary>一句话摘要 / TL;DR</summary>
    public string Summary { get; set; } = "";

    /// <summary>产出者（模型名 / agent 名 / 人名）</summary>
    public string Author { get; set; } = "";

    /// <summary>关联标的，逗号分隔的 6 位代码</summary>
    public string Codes { get; set; } = "";

    /// <summary>报告所依据行情的时点</summary>
    public DateTime? AsOf { get; set; }

    /// <summary>逗号分隔标签</summary>
    public string Tags { get; set; } = "";

    /// <summary>生成时调用过的 MCP 工具名（逗号分隔）</summary>
    public string SourceTools { get; set; } = "";

    /// <summary>正文字符数，列举时不读全文也能看出体量</summary>
    public int ContentLength { get; set; }

    public DateTime CreatedAt { get; set; }
}
