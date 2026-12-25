using Baihua.Contracts.Stock;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.Stock;

/// <summary>
/// 行情与持仓分析报告的**只读** HTTP 端点：给人用浏览器 / curl 直接打开报告原文。
/// 写面只经 MCP 工具，这里不提供保存 / 删除路由，避免扩大未授权的写入口。
/// HTML 正文由 AI 提供并原样输出——研报常带图表与内联脚本，转义会让浏览器打开变纯文本。
/// </summary>
[ApiController]
[Route("api/stock/reports")]
public class StockAnalysisReportController : ControllerBase
{
    private readonly StockAnalysisReportService _reports;

    public StockAnalysisReportController(StockAnalysisReportService reports)
    {
        _reports = reports;
    }

    /// <summary>最近报告列表（元数据，不含正文）</summary>
    [HttpGet]
    [ProducesResponseType(typeof(StockReportListDto), 200)]
    public async Task<IActionResult> List(
        [FromQuery] int limit = 20, [FromQuery] string? format = null,
        [FromQuery] string? code = null, [FromQuery] string? tag = null,
        CancellationToken ct = default)
        => Ok(await _reports.ListAsync(limit, format, code, tag, ct));

    /// <summary>按 id 返回报告原文：html → text/html，md → text/markdown</summary>
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
    {
        var report = await _reports.GetAsync(id, ct);
        if (report == null)
            return NotFound(new { ok = false, error = $"报告 {id} 不存在" });

        var contentType = report.Format == "html"
            ? "text/html; charset=utf-8"
            : "text/markdown; charset=utf-8";
        return Content(report.Content, contentType);
    }
}
