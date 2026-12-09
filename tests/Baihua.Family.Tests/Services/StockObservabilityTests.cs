using System.Diagnostics.Metrics;
using Baihua.Modules.Family.Controllers.Stock;
using Baihua.Modules.Family.Services;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 第 13 条（运维与可观测）的三块：指标打点、慢请求告警、备份同盘判定。
///
/// 这三样都容易写成「看起来做了、其实没人能用」：指标漏了 tag 就聚合不出成功率，
/// 告警阈值没测过就会在正常路径刷日志，同盘判定猜错了会让用户以为备份是安全的。
/// 所以断言都盯着「结论对不对」，不是「方法被调用过」。
/// </summary>
public class StockObservabilityTests
{
    /// <summary>抓 Baihua.Stock 这一个 Meter 的所有测量值</summary>
    private sealed class MetricCapture : IDisposable
    {
        public readonly List<(string Instrument, double Value, Dictionary<string, object?> Tags)> Items = new();
        private readonly MeterListener _listener;

        public MetricCapture()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == StockMetricsService.MeterName)
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<double>((inst, value, tags, _) =>
                Items.Add((inst.Name, value, ToDict(tags))));
            _listener.SetMeasurementEventCallback<long>((inst, value, tags, _) =>
                Items.Add((inst.Name, value, ToDict(tags))));
            _listener.Start();
        }

        private static Dictionary<string, object?> ToDict(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var dict = new Dictionary<string, object?>();
            foreach (var tag in tags) dict[tag.Key] = tag.Value;
            return dict;
        }

        public List<(string Instrument, double Value, Dictionary<string, object?> Tags)> Of(string instrument)
            => Items.Where(x => x.Instrument == instrument).ToList();

        public void Dispose() => _listener.Dispose();
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public readonly List<(LogLevel Level, string Message)> Entries = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private static ActionContext ContextOf(FilterContext context)
        => new(context.HttpContext, context.RouteData, context.ActionDescriptor, context.ModelState);

    private static ActionExecutingContext BuildContext(string controller = "StockPortfolio", string action = "GetTrades")
    {
        var http = new DefaultHttpContext();
        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action };
        var actionContext = new ActionContext(http, new RouteData(), descriptor, new ModelStateDictionary());
        return new ActionExecutingContext(actionContext, new List<IFilterMetadata>(),
            new Dictionary<string, object?>(), new object());
    }

    // ── 指标 ────────────────────────────────────────────────────────────

    [Fact]
    public void RecordApi_CarriesEndpointAndOutcomeTags()
    {
        using var capture = new MetricCapture();
        using var metrics = new StockMetricsService();

        metrics.RecordApi("StockPortfolio.GetTrades", isError: false, elapsedMs: 42);

        var durations = capture.Of("stock.api.duration_ms");
        Assert.Single(durations);
        Assert.Equal(42, durations[0].Value);
        Assert.Equal("StockPortfolio.GetTrades", durations[0].Tags["endpoint"]);
        Assert.Equal("ok", durations[0].Tags["outcome"]);

        var counters = capture.Of("stock.api.requests");
        Assert.Single(counters);
        Assert.Equal(1, counters[0].Value);
    }

    [Fact]
    public void RecordApi_ErrorOutcomeIsSeparateSeries()
    {
        using var capture = new MetricCapture();
        using var metrics = new StockMetricsService();

        metrics.RecordApi("StockPortfolio.GetTrades", isError: true, elapsedMs: 10);

        // 有 outcome 标签才能算出错误率；只记「总耗时 + 是否错误」的全局中间件做不到这点
        var requests = capture.Of("stock.api.requests");
        Assert.Equal("error", requests[0].Tags["outcome"]);
    }

    [Fact]
    public void RecordQuote_AllSourcesFailed_RecordsFailureWithoutRows()
    {
        using var capture = new MetricCapture();
        using var metrics = new StockMetricsService();

        metrics.RecordQuote("eastmoney", failed: true, elapsedMs: 3000, count: 0);

        var requests = capture.Of("stock.quote.requests");
        Assert.Equal("failure", requests[0].Tags["outcome"]);
        Assert.Equal("eastmoney", requests[0].Tags["source"]);

        // 一条都没拿到时不该有 rows 指标，否则「返回 0 条」会被平均进正常批次里看不见
        Assert.Empty(capture.Of("stock.quote.records"));
    }

    [Fact]
    public void RecordQuote_PartialSuccess_RecordsRows()
    {
        using var capture = new MetricCapture();
        using var metrics = new StockMetricsService();

        metrics.RecordQuote("tencent", failed: false, elapsedMs: 800, count: 37);

        Assert.Equal("success", capture.Of("stock.quote.requests")[0].Tags["outcome"]);
        Assert.Equal(37, capture.Of("stock.quote.records")[0].Value);
    }

    [Fact]
    public void RecordKline_TracksEachSourceSeparately()
    {
        using var capture = new MetricCapture();
        using var metrics = new StockMetricsService();

        metrics.RecordKline("东财", failed: true, elapsedMs: 5000, rows: 0);
        metrics.RecordKline("腾讯", failed: true, elapsedMs: 4000, rows: 0);
        metrics.RecordKline("腾讯 proxy", failed: false, elapsedMs: 900, rows: 150);

        var attempts = capture.Of("stock.kline.attempts");
        Assert.Equal(3, attempts.Count);
        Assert.Equal(new[] { "东财", "腾讯", "腾讯 proxy" }, attempts.Select(x => x.Tags["source"]).ToArray());
        Assert.Equal(new[] { "failure", "failure", "success" },
            attempts.Select(x => x.Tags["outcome"]).ToArray());
        Assert.Equal(150, capture.Of("stock.kline.records")[0].Value);
    }

    [Fact]
    public void RecordCache_DistinguishesHitAndMiss()
    {
        using var capture = new MetricCapture();
        using var metrics = new StockMetricsService();

        metrics.RecordCache("kline", hit: true);
        metrics.RecordCache("kline", hit: false);
        metrics.RecordCache("quote", hit: false);

        var all = capture.Of("stock.cache.requests");
        Assert.Equal(3, all.Count);
        Assert.Single(all, x => Equals(x.Tags["result"], "hit"));
        Assert.Equal(2, all.Count(x => Equals(x.Tags["result"], "miss")));
    }

    // ── 慢请求告警 ──────────────────────────────────────────────────────

    private static StockTimingFilter BuildFilter(StockMetricsService metrics, ListLogger<StockTimingFilter> logger,
        double slowThresholdMs)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Stock:SlowRequestMs"] = slowThresholdMs.ToString(System.Globalization.CultureInfo.InvariantCulture)
            })
            .Build();
        return new StockTimingFilter(metrics, logger, config);
    }

    [Fact]
    public async Task SlowRequest_LogsWarningWithEndpoint()
    {
        using var capture = new MetricCapture();
        using var metrics = new StockMetricsService();
        var logger = new ListLogger<StockTimingFilter>();
        // 阈值设 1ms：验证的是「超过阈值会不会告警」，不该让测试真等两秒
        var filter = BuildFilter(metrics, logger, slowThresholdMs: 1);

        var context = BuildContext("StockPortfolio", "GetTradePlans");
        await filter.OnActionExecutionAsync(context, async () =>
        {
            await Task.Delay(30);
            return new ActionExecutedContext(ContextOf(context), new List<IFilterMetadata>(), new object());
        });

        var warning = Assert.Single(logger.Entries, x => x.Level == LogLevel.Warning);
        Assert.Contains("StockPortfolio.GetTradePlans", warning.Message);
    }

    [Fact]
    public async Task FastRequest_DoesNotLog()
    {
        using var capture = new MetricCapture();
        using var metrics = new StockMetricsService();
        var logger = new ListLogger<StockTimingFilter>();
        var filter = BuildFilter(metrics, logger, slowThresholdMs: 60_000);

        var context = BuildContext();
        await filter.OnActionExecutionAsync(context, () =>
            Task.FromResult(new ActionExecutedContext(ContextOf(context), new List<IFilterMetadata>(), new object())));

        Assert.DoesNotContain(logger.Entries, x => x.Level >= LogLevel.Warning);
        // 不告警也要计指标：快/慢都是样本，只记慢的会把 P50 算偏
        Assert.Single(capture.Of("stock.api.duration_ms"));
    }

    [Fact]
    public async Task UnhandledException_MarksOutcomeError()
    {
        using var capture = new MetricCapture();
        using var metrics = new StockMetricsService();
        var logger = new ListLogger<StockTimingFilter>();
        var filter = BuildFilter(metrics, logger, slowThresholdMs: 60_000);

        var context = BuildContext("StockPortfolio", "GetExport");
        await filter.OnActionExecutionAsync(context, () =>
        {
            var executed = new ActionExecutedContext(ContextOf(context), new List<IFilterMetadata>(), new object())
            {
                Exception = new InvalidOperationException("boom")
            };
            return Task.FromResult(executed);
        });

        Assert.Equal("error", capture.Of("stock.api.requests")[0].Tags["outcome"]);
    }

    // ── 备份与库是否同盘 ────────────────────────────────────────────────

    [Theory]
    [InlineData(@"C:\", @"C:\", "same")]
    [InlineData(@"C:\", @"D:\", "different")]
    [InlineData(@"c:\", @"C:\", "same")]
    [InlineData(@"\\nas\share\", @"\\nas\share\", "same")]
    [InlineData(@"/", @"/", "unknown")]     // Linux：路径上分不出挂载点
    [InlineData(null, @"C:\", "unknown")]
    [InlineData(@"C:\", null, "unknown")]
    public void ClassifyVolume_ReportsSameDifferentOrUnknown(string? dbRoot, string? backupRoot, string expected)
        => Assert.Equal(expected, StockLedgerBackupService.ClassifyVolume(dbRoot, backupRoot));

    [Fact]
    public void DescribeStorage_AlwaysReturnsHintAndPaths()
    {
        // 用真实路径跑一遍：不管结论是 same / different / unknown，都必须带上人话提示，
        // 否则前端只能显示一个枚举值，用户看不懂「同盘」意味着什么
        var service = new StockLedgerBackupService(
            portfolio: null!,
            new ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<StockLedgerBackupService>.Instance);

        var layout = service.DescribeStorage();

        Assert.False(string.IsNullOrWhiteSpace(layout.DatabasePath));
        Assert.False(string.IsNullOrWhiteSpace(layout.BackupDirectory));
        Assert.Contains(layout.SameVolume, new[] { "same", "different", "unknown" });
        Assert.False(string.IsNullOrWhiteSpace(layout.Hint));
    }
}
