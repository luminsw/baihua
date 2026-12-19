using Baihua.Contracts.OpenWebUi;
using Baihua.Core.Services;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Ai.Controllers;

/// <summary>AI 对话入口页的 Open WebUI 服务启停 API。</summary>
[ApiController]
[Route("api/open-webui")]
public class OpenWebUiController : ControllerBase
{
    private readonly OpenWebUiRuntimeService _runtime;
    private readonly ILogger<OpenWebUiController> _logger;

    public OpenWebUiController(OpenWebUiRuntimeService runtime, ILogger<OpenWebUiController> logger)
    {
        _runtime = runtime;
        _logger = logger;
    }

    [HttpGet("status")]
    public async Task<ActionResult<OpenWebUiRuntimeStatusDto>> Status(CancellationToken ct)
        => Ok(await _runtime.GetStatusAsync(ct));

    [HttpPost("start")]
    public async Task<ActionResult<OpenWebUiRuntimeActionDto>> Start(CancellationToken ct)
        => await RunAsync(() => _runtime.StartAsync(ct), "start");

    [HttpPost("stop")]
    public async Task<ActionResult<OpenWebUiRuntimeActionDto>> Stop(CancellationToken ct)
        => await RunAsync(() => _runtime.StopAsync(ct), "stop");

    private async Task<ActionResult<OpenWebUiRuntimeActionDto>> RunAsync(
        Func<Task<OpenWebUiRuntimeActionDto>> action, string name)
    {
        try
        {
            return Ok(await action());
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Open WebUI 服务操作失败: {Action}", name);
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
