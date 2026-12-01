using Baihua.Contracts.Draw;
using Baihua.Core.Services;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers;

/// <summary>
/// 六模态生成工作台 API：文生图 / 图生图 / 文生视频 / 图生视频 / 图生文 / 视频生文。
/// 底层为两个 ComfyUI 实例与 OVMS，任务经服务端串行队列执行。
/// </summary>
[ApiController]
[Route("api/studio")]
public class StudioController : ControllerBase
{
    private readonly ComfyStudioService _studio;
    private readonly ILogger<StudioController> _logger;

    public StudioController(ComfyStudioService studio, ILogger<StudioController> logger)
    {
        _studio = studio;
        _logger = logger;
    }

    [HttpGet("status")]
    public async Task<ActionResult<StudioStatusDto>> Status(bool force, CancellationToken ct)
        => Ok(await _studio.GetStatusAsync(force, ct));

    [HttpPost("generate")]
    public ActionResult<StudioSubmitDto> Generate([FromBody] StudioGenerateRequest request)
    {
        try
        {
            return Ok(_studio.Submit(request));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            // 典型场景：ComfyStudio:Enabled=false，工作台整体禁用（此时 worker 不会消费队列）
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ComfyStudio 提交任务失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpGet("task/{id}")]
    public ActionResult<StudioTaskDto> GetTask(string id)
        => _studio.GetTask(id) is { } task ? Ok(task) : NotFound(new { error = "任务不存在" });

    [HttpPost("upload")]
    public ActionResult<StudioUploadDto> Upload([FromBody] StudioUploadRequest request)
    {
        try
        {
            return Ok(_studio.SaveUpload(request.Name, request.Data));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    // {**id} 为 catch-all：同时匹配 yyyy-MM-dd/{name}（新日期布局）与 {name}（旧扁平布局）
    [HttpGet("uploads/{**id}")]
    public IActionResult GetUpload(string id)
        => Serve(_studio.GetUploadFile(id));

    /// <summary>删除一个上传图片（页面移除缩略图时调用）。已被任务引用的不删。</summary>
    [HttpDelete("uploads/{**id}")]
    public ActionResult DeleteUpload(string id)
        => Ok(new { ok = _studio.DeleteUpload(id) });

    [HttpGet("results/{**id}")]
    public IActionResult GetResult(string id)
        => Serve(_studio.GetResultFile(id));

    private IActionResult Serve(FileInfo? file)
    {
        if (file == null) return NotFound("");
        var contentType = Path.GetExtension(file.Name).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            _ => "application/octet-stream"
        };
        return PhysicalFile(file.FullName, contentType, enableRangeProcessing: true);
    }

    [HttpGet("gallery")]
    public ActionResult<object> Gallery() => Ok(new { items = _studio.GetGallery() });

    /// <summary>删除一条工作台历史（结果文件一并删除）。</summary>
    [HttpDelete("gallery/{id}")]
    public ActionResult DeleteGalleryItem(string id)
        => _studio.DeleteGalleryItem(id)
            ? Ok(new { ok = true })
            : NotFound(new { error = "记录不存在或已被删除" });

    /// <summary>把中文提示词翻成英文（图生图模型只认英文；页面上的「英译」按钮用）。</summary>
    [HttpPost("translate")]
    public async Task<ActionResult> Translate([FromBody] StudioTranslateRequest? request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request?.Prompt))
            return BadRequest(new { error = "提示词不能为空" });

        var text = await _studio.TranslatePromptAsync(request.Prompt, ct);
        return text == null
            ? StatusCode(StatusCodes.Status502BadGateway,
                new { error = "翻译服务不可用（未配置线上 AI，且本机 OVMS 未启动）" })
            : Ok(new { text });
    }

    /// <summary>结果目录路径（可用于"打开文件夹"；path 可传日期子目录）。</summary>
    [HttpGet("folder")]
    public ActionResult Folder([FromQuery] string? path)
    {
        var dir = _studio.ResolveResultsFolder(path);
        return dir == null
            ? NotFound(new { error = "目录不存在" })
            : Ok(new { path = dir });
    }

    /// <summary>在宿主机文件管理器里打开结果目录（页面上的「打开文件夹」）。</summary>
    [HttpPost("folder/open")]
    public ActionResult OpenFolder([FromBody] StudioOpenFolderRequest? request)
    {
        var dir = _studio.ResolveResultsFolder(request?.Path);
        if (dir == null) return NotFound(new { error = "目录不存在" });

        var opened = ComfyStudioService.OpenInFileManager(dir);
        return Ok(new
        {
            ok = opened,
            path = dir,
            message = opened ? "已在文件管理器中打开" : "打开失败（服务器可能没有图形界面），路径见下"
        });
    }

    [HttpGet("presets")]
    public ActionResult<object> Presets() => Ok(_studio.GetPresets());

    /// <summary>
    /// 页面上的启/停按钮：POST api/studio/service/{name}/start 与 .../{name}/stop。
    ///
    /// 注意：**不要**把路由写成 <c>service/{name}/{action}</c>。属性路由里 <c>{action}</c> 是保留 token，
    /// 会按"动作名"匹配（本控制器的动作叫 Service），于是 /start、/stop 一律 404 ——
    /// 四个启停按钮曾经全部点击无效（2026-11-30 实机日志确认）。拆成两条显式路由即可。
    /// </summary>
    [HttpPost("service/{name}/start")]
    public Task<ActionResult<StudioServiceActionDto>> StartService(string name, CancellationToken ct)
        => RunServiceActionAsync(name, "start", ct);

    [HttpPost("service/{name}/stop")]
    public Task<ActionResult<StudioServiceActionDto>> StopService(string name, CancellationToken ct)
        => RunServiceActionAsync(name, "stop", ct);

    private async Task<ActionResult<StudioServiceActionDto>> RunServiceActionAsync(string name, string action, CancellationToken ct)
    {
        try
        {
            return Ok(action == "start"
                ? await _studio.StartServiceAsync(name, ct)
                : await _studio.StopServiceAsync(name, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (FileNotFoundException ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            // 未配置启动脚本等配置类错误
            return StatusCode(500, new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ComfyStudio 服务操作失败: {Name}/{Action}", name, action);
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
