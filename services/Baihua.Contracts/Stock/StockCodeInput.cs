namespace Baihua.Contracts.Stock;

/// <summary>
/// 「用户输入的一串证券代码」解析：容忍英文/中文逗号、空格、分号、换行，去空、去重、保序。
///
/// 为什么单独抽出来：MCP 与 Controller 各自写了一份 <c>Split(',')</c>，口径并不一致——
/// 传「600519，000858」（中文逗号，中文输入法下的默认逗号）时，只有一部分入口能拆对，
/// 另一部分会把整串当成一个代码去查，最后拿回「查无此代码」的空结果而不报错。
/// 这类静默降级比报错更难查，所以统一到一处。
/// </summary>
public static class StockCodeInput
{
    // 全角空格（U+3000）与顿号（、）是中文输入法下最常见的分隔符：
    // 缺了它们，'600519、000858' 会被整串当成一个代码，行情/估值静默返回空。
    private static readonly char[] Separators = { ',', '，', ';', '；', '、', ' ', '\u3000', '\t', '\r', '\n' };

    /// <summary>解析代码清单；null/空白返回空列表。</summary>
    public static List<string> Parse(string? codes)
        => (codes ?? "")
            .Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
}
