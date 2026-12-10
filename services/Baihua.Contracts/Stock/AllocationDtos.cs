namespace Baihua.Contracts.Stock;

/// <summary>
/// 投资政策单（读）：三个输入 + 推导出来的目标比例。
/// 目标比例由 <see cref="StockAllocationRules"/> 现算，不落库——存下来等于把「规则结果」变成第二个真源。
/// </summary>
public class StockAllocationPolicyDto
{
    /// <summary>库里是否存过政策；false 时其余字段是按默认值（3 年 / 20% 回撤）预填的草稿</summary>
    public bool HasPolicy { get; set; }

    /// <summary>这笔投资打算放多少钱</summary>
    public decimal Principal { get; set; }

    /// <summary>计划投资年限（0 = 未填）</summary>
    public decimal TermYears { get; set; }

    /// <summary>能承受的最大回撤（%，正数）</summary>
    public decimal MaxDrawdownPct { get; set; }

    /// <summary>手动股票比例（%，三项都填且合计 100 才生效）</summary>
    public decimal? StockPct { get; set; }

    /// <summary>手动债券比例（%）</summary>
    public decimal? BondPct { get; set; }

    /// <summary>手动现金比例（%）</summary>
    public decimal? CashPct { get; set; }

    public string Note { get; set; } = "";

    public DateTime? UpdatedAt { get; set; }

    /// <summary>目标股票比例（%）</summary>
    public decimal StockTargetPct { get; set; }

    /// <summary>目标债券比例（%）</summary>
    public decimal BondTargetPct { get; set; }

    /// <summary>目标现金比例（%）</summary>
    public decimal CashTargetPct { get; set; }

    /// <summary>风险档位：conservative / steady / balanced / aggressive</summary>
    public string Risk { get; set; } = "steady";

    /// <summary>true = 用了手动比例；false = 按期限与回撤推导</summary>
    public bool Manual { get; set; }

    /// <summary>这一步怎么算出来的（逐条给依据，面板直接列出来）</summary>
    public List<string> Notes { get; set; } = new();
}

/// <summary>保存政策单的请求（字段含义同 <see cref="StockAllocationPolicyDto"/>）</summary>
public class StockAllocationSaveRequest
{
    public decimal Principal { get; set; }
    public decimal TermYears { get; set; }
    public decimal MaxDrawdownPct { get; set; }
    public decimal? StockPct { get; set; }
    public decimal? BondPct { get; set; }
    public decimal? CashPct { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>保存结果：校验失败把原因带回来，而不是抛 500</summary>
public class StockAllocationSaveResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = "";

    /// <summary>保存后的政策（含重算的目标比例）；失败时为 null</summary>
    public StockAllocationPolicyDto? Policy { get; set; }
}

/// <summary>
/// 一档配置的实际偏离。<c>Action</c> 只给方向，句子由界面拼——金额和比例都要带千分位与单位，
/// 在服务端拼好只会导致中英文同时改两处。
/// </summary>
public class StockAllocationGapDto
{
    /// <summary>stock / bond / cash</summary>
    public string Bucket { get; set; } = "stock";

    public decimal TargetPct { get; set; }

    /// <summary>实际占比（%）；债券不在账本内，恒为 null</summary>
    public decimal? ActualPct { get; set; }

    /// <summary>目标金额（按总资产折算）</summary>
    public decimal TargetAmount { get; set; }

    /// <summary>需要调整的金额（正数；0 = 不用动）</summary>
    public decimal Amount { get; set; }

    /// <summary>over（比目标多）/ under（比目标少）/ hold（在容忍带内）/ self（账本外，自行配置）
    /// 只给「多还是少」，具体动作（卖股票 / 补现金）由界面按类别拼——同一句「超配」对股票是卖、对现金是买。</summary>
    public string Action { get; set; } = "hold";
}
