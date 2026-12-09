using System.Text.Json;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 日 K 线取数的多源兜底（纯函数，便于单测）。
///
/// 背景：东财 K 线走 <c>push2his.eastmoney.com/api/qt/stock/kline/get</c>，而实时行情走
/// <c>push2.eastmoney.com/api/qt/ulist.np/get</c>。两者是不同主机/路径，实测存在「行情通、K 线不通」
/// 的网络环境（同一台机器上 push2 的 ulist 返回 200，kline 在 push2 / push2his 两个主机上都被
/// 重置连接）。K 线一旦取不到，补录历史快照、逐日回放、阈值调参、区间收益四条链路会全部退化成
/// 「按成本价估算」——结论看着正常，其实没有行情参与，所以必须有备用源。
///
/// 备用源用腾讯 <c>web.ifzq.gtimg.cn/appstock/app/fqkline/get</c>（前复权日线），
/// 并统一转换成东财 klines 那种逗号行：<c>日期,开盘,收盘,最高,最低,成交量</c>。
/// 上层解析只取 parts[0]（日期）与 parts[2]（收盘），两个源的位置恰好一致，因此不需要改解析。
/// </summary>
public static class StockKlineSources
{
    /// <summary>东财 K 线地址（主源）</summary>
    public static string BuildEastmoneyUrl(string secid, int days)
        => "https://push2his.eastmoney.com/api/qt/stock/kline/get" +
           $"?secid={secid}&fields1=f1,f2,f3,f4,f5,f6&fields2=f51,f52,f53,f54,f55,f56,f57,f58" +
           $"&klt=101&fqt=1&end=20500101&lmt={days}";

    /// <summary>腾讯 K 线地址（备源，前复权日线）</summary>
    public static string BuildTencentUrl(string code, int days)
        => $"https://web.ifzq.gtimg.cn/appstock/app/fqkline/get?param={ToTencentSymbol(code)},day,,,{days},qfq";

    /// <summary>
    /// 腾讯 K 线的另一个域名（第三路兜底）：数据结构与 <see cref="BuildTencentUrl"/> 完全一样（qfqday），
    /// 只是主机/路径不同，可以复用同一个解析。
    ///
    /// 为什么需要它：实测 <c>web.ifzq.gtimg.cn</c> 会被 WAF 拦成 501（返回一个跳转页），
    /// 而同一时刻 <c>proxy.finance.qq.com/ifzqgtimg</c> 正常返回 200。两个源都挂时，
    /// 补录/回放/调参/区间收益/交易计划这五条链路会一起失去行情，所以多留一手。
    /// </summary>
    public static string BuildTencentProxyUrl(string code, int days)
        => $"https://proxy.finance.qq.com/ifzqgtimg/appstock/app/newfqkline/get?param={ToTencentSymbol(code)},day,,,{days},qfq";

