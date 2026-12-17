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
    // bh 轮换生成的归档日志（mac/Linux 用点号、Windows 改道用短横线，可能带 .err）
    private static readonly Regex HistoryLogFilePattern = new(
        @"^(?:server|webui)[.-]\d{8}-\d{6}(?:-\d+)?\.log(?:\.err)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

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

    /// <summary>
    /// 清理历史日志文件：删除归档的滚动日志与往日的结构化日志，
    /// 保留当天结构化日志、当前正在写入的 server.log / webui.log，以及 active-*.txt 指向的生效日志。
    /// </summary>
    [HttpPost("cleanup")]
    public IActionResult CleanupHistoryLogs()
    {
        try
        {
            if (!Directory.Exists(_logsDir))
                return Ok(new { deletedFiles = 0, freedBytes = 0L, failedFiles = 0 });

            var today = DateTime.Now.ToString("yyyyMMdd");
            var protectedFiles = GetProtectedLogFileNames(today);

            var deletedFiles = 0;
            var failedFiles = 0;
            long freedBytes = 0;

            foreach (var path in Directory.EnumerateFiles(_logsDir, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (!IsHistoryLogFile(name, protectedFiles)) continue;

                try
                {
                    var size = new FileInfo(path).Length;
                    System.IO.File.Delete(path);
                    deletedFiles++;
                    freedBytes += size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failedFiles++;
                    _logger.LogWarning(ex, "清理历史日志文件失败: {File}", name);
                }
            }

            _logger.LogInformation(
                "清理历史日志完成：删除 {DeletedFiles} 个文件，释放 {FreedBytes} 字节，失败 {FailedFiles}",
                deletedFiles, freedBytes, failedFiles);
            return Ok(new { deletedFiles, freedBytes, failedFiles });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cleaning history log files");
            return StatusCode(500, new { error = "清理历史日志失败" });
        }
    }

    private HashSet<string> GetProtectedLogFileNames(string today)
    {
        var protectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"baihua-server-{today}.log",
            $"baihua-webui-{today}.log",
            "server.log",
            "webui.log"
        };

        foreach (var marker in new[] { "active-server.txt", "active-webui.txt" })
        {
            try
            {
                var markerPath = Path.Combine(_logsDir, marker);
                if (!System.IO.File.Exists(markerPath)) continue;
                var activePath = System.IO.File.ReadLines(markerPath)
                    .Select(l => l.Trim())
                    .FirstOrDefault(l => l.Length > 0);
                if (string.IsNullOrEmpty(activePath)) continue;
                var activeName = Path.GetFileName(activePath);
                if (!string.IsNullOrEmpty(activeName)) protectedFiles.Add(activeName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "读取生效日志标记失败: {Marker}", marker);
            }
        }

        return protectedFiles;
    }

    private static bool IsHistoryLogFile(string fileName, HashSet<string> protectedFiles)
    {
        if (protectedFiles.Contains(fileName)) return false;
        return AllowedLogFilePattern.IsMatch(fileName) || HistoryLogFilePattern.IsMatch(fileName);
    }
}
