namespace Baihua.Contracts.Stock;

/// <summary>影子模拟盘配置</summary>
public class StockShadowConfigDto
{
    public decimal InitialCapital { get; set; } = 100_000m;
    public decimal Cash { get; set; } = 100_000m;
    public DateTime StartedAt { get; set; }
}

/// <summary>影子盘持仓行（已合并实时行情与规则结论）</summary>
public class StockShadowHoldingDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Shares { get; set; }
    public decimal CostPrice { get; set; }
    public DateTime OpenDate { get; set; }

    /// <summary>建仓以来最高价（移动止损参考）</summary>
    public decimal PeakPrice { get; set; }

    // 实时行情（无行情时等于成本价）
    public decimal Price { get; set; }
    public bool HasQuote { get; set; }
    public decimal MarketValue { get; set; }
    public decimal Pnl { get; set; }
    public decimal PnlPct { get; set; }
    public decimal Weight { get; set; }

    /// <summary>规则结论：hold / review / reduce</summary>
    public string Action { get; set; } = "hold";
    public string Alert { get; set; } = "";
}

/// <summary>影子盘组合总览</summary>
public class StockShadowPortfolioDto
{
    public DateTime GeneratedAt { get; set; }
    public List<StockShadowHoldingDto> Holdings { get; set; } = new();
    public decimal TotalCost { get; set; }
    public decimal TotalMarketValue { get; set; }
    public decimal TotalCash { get; set; }
    public decimal TotalEquity { get; set; }
    public decimal TotalPnl { get; set; }
    public decimal TotalPnlPct { get; set; }
    public decimal InitialCapital { get; set; }
    public int HoldingCount { get; set; }
}

/// <summary>影子盘交易记录</summary>
public class StockShadowTradeDto
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Side { get; set; } = "buy";
    public decimal Shares { get; set; }
    public decimal Price { get; set; }
    public decimal RealizedPnl { get; set; }
    public DateTime TradeDate { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>影子盘交易请求</summary>
public class StockShadowTradeRequest
{
    public string Code { get; set; } = "";
    public string Side { get; set; } = "buy";
    public decimal Shares { get; set; }
    public decimal Price { get; set; }
    public string? Note { get; set; }
}

/// <summary>影子盘快照点</summary>
public class StockShadowSnapshotDto
{
    public DateTime SnapshotDate { get; set; }
    public int HoldingCount { get; set; }
    public decimal MarketValue { get; set; }
    public decimal Cash { get; set; }
    public decimal Equity { get; set; }
    public decimal RealProfit { get; set; }
}

/// <summary>影子盘操作结果</summary>
public class StockShadowResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
}
