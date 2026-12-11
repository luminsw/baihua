namespace Baihua.Contracts.Stock;

/// <summary>
/// 费率算式（纯函数）：后端算费用、前端显示「买 1 万花多少」都用同一份公式，避免两处口径。
/// 按代码识别板块后取对应费率：ETF/LOF 免印花税与过户费，可转债免印花税且佣金更低，
/// 港股通印花税双向收。识别不出板块时沿用 A 股主板这套。
/// </summary>
public static class StockFeeMath
{
    /// <summary>买入：佣金 max(费率×金额, 最低佣金) + 过户费（+ 港股通买入印花税）</summary>
    public static decimal BuyFee(StockFeeSettings f, decimal amount)
        => BuyFee(f, amount, null);

    public static decimal BuyFee(StockFeeSettings f, decimal amount, string? code)
    {
        var rate = Effective(f, code);
        var fee = Math.Max(rate.MinCommission, amount * rate.CommissionRate) + amount * rate.TransferFeeRate;
        // 港股通印花税双向收；A 股/基金/可转债买入不收
        if (BoardOf(code) == StockBoard.HkConnect) fee += amount * rate.StampDutyRate;
        return fee;
    }

    /// <summary>卖出：佣金 + 过户费 + 印花税</summary>
    public static decimal SellFee(StockFeeSettings f, decimal amount)
        => SellFee(f, amount, null);

    public static decimal SellFee(StockFeeSettings f, decimal amount, string? code)
    {
        var rate = Effective(f, code);
        return Math.Max(rate.MinCommission, amount * rate.CommissionRate)
               + amount * rate.TransferFeeRate
               + amount * rate.StampDutyRate;
    }

    /// <summary>取该代码适用的费率：主板/科创/创业板/北交所/ B 股用顶层那套，其余走板块覆盖</summary>
    public static StockFeeBoardSettings Effective(StockFeeSettings f, string? code)
    {
        var board = BoardOf(code);
        if (board == StockBoard.Fund && f.Fund != null) return f.Fund;
        if (board == StockBoard.ConvertibleBond && f.Bond != null) return f.Bond;
        if (board == StockBoard.HkConnect && f.HkConnect != null) return f.HkConnect;
        return new StockFeeBoardSettings
        {
            CommissionRate = f.CommissionRate,
            MinCommission = f.MinCommission,
            TransferFeeRate = f.TransferFeeRate,
            StampDutyRate = f.StampDutyRate
        };
    }

    /// <summary>
    /// 板块识别（按代码段，纯规则）：
    /// 沪市 51/56/58（ETF）、50（LOF/公募 REITs）、深市 15/16/18 → 基金；11/12 开头 → 可转债；
    /// 5 位数字（00700）或带 .HK 后缀 → 港股通；其余按 A 股。
    /// </summary>
    public static StockBoard BoardOf(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return StockBoard.AShare;
        var c = code.Trim().ToUpperInvariant();
        if (c.EndsWith(".HK", StringComparison.Ordinal)) return StockBoard.HkConnect;
        // 港股 5 位代码（如 00700）；A 股/基金/债券都是 6 位
        if (c.Length == 5 && c.All(char.IsDigit)) return StockBoard.HkConnect;
        if (c.Length != 6) return StockBoard.AShare;
        if (c.StartsWith("11", StringComparison.Ordinal) || c.StartsWith("12", StringComparison.Ordinal))
            return StockBoard.ConvertibleBond;
        // 51/56/58 沪市 ETF、50 沪市 LOF+公募 REITs（501/502/505/506/508）、
        // 15/16/18 深市 ETF/LOF。漏掉 50 段会让 LOF/REITs 按 A 股收 0.05% 印花税 + 0.001% 过户费。
        if (c.StartsWith("51", StringComparison.Ordinal) || c.StartsWith("56", StringComparison.Ordinal)
            || c.StartsWith("58", StringComparison.Ordinal) || c.StartsWith("50", StringComparison.Ordinal)
            || c.StartsWith("15", StringComparison.Ordinal)
            || c.StartsWith("16", StringComparison.Ordinal) || c.StartsWith("18", StringComparison.Ordinal))
            return StockBoard.Fund;
        return StockBoard.AShare;
    }

    /// <summary>板块名（提示文案用）</summary>
    public static string BoardName(string? code) => BoardOf(code) switch
    {
        StockBoard.Fund => "ETF/LOF",
        StockBoard.ConvertibleBond => "可转债",
        StockBoard.HkConnect => "港股通",
        _ => "A 股"
    };
}

public enum StockBoard
{
    AShare,
    Fund,
    ConvertibleBond,
    HkConnect
}
