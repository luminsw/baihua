namespace Baihua.Contracts.Stock;

/// <summary>
/// 费率算式（纯函数）：后端算费用、前端显示「买 1 万花多少」都用同一份公式，避免两处口径。
/// </summary>
public static class StockFeeMath
{
    /// <summary>买入：佣金 max(费率×金额, 最低佣金) + 过户费</summary>
    public static decimal BuyFee(StockFeeSettings f, decimal amount)
        => Math.Max(f.MinCommission, amount * f.CommissionRate) + amount * f.TransferFeeRate;

    /// <summary>卖出：佣金 + 过户费 + 印花税</summary>
    public static decimal SellFee(StockFeeSettings f, decimal amount)
        => Math.Max(f.MinCommission, amount * f.CommissionRate) + amount * f.TransferFeeRate
           + amount * f.StampDutyRate;
}
