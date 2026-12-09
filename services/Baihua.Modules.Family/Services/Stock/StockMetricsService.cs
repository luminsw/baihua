using System.Diagnostics;
using System.Diagnostics.Metrics;
using Baihua.Modules.Family.Services.Stock;

namespace Baihua.Modules.Family.Services;

/// <summary>
/// 股票模块的可观测指标：接口耗时、行情源成功率、K 线源成功率、缓存命中。
///
/// 为什么单开一个 Meter，而不是复用 <c>ServiceMetrics</c>：
/// 现有的 <c>ServiceMetricsMiddleware</c> 只记「总耗时 + 是否错误」，**没有端点标签**，
/// 所以查不到「是复盘慢还是行情慢」。这里用标签区分端点与数据源，
/// 才能在 OpenObserve 上直接按 <c>outcome=failure</c> 聚合出「东财今天挂了几成」。
///
/// 指标名统一以 <c>stock.</c> 开头，与既有的 <c>http.*</c> / <c>ai.*</c> 不冲突。
/// </summary>
public sealed class StockMetricsService : IDisposable
{
    public const string MeterName = "Baihua.Stock";

    private readonly Meter _meter;

    private readonly Histogram<double> _apiDuration;
    private readonly Counter<long> _apiRequests;
    private readonly Histogram<double> _quoteDuration;
    private readonly Counter<long> _quoteRequests;
    private readonly Counter<long> _quoteRecords;
    private readonly Histogram<double> _klineDuration;
    private readonly Counter<long> _klineAttempts;
    private readonly Counter<long> _klineRecords;
    private readonly Counter<long> _cacheRequests;
    private readonly Counter<long> _cooldownSkips;

    public StockMetricsService()
    {
        _meter = new Meter(MeterName, "1.0.0");

        _apiDuration = _meter.CreateHistogram<double>(
            "stock.api.duration_ms", unit: "ms", description: "股票接口耗时（按端点区分）");
        _apiRequests = _meter.CreateCounter<long>(
            "stock.api.requests", unit: "{request}", description: "股票接口请求数（按端点与结果区分）");

        _quoteDuration = _meter.CreateHistogram<double>(
            "stock.quote.duration_ms", unit: "ms", description: "实时行情拉取耗时（按数据源区分）");
        _quoteRequests = _meter.CreateCounter<long>(
            "stock.quote.requests", unit: "{request}", description: "实时行情拉取次数（按数据源与成败区分）");
        _quoteRecords = _meter.CreateCounter<long>(
            "stock.quote.records", unit: "{quote}", description: "行情返回条数（区分「一条没拿到」与「只缺几只」）");

        _klineDuration = _meter.CreateHistogram<double>(
            "stock.kline.duration_ms", unit: "ms", description: "日 K 拉取耗时（按数据源区分）");
        _klineAttempts = _meter.CreateCounter<long>(
            "stock.kline.attempts", unit: "{attempt}", description: "日 K 拉取尝试次数（按数据源与成败区分）");
        _klineRecords = _meter.CreateCounter<long>(
            "stock.kline.records", unit: "{bar}", description: "日 K 返回行数");

        _cacheRequests = _meter.CreateCounter<long>(
            "stock.cache.requests", unit: "{request}", description: "股票模块进程内缓存查询（hit / miss）");

        _cooldownSkips = _meter.CreateCounter<long>(
            "stock.source.cooldown_skips", unit: "{attempt}",
            description: "因源冷却被跳过的尝试次数（不计入成功率分母）");
    }

    /// <summary>记录一次股票接口调用。endpoint 用「Controller.Action」，便于直接按端点聚合。</summary>
    public void RecordApi(string endpoint, bool isError, double elapsedMs)
    {
        var outcome = isError ? "error" : "ok";
        var tags = new TagList { { "endpoint", endpoint }, { "outcome", outcome } };
        _apiDuration.Record(elapsedMs, tags);
        _apiRequests.Add(1, tags);
    }

    /// <summary>
    /// 记录一次行情拉取。<paramref name="outcome"/> 用 <see cref="StockSourceOutcome"/> 的三个值。
    ///
    /// 为什么不能只用 bool：<c>failed: count == 0</c> 会把「代码不存在 / 全部停牌」也算成源故障。
    /// 这条指标存在的意义就是回答「东财今天挂了几成」，把这两类混在一起会让成功率虚报下跌，
    /// 值班的人会去查一个根本没坏的网络（第十六轮真实行情验收踩到）。
    /// </summary>
    public void RecordQuote(string source, string outcome, double elapsedMs, int count)
    {
        var tags = new TagList { { "source", source }, { "outcome", outcome } };
        _quoteDuration.Record(elapsedMs, tags);
        _quoteRequests.Add(1, tags);
        if (count > 0) _quoteRecords.Add(count, new TagList { { "source", source } });
    }

    /// <summary>记录一次 K 线源尝试。三个源会依次重试，所以成功前会有若干条 failure / nodata。</summary>
    public void RecordKline(string source, string outcome, double elapsedMs, int rows)
    {
        var tags = new TagList { { "source", source }, { "outcome", outcome } };
        _klineDuration.Record(elapsedMs, tags);
        _klineAttempts.Add(1, tags);
        if (rows > 0) _klineRecords.Add(rows, new TagList { { "source", source } });
    }

    /// <summary>记录缓存查询。<paramref name="kind"/> 取 quote / kline。</summary>
    public void RecordCache(string kind, bool hit)
        => _cacheRequests.Add(1, new TagList { { "kind", kind }, { "result", hit ? "hit" : "miss" } });

    /// <summary>
    /// 记录一次「因冷却被跳过」的尝试。
    ///
    /// 为什么单独一条而不是塞进 <c>outcome</c>：被跳过的尝试既没成功也没失败，
    /// 记成 failure 会让可用性 <c>success / (success + failure)</c> 被自己制造的重试次数拉低，
    /// 记成 success 则是谎报。它只回答「退避挡掉了多少次无谓的外部请求」。
    /// </summary>
    public void RecordCooldownSkip(string source)
        => _cooldownSkips.Add(1, new TagList { { "source", source } });

    public void Dispose() => _meter.Dispose();
}
