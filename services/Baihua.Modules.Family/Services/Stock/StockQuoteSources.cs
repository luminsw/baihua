using Baihua.Contracts.Stock;
using System.Text;
using System.Text.RegularExpressions;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 实时行情的多源兜底（纯函数，便于单测）。
///
/// 背景：行情主源是东财 <c>push2.eastmoney.com/api/qt/ulist.np/get</c>。K 线早前就有腾讯兜底，
/// 但行情没有——而行情一挂，选股推荐、持仓市值、规则触发、卖出评估会同时失效：
/// 推荐直接抛「行情数据拉取失败」，于是 AI 建议样本一条都留不下来，复盘面板永远是空的。
/// 实测存在「东财不可达、腾讯可达」的网络环境，故补一条备源。
///
/// 腾讯 <c>qt.gtimg.cn/q=sh600036,sz000001</c> 返回 GBK 文本，每行形如
/// <c>v_sh600036="1~招商银行~600036~42.73~42.27~...";</c>，字段以 <c>~</c> 分隔。
/// 字段位置（0 基，已按实际响应逐项核对，不是照抄文档）：
/// <list type="bullet">
/// <item>1 名称、2 代码、3 现价、32 涨跌幅%、37 成交额（万元）、38 换手率%</item>
/// <item>39 市盈率、45 总市值（亿）、46 市净率</item>
/// </list>
/// 注意成交额单位是「万元」而不是元，换算成亿要除以 1e4（东财是元除以 1e8），两边口径才对得上。
/// </summary>
public static class StockQuoteSources
{
    private static readonly Regex EntryPattern = new("v_(?<sym>[a-z]{2}\\d{6})=\"(?<body>[^\"]*)\"",
        RegexOptions.Compiled);

    /// <summary>腾讯行情地址（备源）。一次最多拼 60 个代码，避免 URL 过长被截断</summary>
    public static string BuildTencentUrl(IEnumerable<string> codes)
        => "https://qt.gtimg.cn/q=" + string.Join(',', codes.Select(StockKlineSources.ToTencentSymbol));

    /// <summary>
    /// GBK 解码。腾讯返回 <c>charset=GBK</c>，直接按 UTF-8 解会把名称和分隔符一起解坏
    /// （GBK 的尾字节可以是 0x40–0x7E，正好覆盖 <c>~</c>，一旦错位字段就全串了）。
    /// 返回 false 表示解码器不可用，此时调用方应丢弃名称、只保留数字字段。
    /// </summary>
    public static (string Text, bool NamesUsable) DecodeGbk(byte[] bytes)
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return (Encoding.GetEncoding("GB18030").GetString(bytes), true);
        }
        catch
        {
            // 极端环境（缺代码页组件）：宁可名称为空，也不要写入乱码
            return (Encoding.UTF8.GetString(bytes), false);
        }
    }

    /// <summary>
    /// 解析腾讯行情文本。industryOf 按代码补行业（候选池里的既有映射）；
    /// namesUsable=false 时名称为空串，由调用方沿用已有名称。
    /// </summary>
    public static List<StockQuote> ParseTencent(
        string? text, bool namesUsable = true, Func<string, string>? industryOf = null)
    {
        var result = new List<StockQuote>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        foreach (Match m in EntryPattern.Matches(text))
        {
            var f = m.Groups["body"].Value.Split('~');
            // 需要用到 46（PB），字段不足说明响应结构变了，直接跳过而不是猜位置
            if (f.Length < 47) continue;

            var code = f[2].Trim();
            if (code.Length == 0) continue;

            var price = ToDecimal(f[3]);
            var quote = new StockQuote
            {
                Code = code,
                Name = namesUsable ? f[1].Trim() : "",
                Industry = industryOf?.Invoke(code) ?? "",
                Price = price,
                ChangePercent = ToDecimal(f[32]),
                TurnoverRate = ToDecimal(f[38]),
                Pe = ToDecimal(f[39]),
                Pb = ToDecimal(f[46]),
                MarketCapYi = ToDecimal(f[45]),
                // 成交额：万元 → 亿
                AmountYi = ToDecimal(f[37]) / 1e4m
            };
            // 停牌/无现价时现价为 0：与东财口径一致，不算有行情
            quote.HasData = price > 0;
            if (quote.HasData) result.Add(quote);
        }
        return result;
    }

    private static decimal ToDecimal(string s)
        => decimal.TryParse(s.Trim(), System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0m;
}
