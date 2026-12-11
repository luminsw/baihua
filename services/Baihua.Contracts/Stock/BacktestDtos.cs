namespace Baihua.Contracts.Stock;

/// <summary>
/// 策略回测请求（GET query 绑定）。只做只读分析，不写任何账本。
///
/// 阈值五项全部可选：不传 = 用库里当前生效设置（A13 的 StockRuleSettings），
/// 传了 = 本次回测用指定档位——这样调参面板可以直接「换一档跑一次」对比证据。
/// </summary>
public class StockBacktestRequestDto
{
    /// <summary>逗号/分号分隔的代码列表；留空 = 用当前持仓的代码</summary>
    public string? Codes { get; set; }

    /// <summary>回看窗口（自然日），默认 365，范围 30–1095</summary>
    public int Days { get; set; } = 365;

    /// <summary>虚拟本金，默认 10 万</summary>
    public decimal InitialCapital { get; set; } = 100_000m;

    public decimal? MaxSingleWeight { get; set; }
    public decimal? StopLossRatio { get; set; }
    public decimal? TrailingStopRatio { get; set; }
    public decimal? TakeProfitRatio { get; set; }
    public int? MinHoldingsForConcentration { get; set; }
}

/// <summary>回测结果：规则证据为主，净值对比为辅（简化口径，见 Notes）</summary>
public class StockBacktestResultDto
{
    public DateTime GeneratedAt { get; set; }
    public List<string> Codes { get; set; } = new();
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }

    /// <summary>窗口内实际参与统计的交易日数</summary>
    public int TradingDays { get; set; }

    public decimal InitialCapital { get; set; }

    /// <summary>本次回测实际生效的阈值（回显，便于对比不同档位的报告）</summary>
    public StockRuleThresholds Thresholds { get; set; } = StockRuleThresholds.Default;

    /// <summary>逐规则证据：触发次数 / 信号后 5·20 日均涨跌 / 与基准对比</summary>
    public List<StockBacktestRuleStatDto> Rules { get; set; } = new();

    /// <summary>跟信号机械执行的组合（简化口径）</summary>
    public StockBacktestNavDto Strategy { get; set; } = new();

    /// <summary>同篮子买入持有（基准）</summary>
    public StockBacktestNavDto Baseline { get; set; } = new();

    public List<StockBacktestTradeDto> Trades { get; set; } = new();
    public List<StockBacktestSignalDto> Signals { get; set; } = new();
    public bool TradesTruncated { get; set; }
    public bool SignalsTruncated { get; set; }

    /// <summary>逐日净值点（策略 vs 买入持有），窗口内每天一个点</summary>
    public List<StockBacktestNavPointDto> Nav { get; set; } = new();

    /// <summary>无条件基准：窗口内随便挑一天的 5 / 20 日前瞻收益均值（%）</summary>
    public decimal BaselineAvgForward5Pct { get; set; }
    public decimal? BaselineAvgForward20Pct { get; set; }

    /// <summary>口径与排除项说明（机械执行口径、S3 估值未纳入、费用未计…）</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>逐日净值点</summary>
public class StockBacktestNavPointDto
{
    public DateTime Date { get; set; }
    public decimal StrategyNav { get; set; }
    public decimal BaselineNav { get; set; }
}

/// <summary>单条规则的回测证据</summary>
public class StockBacktestRuleStatDto
{
    /// <summary>规则 key：stoploss / trailing / takeprofit / timestop / concentration</summary>
    public string Rule { get; set; } = "";

    /// <summary>中文名（止损线 / 移动止损 / 分批止盈 / 时间止损 / 集中度）</summary>
    public string Label { get; set; } = "";

    /// <summary>触发「段」数（连续触发只算一段，避免重复计数灌水）</summary>
    public int Episodes { get; set; }

    public int Measured5 { get; set; }
    public int Measured20 { get; set; }

    /// <summary>触发段起点后 5 / 20 个交易日均涨跌（%）</summary>
    public decimal AvgForward5Pct { get; set; }
    public decimal? AvgForward20Pct { get; set; }

    /// <summary>窗口内所有交易日的无条件基准（同代码同期）</summary>
    public decimal BaselineAvgForward5Pct { get; set; }
    public decimal? BaselineAvgForward20Pct { get; set; }

    /// <summary>触发段起点后 20 日下跌的占比（%）——警示类规则越高越说明抓得准</summary>
    public decimal HitRate20Pct { get; set; }
}

/// <summary>一条净值线的汇总（跟信号执行 / 买入持有）</summary>
public class StockBacktestNavDto
{
    public decimal FinalEquity { get; set; }

    /// <summary>区间收益（%）</summary>
    public decimal ReturnPct { get; set; }

    /// <summary>最大回撤（%）：任意时点相对历史峰值的最大跌幅</summary>
    public decimal MaxDrawdownPct { get; set; }

    /// <summary>清仓次数（基准恒为 0）</summary>
    public int ExitCount { get; set; }

    /// <summary>成交笔数（含减仓）</summary>
    public int TradeCount { get; set; }
}

/// <summary>回测里的一笔机械成交（下一日收盘执行）</summary>
public class StockBacktestTradeDto
{
    public DateTime Date { get; set; }
    public string Code { get; set; } = "";

    /// <summary>exit = 清仓（止损/移动止损触发）；trim = 减仓（集中度触发）</summary>
    public string Kind { get; set; } = "";

    public decimal Shares { get; set; }
    public decimal Price { get; set; }
    public decimal Proceeds { get; set; }

    /// <summary>触发规则 key</summary>
    public string Trigger { get; set; } = "";
}

/// <summary>回测里的一条规则触发（段起点）</summary>
public class StockBacktestSignalDto
{
    public DateTime Date { get; set; }
    public string Code { get; set; } = "";
    public string Rule { get; set; } = "";
    public decimal Price { get; set; }

    /// <summary>规则判定动作：hold / review / reduce</summary>
    public string Action { get; set; } = "";

    public decimal? Forward5Pct { get; set; }
    public decimal? Forward20Pct { get; set; }
}
