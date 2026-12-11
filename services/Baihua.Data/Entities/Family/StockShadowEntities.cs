using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Baihua.Data.Entities;

/// <summary>
/// 影子模拟盘配置（单行表，Id 固定为 1）。
/// 虚拟组合与真实账本完全隔离——独立表、独立服务、独立面板，
/// 仅在规则判定处复用 <c>StockPortfolioService.ApplyRules</c>（同一套阈值、同一套判定逻辑）。
/// </summary>
public class StockShadowConfig
{
    [Key]
    public int Id { get; set; } = 1;

    /// <summary>虚拟本金（初始现金）</summary>
    public decimal InitialCapital { get; set; } = 100_000m;

    /// <summary>当前可用现金（买入扣减 / 卖出回补）</summary>
    public decimal Cash { get; set; } = 100_000m;

    /// <summary>影子盘启动日期</summary>
    public DateTime StartedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 影子模拟盘持仓。与真实 StockHolding 同构但独立存储，
/// 不含 Account 字段（影子盘只有一个虚拟组合）。
/// PeakPrice 用于移动止损：建仓以来系统记录到的最高价。
/// </summary>
public class StockShadowHolding
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Shares { get; set; }
    public decimal CostPrice { get; set; }
    public DateTime OpenDate { get; set; }

    /// <summary>建仓以来最高价（移动止损用；每日快照更新）</summary>
    public decimal PeakPrice { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 影子模拟盘交易流水。只记买卖（buy/sell），不记分红（虚拟盘不配分红）。
/// </summary>
public class StockShadowTrade
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    public string Code { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>buy / sell</summary>
    public string Side { get; set; } = "buy";

    public decimal Shares { get; set; }
    public decimal Price { get; set; }

    /// <summary>成交实现盈亏（仅 sell 有值）</summary>
    public decimal RealizedPnl { get; set; }

    public DateTime TradeDate { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 影子模拟盘日终快照：每天收盘后把「市值 / 现金 / 总资产 / 收益」落一行。
/// 有了它才能画净值曲线、与真实组合对比。
/// </summary>
public class StockShadowSnapshot
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
    public int Id { get; set; }

    public DateTime SnapshotDate { get; set; }
    public int HoldingCount { get; set; }
    public decimal CostValue { get; set; }
    public decimal MarketValue { get; set; }
    public decimal Cash { get; set; }
    public decimal Equity { get; set; }
    public decimal RealProfit { get; set; }

    public DateTime CreatedAt { get; set; }
}
