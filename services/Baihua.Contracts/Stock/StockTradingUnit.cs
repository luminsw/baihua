namespace Baihua.Contracts.Stock;

/// <summary>
/// A 股交易单位（买入申报数量规则，纯函数，前后端共用）：
/// 主板/创业板按 100 股整数倍；科创板 688/689 为 200 股起、1 股递增；
/// 北交所 43/83/87/88/92 开头为 100 股起、1 股递增。
/// 卖出不受此限制（送股/配股/历史余量的零股必须能卖掉），所以这里只用于买入与手工录入。
/// </summary>
public static class StockTradingUnit
{
    /// <summary>科创板：688（主板科创板）、689（CDR）</summary>
    public static bool IsStarMarket(string? code)
        => code is { Length: >= 3 } && (code.StartsWith("688", StringComparison.Ordinal) || code.StartsWith("689", StringComparison.Ordinal));

    /// <summary>北交所：43/83/87/88 老代码段 + 92 新代码段</summary>
    public static bool IsBeijing(string? code)
        => code is { Length: 6 } && (
            code.StartsWith("43", StringComparison.Ordinal)
            || code.StartsWith("83", StringComparison.Ordinal)
            || code.StartsWith("87", StringComparison.Ordinal)
            || code.StartsWith("88", StringComparison.Ordinal)
            || code.StartsWith("92", StringComparison.Ordinal));

    /// <summary>最小申报数量</summary>
    public static decimal MinShares(string? code) => IsStarMarket(code) ? 200m : 100m;

    /// <summary>递增单位（100 = 整手递增；1 = 每股递增）</summary>
    public static decimal Step(string? code)
        => IsStarMarket(code) || IsBeijing(code) ? 1m : 100m;

    /// <summary>规则说明，用于错误提示与前端提示文案</summary>
    public static string Rule(string? code)
        => IsStarMarket(code) ? "科创板 200 股起、1 股递增"
        : IsBeijing(code) ? "北交所 100 股起、1 股递增"
        : "主板/创业板按 100 股整数倍";

    /// <summary>校验申报数量，返回 null 表示合法</summary>
    public static string? Validate(decimal shares, string? code)
    {
        if (shares <= 0) return "数量必须大于 0";
        if (shares != decimal.Truncate(shares)) return "数量必须是整数股";

        var min = MinShares(code);
        var step = Step(code);
        if (shares < min)
            return $"{Rule(code)}，当前 {shares:N0} 股不足最小申报 {min:N0} 股";
        if (step >= 100m && shares % step != 0)
            return $"{Rule(code)}，当前 {shares:N0} 股不是 {step:N0} 的整数倍";
        return null;
    }
}
