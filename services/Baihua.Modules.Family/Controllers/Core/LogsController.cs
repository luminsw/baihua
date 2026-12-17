using Baihua.Contracts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace Baihua.Modules.Family.Controllers;

/// <summary>
/// 日志查询API。支持按级别、类别、关键词、时间范围、CorrelationId 过滤JSON Lines日志。
/// 用法: GET /api/logs?level=WARN&amp;category=MDns&amp;search=multicast&amp;lines=100
///       GET /api/logs?level=ERR&amp;since=2026-04-12T14:00:00&amp;correlationId=abc123
/// </summary>
[ApiController]
[Route("api/logs")]
public partial class LogsController : ControllerBase
{
    private readonly ILogger<LogsController> _logger;
    private readonly string _logsDir;
    private static readonly Regex AllowedLogFilePattern = new(
        @"^baihua-(server|webui)-\d{8}\.log$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public LogsController(ILogger<LogsController> logger)
    {
        _logger = logger;
        // 结构化日志统一写在 $BAIHUA_HOME/logs（与发布目录分离，bh build/deploy 不会清掉）
        _logsDir = BaihuaPaths.Logs;
    }

    /// <summary>
    /// 查询日志
    /// </summary>
    /// <param name="level">最低级别过滤: DBG/INFO/WARN/ERR/CRIT</param>
    /// <param name="category">类别名过滤（前缀匹配，不区分大小写）</param>
    /// <param name="search">关键词搜索（消息/异常消息包含）</param>
    /// <param name="since">起始时间 ISO8601</param>
    /// <param name="until">结束时间 ISO8601</param>
    /// <param name="lines">最大返回行数，默认100，最大1000</param>
    /// <param name="file">指定日志文件名（默认今天的 baihua-server-*.log）</param>
    /// <param name="correlationId">按请求关联 ID 过滤</param>
    [HttpGet]
    public IActionResult GetLogs(
        [FromQuery] string? level,
        [FromQuery] string? category,
        [FromQuery] string? search,
        [FromQuery] string? since,
        [FromQuery] string? until,
        [FromQuery] int lines = 100,
        [FromQuery] string? file = null,
        [FromQuery] string? correlationId = null)
    {
        try
        {
            return HandleGetLogs(level, category, search, since, until, lines, file, correlationId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error querying logs");
            return StatusCode(500, new { error = "读取日志失败" });
        }
    }

    /// <summary>
    /// 列出可用的结构化日志文件（Server / WebUI）
    /// </summary>
    [HttpGet("files")]
    public IActionResult ListLogFiles()
    {
        try
        {
            if (!Directory.Exists(_logsDir))
                return Ok(Array.Empty<object>());

            var files = Directory.GetFiles(_logsDir, "baihua-*.log")
                .Where(f => AllowedLogFilePattern.IsMatch(Path.GetFileName(f)))
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTime)
                .Select(f => new
                {
                    name = f.Name,
                    size = f.Length,
                    lastModified = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
                })
                .ToList();

            return Ok(files);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error listing log files");
            return StatusCode(500, new { error = "读取日志文件列表失败" });
        }
    }
}
