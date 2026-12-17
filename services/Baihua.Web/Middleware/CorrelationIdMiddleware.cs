namespace Baihua.Web.Middleware;

/// <summary>
/// 请求关联ID中间件 - 解析/生成 CorrelationId 并写入日志作用域、响应头与 HttpContext.Items。
/// 请求完成日志由 RequestMetricsMiddleware 统一输出，避免重复记录。
/// </summary>
public class CorrelationIdMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationIdMiddleware> _logger;

    // 请求头名称（与常见规范一致）
    public const string CorrelationIdHeader = "X-Correlation-Id";
    public const string RequestIdHeader = "X-Request-Id";

    // AsyncLocal 用于在同一会话中传递
    private static readonly AsyncLocal<string?> _currentCorrelationId = new();

    public static string? CurrentCorrelationId => _currentCorrelationId.Value;

    public CorrelationIdMiddleware(RequestDelegate next, ILogger<CorrelationIdMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = NormalizeCorrelationId(GetCorrelationIdFromHeaders(context))
            ?? GenerateCorrelationId();

        context.Items["CorrelationId"] = correlationId;
        _currentCorrelationId.Value = correlationId;
        context.Response.Headers[CorrelationIdHeader] = correlationId;

        try
        {
            using (_logger.BeginScope(new Dictionary<string, object>
            {
                ["CorrelationId"] = correlationId,
                ["RequestPath"] = context.Request.Path,
                ["RequestMethod"] = context.Request.Method
            }))
            {
                await _next(context);
            }
        }
        finally
        {
            _currentCorrelationId.Value = null;
        }
    }

    internal static string? NormalizeCorrelationId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (value.Length > 64) return null;
        foreach (var ch in value)
        {
            if (!(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'))
                return null;
        }
        return value;
    }

    private static string? GetCorrelationIdFromHeaders(HttpContext context)
    {
        // 优先从 CorrelationIdHeader 获取，其次是 RequestIdHeader
        if (context.Request.Headers.TryGetValue(CorrelationIdHeader, out var correlationId) &&
            !string.IsNullOrEmpty(correlationId))
        {
            return correlationId.ToString();
        }

        if (context.Request.Headers.TryGetValue(RequestIdHeader, out var requestId) &&
            !string.IsNullOrEmpty(requestId))
        {
            return requestId.ToString();
        }

        return null;
    }

    private static string GenerateCorrelationId()
    {
        // 生成短GUID（移除连字符，更紧凑）
        return Guid.NewGuid().ToString("N")[..16];
    }
}

/// <summary>
/// 扩展方法
/// </summary>
public static class CorrelationIdMiddlewareExtensions
{
    public static IApplicationBuilder UseCorrelationId(this IApplicationBuilder app)
    {
        return app.UseMiddleware<CorrelationIdMiddleware>();
    }
}
