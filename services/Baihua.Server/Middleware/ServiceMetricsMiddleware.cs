using Baihua.Contracts.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace Baihua.Server.Middleware;

public class ServiceMetricsMiddleware
{
    private static readonly ActivitySource ActivitySource = new("Baihua.Server");
    private static readonly string[] LongRunningPrefixes =
    [
        "/mcp", "/api/ai/chat", "/api/ai/tts", "/api/ai/embeddings",
        "/api/stock/advisor", "/api/company-accounting/invoices/"
    ];
    private static readonly string[] StaticExtensions =
    [
        ".css", ".js", ".svg", ".png", ".jpg", ".jpeg", ".gif", ".woff", ".woff2",
        ".ttf", ".eot", ".ico", ".map", ".xml"
    ];

    private readonly RequestDelegate _next;
    private readonly ILogger<ServiceMetricsMiddleware> _logger;
    private readonly long _slowThresholdMs;

    public ServiceMetricsMiddleware(RequestDelegate next, ILogger<ServiceMetricsMiddleware> logger)
    {
        _next = next;
        _logger = logger;
        _slowThresholdMs = ParseSlowThresholdMs();
    }

    public async Task InvokeAsync(HttpContext context, ServiceMetrics metrics)
    {
        var stopwatch = Stopwatch.StartNew();
        var method = context.Request.Method;
        var path = context.Request.Path.Value ?? "/";
        Exception? unhandled = null;

        var activity = ActivitySource.StartActivity($"HTTP {method}", ActivityKind.Server, ParseParent(context));
        activity?.SetTag("http.request.method", method);
        activity?.SetTag("url.path", path);

        try
        {
            await _next(context);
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
            var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
            var statusCode = context.Response.StatusCode;
            if (unhandled != null && statusCode < 500) statusCode = 500;

            var route = ResolveRoute(context);
            var isError = statusCode >= 400;
            metrics.RecordHttpRequest(elapsedMs, isError, method, route, statusCode);

            activity?.SetTag("http.route", route);
            activity?.SetTag("http.response.status_code", statusCode);
            if (isError) activity?.SetStatus(ActivityStatusCode.Error);
            activity?.Dispose();

            try
            {
                if (!ShouldSkipCompletionLog(path, route, statusCode))
                {
                    if (statusCode >= 500)
                    {
                        if (unhandled != null)
                        {
                            _logger.LogError(unhandled,
                                "请求异常 {Method} {Path} -> {StatusCode} ({ElapsedMs}ms)",
                                method, path, statusCode, elapsedMs);
                        }
                        else
                        {
                            _logger.LogError(
                                "请求失败 {Method} {Path} -> {StatusCode} ({ElapsedMs}ms)",
                                method, path, statusCode, elapsedMs);
                        }
                    }
                    else if (statusCode >= 400)
                    {
                        if (statusCode is 401 or 403 or 499)
                        {
                            // 401/403 由安全中间件单独告警；499 是客户端主动断开（见 GlobalExceptionFilter）
                            // 都保留 Debug，避免扫描流量/页面刷新刷告警
                            _logger.LogDebug(
                                "请求被拒绝 {Method} {Path} -> {StatusCode} ({ElapsedMs}ms)",
                                method, path, statusCode, elapsedMs);
                        }
                        else
                        {
                            _logger.LogWarning(
                                "请求被拒绝 {Method} {Path} -> {StatusCode} ({ElapsedMs}ms)",
                                method, path, statusCode, elapsedMs);
                        }
                    }
                    else if (elapsedMs > _slowThresholdMs && !IsLongRunningEndpoint(path, route, statusCode))
                    {
                        _logger.LogWarning(
                            "慢请求 {Method} {Path} -> {StatusCode} ({ElapsedMs:F0}ms > {SlowThresholdMs}ms)",
                            method, path, statusCode, elapsedMs, _slowThresholdMs);
                    }
                    else
                    {
                        _logger.LogDebug(
                            "请求完成 {Method} {Path} -> {StatusCode} ({ElapsedMs}ms)",
                            method, path, statusCode, elapsedMs);
                    }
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

    private static bool ShouldSkipCompletionLog(string path, string route, int statusCode)
    {
        if (path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/api/health", StringComparison.OrdinalIgnoreCase))
            return true;
        if (path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase))
            return true;
        if (StaticExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (statusCode == 101) return true;
        return false;
    }

    private static bool IsLongRunningEndpoint(string path, string route, int statusCode)
    {
        if (statusCode == 101) return true;
        if (path.StartsWith("/_blazor", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/ws/", StringComparison.OrdinalIgnoreCase))
            return true;
        return LongRunningPrefixes.Any(prefix =>
            path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            route.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static long ParseSlowThresholdMs()
    {
        var raw = Environment.GetEnvironmentVariable("BAIHUA_SLOW_REQUEST_MS");
        return long.TryParse(raw, out var parsed) && parsed > 0 ? parsed : 1000;
    }
}

public static class ServiceMetricsMiddlewareExtensions
{
    public static IApplicationBuilder UseServiceMetrics(this IApplicationBuilder builder)
    {
        return builder.UseMiddleware<ServiceMetricsMiddleware>();
    }
}
