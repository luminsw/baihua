using System.Diagnostics;
using Baihua.Modules.Family.Services;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Controllers.Stock;

/// <summary>
/// 股票账本接口的计时器：记录每个端点的耗时与结果，慢请求单独记一条 warn。
///
/// 为什么不靠全局的 <c>ServiceMetricsMiddleware</c>：它只有「总耗时 + 是否错误」两个维度，
/// 查不出「今天慢的是 trade-plan 还是 ai-review」。这里把 <c>Controller.Action</c> 作为标签，
/// 顺带在超过阈值时写日志——指标要接 OpenObserve 才看得到，日志当场就能发现。
///
/// 挂在 <see cref="StockPortfolioController"/> 上，不影响持仓/AI 之外的接口。
/// </summary>
public sealed class StockTimingFilter : IAsyncActionFilter
{
    /// <summary>
    /// 慢请求的默认阈值。2 秒是「页面明显卡一下」的经验线，低于它的等待用户基本无感；
    /// 定得太低会让 K 线冷缓存、AI 调用这类本来就慢的正常路径刷满日志。
    /// 可用 <c>Stock:SlowRequestMs</c> 覆盖（测试注入 1ms 来验证告警路径，不必真等两秒）。
    /// </summary>
    public const double DefaultSlowThresholdMs = 2000;

    private readonly StockMetricsService _metrics;
    private readonly ILogger<StockTimingFilter> _logger;
    private readonly double _slowThresholdMs;

    public StockTimingFilter(
        StockMetricsService metrics,
        ILogger<StockTimingFilter> logger,
        IConfiguration? configuration = null)
    {
        _metrics = metrics;
        _logger = logger;
        _slowThresholdMs = configuration?.GetValue<double?>("Stock:SlowRequestMs") ?? DefaultSlowThresholdMs;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var sw = Stopwatch.StartNew();
        var isError = false;
        try
        {
            var executed = await next();
            // 异常已被控制器 catch 掉的情况（本项目多数端点自己 try/catch 后返回 500），
            // status 也是 500，两种都算失败。
            isError = executed.Exception != null && !executed.ExceptionHandled;
        }
        finally
        {
            sw.Stop();
            var elapsedMs = sw.Elapsed.TotalMilliseconds;
            var statusCode = context.HttpContext.Response.StatusCode;
            isError |= statusCode >= 400;

            var endpoint = context.ActionDescriptor is ControllerActionDescriptor descriptor
                ? $"{descriptor.ControllerName}.{descriptor.ActionName}"
                : context.ActionDescriptor.DisplayName ?? "unknown";

            _metrics.RecordApi(endpoint, isError, elapsedMs);

            if (elapsedMs >= _slowThresholdMs)
            {
                _logger.LogWarning("股票接口慢请求：{Endpoint} {Elapsed}ms（status={Status}）",
                    endpoint, (int)elapsedMs, statusCode);
            }
        }
    }
}
