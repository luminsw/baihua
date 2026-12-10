namespace Baihua.Contracts.Stock;

/// <summary>
/// 单只股票的估值分位：PE / PB / PS 的当前值，以及它在过去 3 / 5 年序列里的位置。
///
/// 只放「算好的数 + 它出自哪个交易日」，**分档结论不在这里**——
/// 「≤20% 算便宜」是展示口径，改阈值不该牵动数据层，所以档位判定在
/// <c>StockUiText.ValuationBand</c>，DTO 只保证分位这个数算对。
/// </summary>
public sealed class StockValuationDto
{
    /// <summary>股票代码（6 位，如 600519）</summary>
    public string Code { get; set; } = "";

    /// <summary>名称（源里没有时由调用方补持仓名）</summary>
    public string? Name { get; set; }

    /// <summary>序列最新交易日。停牌股的序列会落后几天，所以显示这一格而不是「请求日期」</summary>
    public DateTime? TradeDate { get; set; }

    /// <summary>市盈率（TTM）</summary>
    public decimal? PeTtm { get; set; }

    /// <summary>市净率（MRQ）</summary>
    public decimal? PbMrq { get; set; }

    /// <summary>市销率（TTM）</summary>
    public decimal? PsTtm { get; set; }

    /// <summary>PE 的 5 年分位 0~100，越低越便宜。亏损或样本不足时为 null（不是 0）</summary>
    public decimal? PePct5y { get; set; }

    /// <summary>PB 的 5 年分位</summary>
    public decimal? PbPct5y { get; set; }

    /// <summary>PS 的 5 年分位</summary>
    public decimal? PsPct5y { get; set; }

    /// <summary>PE 的 3 年分位（看「近端有没有比 5 年更极端」）</summary>
    public decimal? PePct3y { get; set; }

    /// <summary>PB 的 3 年分位</summary>
    public decimal? PbPct3y { get; set; }

    /// <summary>PE 的 5 年中位数：分位 50% 但中位数偏离很远时，说明分布是偏的</summary>
    public decimal? PeMedian5y { get; set; }

    /// <summary>PB 的 5 年中位数</summary>
    public decimal? PbMedian5y { get; set; }

    /// <summary>5 年窗口内的交易日数（含 PE 为负的行，用来说明窗口是否完整）</summary>
    public int Samples5y { get; set; }

    /// <summary>3 年窗口内的交易日数</summary>
    public int Samples3y { get; set; }

    /// <summary>5 年窗口的起点（最早一条样本日期）</summary>
    public DateTime? WindowStart { get; set; }

    /// <summary>取不到数据时的原因；取到了就是 null</summary>
    public string? Error { get; set; }

    /// <summary>是否拿到了可展示的估值（当前值 + 至少一个分位或中位数）</summary>
    public bool HasData => TradeDate.HasValue && (PeTtm.HasValue || PbMrq.HasValue || PsTtm.HasValue);
}

/// <summary>估值分位列表响应（一次问一批代码，逐只给结果；单只失败不影响其余）</summary>
public sealed class StockValuationResponse
{
    public List<StockValuationDto> Items { get; set; } = new();

    /// <summary>这批数据的取数时刻（缓存命中时是当初抓取的时刻）</summary>
    public DateTime FetchedAt { get; set; }
}
