using System.Diagnostics;
using Baihua.Web.Services;

namespace Baihua.Web.Middleware;

/// <summary>
/// 请求统计中间件：记录每个请求的耗时、路径、状态码与耗时日志，
/// 并创建 W3C Server Activity（traceparent 传入即接续，否则新建 trace）。
/// </summary>
public class RequestMetricsMiddleware
{
    private static readonly ActivitySource ActivitySource = new("WebUI");
    private static readonly string[] LongRunningPrefixes =
    [
        "/api/ai/chat", "/api/ai/tts", "/api/ai/embeddings",
        "/mcp", "/api/company-accounting/invoices/"
    ];
    private static readonly string[] StaticExtensions =
    [
        ".css", ".js", ".svg", ".png", ".jpg", ".jpeg", ".gif", ".woff", ".woff2",
        ".ttf", ".eot", ".ico", ".map", ".json", ".xml"
    ];

    private readonly RequestDelegate _next;
    private readonly ILogger<RequestMetricsMiddleware> _logger;
    private readonly long _slowThresholdMs;

    public RequestMetricsMiddleware(RequestDelegate next, ILogger<RequestMetricsMiddleware> logger)
    {
        _next = next;
        _logger = logger;
        var raw = Environment.GetEnvironmentVariable("BAIHUA_SLOW_REQUEST_MS");
        _slowThresholdMs = long.TryParse(raw, out var parsed) && parsed > 0 ? parsed : 1000;
    }

    public async Task InvokeAsync(HttpContext context, RequestMetricsService metricsService)
    {
        var stopwatch = Stopwatch.StartNew();
        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? "/";

        var activity = ActivitySource.StartActivity($"HTTP {method}", ActivityKind.Server, ParseParent(context));
        activity?.SetTag("http.request.method", method);
        activity?.SetTag("url.path", path);

        Exception? unhandled = null;
        var cancelledByClient = false;

        try
        {
            await _next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            cancelledByClient = true;
            throw;
        }
        catch (Exception ex)
        {
            unhandled = ex;
            activity?.SetTag("exception.type", ex.GetType().FullName);
            activity?.SetTag("exception.message", ex.Message);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
        finally
        {
            stopwatch.Stop();
            var elapsedMs = stopwatch.ElapsedMilliseconds;
            var statusCode = context.Response.StatusCode;

            if (unhandled != null && statusCode < 500) statusCode = 500;
            if (cancelledByClient && statusCode < 400) statusCode = 499;

            var route = ResolveRoute(context);
            activity?.SetTag("http.route", route);
            activity?.SetTag("http.response.status_code", statusCode);
            if (statusCode >= 500) activity?.SetStatus(ActivityStatusCode.Error);
            activity?.Dispose();

            // 排除不应计入性能统计的请求（静态文件、SignalR 长连接、健康检查等）
            if (!ShouldIgnore(path, statusCode))
            {
                metricsService.RecordRequest(method, path, elapsedMs, statusCode);
            }

            try
            {
                if (statusCode >= 500)
                {
                    if (unhandled != null)
                    {
                        _logger.LogError(unhandled, "请求失败 {StatusCode}: {Method} {Path} - {ElapsedMs}ms",
                            statusCode, method, path, elapsedMs);
                    }
                    else
                    {
                        _logger.LogError("请求失败 {StatusCode}: {Method} {Path} - {ElapsedMs}ms",
                            statusCode, method, path, elapsedMs);
                    }
                }
                else if (statusCode >= 400)
                {
                    if (statusCode is 401 or 403)
                    {
                        _logger.LogDebug("请求被拒绝 {StatusCode}: {Method} {Path} - {ElapsedMs}ms",
                            statusCode, method, path, elapsedMs);
                    }
                    else
                    {
                        _logger.LogWarning("请求被拒绝 {StatusCode}: {Method} {Path} - {ElapsedMs}ms",
                            statusCode, method, path, elapsedMs);
                    }
                }
                else if (elapsedMs > _slowThresholdMs && !IsLongLivedEndpoint(path, statusCode))
                {
                    _logger.LogWarning("慢请求: {Method} {Path} - {ElapsedMs}ms",
                        method, path, elapsedMs);
                }
                else
                {
                    _logger.LogDebug("请求完成: {Method} {Path} - {StatusCode}, {ElapsedMs}ms",
                        method, path, statusCode, elapsedMs);
                }
            }
            catch { }
        }
    }

    private static ActivityContext ParseParent(HttpContext context)
    {
        var traceParent = context.Request.Headers["traceparent"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(traceParent)) return default;
        var traceState = context.Request.Headers["tracestate"].FirstOrDefault();
        return ActivityContext.TryParse(traceParent.Trim(), traceState?.Trim(), out var parsed)
            ? parsed
            : default;
    }

    private static string ResolveRoute(HttpContext context)
    {
        if (context.GetEndpoint() is RouteEndpoint routeEndpoint &&
            routeEndpoint.RoutePattern.RawText is { Length: > 0 } raw)
        {
            return "/" + raw.TrimStart('/');
        }
        return "unmatched";
    }

    /// <summary>
    /// 判断是否为长连接端点（WebSocket/SignalR）或长耗时接口，这些连接耗时长属预期行为
    /// </summary>
    private static bool IsLongLivedEndpoint(string path, int statusCode)
    {
        if (statusCode == 101)
            return true;

        if (path.StartsWith("/_blazor", StringComparison.OrdinalIgnoreCase))
            return true;
        if (path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase))
            return true;
        if (path.StartsWith("/ws/", StringComparison.OrdinalIgnoreCase))
            return true;

        return LongRunningPrefixes.Any(prefix =>
            path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 判断请求是否不应计入性能统计（静态文件、SignalR、健康检查等）
    /// </summary>
    private static bool ShouldIgnore(string path, int statusCode)
    {
        if (IsLongLivedEndpoint(path, statusCode))
            return true;

        if (StaticExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (path.Equals("/health", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/health", StringComparison.OrdinalIgnoreCase))
            return true;

        if (path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }
}

/// <summary>
/// 中间件扩展方法
/// </summary>
public static class RequestMetricsMiddlewareExtensions
{
    public static IApplicationBuilder UseRequestMetrics(this IApplicationBuilder app)
    {
        return app.UseMiddleware<RequestMetricsMiddleware>();
    }
}
