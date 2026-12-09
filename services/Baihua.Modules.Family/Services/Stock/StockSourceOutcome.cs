namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 数据源一次尝试的结果分类。三个值同时用作指标 <c>outcome</c> 标签。
///
/// 为什么必须三分：<c>stock.quote.requests</c> / <c>stock.kline.attempts</c> 存在的意义就是
/// 回答「东财今天挂了几成」（见 <see cref="StockMetricsService"/> 的注释）。如果把
/// 「源正常但这只票没数据」也算成 failure，那么**代码写错、全部停牌、区间内没有交易日**
/// 都会让成功率虚报下跌——而这三种情况下源一点问题都没有，值班的人会被误导去查网络。
///
/// 这条是真实行情验收（第十六轮）暴露的：当时主源东财确实挂了，指标里 failure 数量对得上，
/// 但同一套判据在「腾讯源对不存在代码返回 <c>v_pv_none_match</c>」时也会记 failure，
/// 两种完全不同的原因被压进同一个标签。
/// </summary>
public static class StockSourceOutcome
{
    /// <summary>源正常响应，且拿到了可用数据</summary>
    public const string Success = "success";

    /// <summary>
    /// 源正常响应（HTTP 2xx + 响应结构可识别），但这只票 / 这批票没有可用数据：
    /// 代码不存在、停牌无现价、区间内没有交易日。**不代表源有问题**。
    /// </summary>
    public const string NoData = "nodata";

    /// <summary>
    /// 源不可用：传输失败、非 2xx、响应不是预期的 JSON 结构（接口改版 / WAF 拦截页）。
    /// 只有这一类才应该拉低成功率、触发告警。
    /// </summary>
    public const string Failure = "failure";
}

/// <summary>
/// K 线解析的三态结果。<see cref="Unparseable"/> 与 <see cref="NoRows"/> 必须分开：
/// 前者是「源坏了 / 接口改版 / 被 WAF 拦成 HTML」，后者是「源好好的、只是这只票没数据」。
/// </summary>
public enum KlineParseStatus
{
    /// <summary>拿到了行</summary>
    Rows,

    /// <summary>响应结构可识别，但这个代码在这个区间没有行</summary>
    NoRows,

    /// <summary>响应不是预期的 JSON 结构（接口改版 / 拦截页 / 传输截断）</summary>
    Unparseable
}