    /// <summary>
    /// 代码转腾讯行情符号。前缀规则与东财 secid 不同点：
    /// 沪市 6/9(B股)/5(ETF)/11(可转债) → sh；深市 0/3/1(ETF)/2(B股)/12(可转债) → sz；北交所 4/8 → bj。
    /// 注意 11 与 12 必须排在「1 开头」的默认分支之前，否则深市可转债会被错判成沪市。
    /// </summary>
    public static string ToTencentSymbol(string code)
    {
        var c = code.Trim();
        if (c.Length == 0) return c;
        // 已带前缀的（sh600519 / sz000001）原样返回，避免二次拼接
        if (c.StartsWith("sh", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("sz", StringComparison.OrdinalIgnoreCase) ||
            c.StartsWith("bj", StringComparison.OrdinalIgnoreCase))
            return c.ToLowerInvariant();

        if (c.StartsWith("11", StringComparison.Ordinal)) return "sh" + c;
        if (c.StartsWith("12", StringComparison.Ordinal)) return "sz" + c;
        if (c.StartsWith("6", StringComparison.Ordinal) ||
            c.StartsWith("9", StringComparison.Ordinal) ||
            c.StartsWith("5", StringComparison.Ordinal)) return "sh" + c;
        if (c.StartsWith("4", StringComparison.Ordinal) ||
            c.StartsWith("8", StringComparison.Ordinal)) return "bj" + c;
        return "sz" + c;
    }

    /// <summary>
    /// 解析东财 klines 数组；取不到返回 null（与原实现一致，由调用方决定是否降级）。
    /// </summary>
    public static List<string>? ParseEastmoney(string json) => ParseEastmoneyCore(json).Rows;

    /// <summary>
    /// 三态版：区分「源坏了」与「源正常但这只票没数据」。
    /// 调用方要用它决定指标 outcome——把两者都记成 failure 会让成功率在
    /// 「代码写错 / 停牌 / 区间无交易日」时虚报下跌。
    /// </summary>
    public static (KlineParseStatus Status, List<string>? Rows) ParseEastmoneyCore(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (KlineParseStatus.Unparseable, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Object)
            {
                // data 缺失或为 null：结构就不对，多半是接口改版或被拦成别的页
                return (KlineParseStatus.Unparseable, null);
            }
            if (!data.TryGetProperty("klines", out var klines) ||
                klines.ValueKind != JsonValueKind.Array)
            {
                // 有 data 但没有 klines 数组：这只票没数据（代码不存在 / 区间无交易日）
                return (KlineParseStatus.NoRows, null);
            }

            var rows = new List<string>(klines.GetArrayLength());
            foreach (var k in klines.EnumerateArray())
            {
                var s = k.GetString();
                if (!string.IsNullOrEmpty(s)) rows.Add(s);
            }
            return rows.Count > 0
                ? (KlineParseStatus.Rows, rows)
                : (KlineParseStatus.NoRows, null);
        }
        catch (JsonException)
        {
            return (KlineParseStatus.Unparseable, null);
        }
    }

    /// <summary>
    /// 解析腾讯 fqkline 响应，转成东财风格的行（日期,开盘,收盘,最高,最低,成交量）。
    /// 优先 qfqday（前复权），没有就退回 day（不复权）；个股停牌/代码不存在时该节点为空 → 返回 null。
    /// </summary>
    public static List<string>? ParseTencent(string json, string symbol)
        => ParseTencentCore(json, symbol).Rows;

    /// <summary>
    /// 三态版。腾讯对不存在的代码返回 <c>{"code":0,"data":{"sh999999":{"day":[]}}}</c>——
    /// 这是**源正常、这只票没数据**，不能记成源故障（真实行情验收第十六轮踩到）。
    /// </summary>
    public static (KlineParseStatus Status, List<string>? Rows) ParseTencentCore(string json, string symbol)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrWhiteSpace(symbol))
            return (KlineParseStatus.Unparseable, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return (KlineParseStatus.Unparseable, null);
            // 整棵 data 里没有这个 symbol：代码不存在或前缀映射错了，源本身是好的
            if (!data.TryGetProperty(symbol, out var node) || node.ValueKind != JsonValueKind.Object)
                return (KlineParseStatus.NoRows, null);

            JsonElement arr = default;
            var found = false;
            foreach (var name in new[] { "qfqday", "day" })
            {
                if (node.TryGetProperty(name, out var cand) && cand.ValueKind == JsonValueKind.Array)
                {
                    arr = cand;
                    found = true;
                    break;
                }
            }
            if (!found) return (KlineParseStatus.NoRows, null);

            var rows = new List<string>(arr.GetArrayLength());
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array) continue;
                var cells = new List<string>(item.GetArrayLength());
                foreach (var cell in item.EnumerateArray())
                    cells.Add(cell.ValueKind == JsonValueKind.String ? cell.GetString() ?? "" : cell.ToString());
                // 腾讯行：日期,开盘,收盘,最高,最低,成交量[...]，与东财前五项同序，直接拼接即可
                if (cells.Count >= 3 && DateTime.TryParse(cells[0], out _))
                    rows.Add(string.Join(',', cells));
            }
            return rows.Count > 0
                ? (KlineParseStatus.Rows, rows)
                : (KlineParseStatus.NoRows, null);
        }
        catch (JsonException)
        {
            return (KlineParseStatus.Unparseable, null);
        }
    }
}
