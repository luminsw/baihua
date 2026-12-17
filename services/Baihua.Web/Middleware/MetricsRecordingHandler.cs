using System.Diagnostics;
using System.Net.Http;
using Baihua.Web.Services;

namespace Baihua.Web.Middleware;

/// <summary>
/// 自动记录所有出站 HTTP 调用到 ApiCallMetricsService（同时写入 OTel 指标），
/// 并传播 W3C traceparent 以便与 Server 端链路关联。
/// 只要通过 IHttpClientFactory 创建的 HttpClient 发送请求，都会被此 Handler 计时并记录。
/// </summary>
public class MetricsRecordingHandler : DelegatingHandler
{
    private static readonly string[] LongRunningPrefixes =
    [
        "/api/ai/chat", "/api/ai/tts", "/api/ai/embeddings",
        "/mcp", "/api/company-accounting/invoices/"
    ];

    private readonly ApiCallMetricsService _metricsService;
    private readonly ILogger<MetricsRecordingHandler> _logger;
    private readonly long _slowThresholdMs;

    public MetricsRecordingHandler(
        ApiCallMetricsService metricsService,
        ILogger<MetricsRecordingHandler> logger)
    {
        _metricsService = metricsService;
        _logger = logger;
        var raw = Environment.GetEnvironmentVariable("BAIHUA_SLOW_REQUEST_MS");
        _slowThresholdMs = long.TryParse(raw, out var parsed) && parsed > 0 ? parsed : 1000;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var endpoint = request.RequestUri?.AbsolutePath ?? request.RequestUri?.ToString() ?? "/unknown";
        var method = request.Method.Method;

        PropagateTraceContext(request);

        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            stopwatch.Stop();
            var elapsedMs = stopwatch.ElapsedMilliseconds;
            var statusCode = (int)response.StatusCode;

            _metricsService.RecordCall(
                endpoint, method,
                elapsedMs,
                response.IsSuccessStatusCode,
                statusCode);

            try
            {
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("出站 API 调用失败 {Method} {Endpoint} -> {StatusCode} ({ElapsedMs}ms)",
                        method, endpoint, statusCode, elapsedMs);
                }
                else if (elapsedMs > _slowThresholdMs && !IsLongRunningEndpoint(endpoint))
                {
                    _logger.LogWarning("慢 API 调用: {Method} {Endpoint} - {ElapsedMs}ms",
                        method, endpoint, elapsedMs);
                }
                else
                {
                    _logger.LogDebug("出站 API 调用完成: {Method} {Endpoint} -> {StatusCode}, {ElapsedMs}ms",
                        method, endpoint, statusCode, elapsedMs);
                }
            }
            catch { }

            return response;
        }
        catch (OperationCanceledException ex)
        {
            stopwatch.Stop();
            var elapsedMs = stopwatch.ElapsedMilliseconds;

            if (cancellationToken.IsCancellationRequested)
            {
                // 调用方主动取消，不算服务端失败
                try
                {
                    _logger.LogDebug("出站 API 调用被取消: {Method} {Endpoint} ({ElapsedMs}ms)",
                        method, endpoint, elapsedMs);
                }
                catch { }
                throw;
            }

            _metricsService.RecordCall(endpoint, method, elapsedMs, false, null, "超时");
            try
            {
                _logger.LogError(ex, "出站 API 调用超时 {Method} {Endpoint} ({ElapsedMs}ms)",
                    method, endpoint, elapsedMs);
            }
            catch { }
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            var elapsedMs = stopwatch.ElapsedMilliseconds;

            _metricsService.RecordCall(endpoint, method, elapsedMs, false, null, ex.Message);
            try
            {
                _logger.LogError(ex, "出站 API 调用异常 {Method} {Endpoint} ({ElapsedMs}ms)",
                    method, endpoint, elapsedMs);
            }
            catch { }
            throw;
        }
    }

    private static void PropagateTraceContext(HttpRequestMessage request)
    {
        var activity = Activity.Current;
        if (activity == null || string.IsNullOrEmpty(activity.Id)) return;

        if (activity.IdFormat == ActivityIdFormat.W3C)
        {
            if (request.Headers.Contains("traceparent"))
            {
                request.Headers.Remove("traceparent");
            }
            request.Headers.TryAddWithoutValidation("traceparent", activity.Id);

            if (!string.IsNullOrEmpty(activity.TraceStateString))
            {
                if (request.Headers.Contains("tracestate"))
                {
                    request.Headers.Remove("tracestate");
                }
                request.Headers.TryAddWithoutValidation("tracestate", activity.TraceStateString);
            }
        }
    }

    private static bool IsLongRunningEndpoint(string endpoint)
    {
        return LongRunningPrefixes.Any(prefix =>
            endpoint.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
}
