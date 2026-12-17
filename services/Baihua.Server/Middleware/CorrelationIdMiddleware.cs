using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Baihua.Server.Middleware;

/// <summary>
/// 请求关联 ID 中间件 — 为每个 HTTP 请求分配唯一 correlationId，
/// 贯穿整个请求生命周期（日志作用域/JSON日志 Cid/响应头），便于追踪调用链。
/// </summary>
public class CorrelationIdMiddleware
{
    public const string HeaderName = "X-Correlation-Id";
    private readonly RequestDelegate _next;

    public CorrelationIdMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // 优先使用客户端传入的 correlationId，否则生成新的；超长/非法字符回退为新生成
        var correlationId = NormalizeCorrelationId(context.Request.Headers[HeaderName].FirstOrDefault())
            ?? Guid.NewGuid().ToString("N")[..12];

        context.Items["CorrelationId"] = correlationId;
        context.Response.Headers[HeaderName] = correlationId;

        // 将 correlationId 添加到日志作用域（JSON Lines 日志会落到顶层 Cid）
        var loggerFactory = (ILoggerFactory?)context.RequestServices?.GetService(typeof(ILoggerFactory));
        var logger = loggerFactory?.CreateLogger("CorrelationId");
        using (logger?.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
        {
            await _next(context);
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
}

public static class CorrelationIdMiddlewareExtensions
{
    public static IApplicationBuilder UseCorrelationId(this IApplicationBuilder builder)
    {
        return builder.UseMiddleware<CorrelationIdMiddleware>();
    }
}
