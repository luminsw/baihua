using Baihua.Core.Services;
using Baihua.Contracts.LocalModels;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.AI;

/// <summary>
/// 本地大模型注册表只读 API（WebUI 展示用）。
/// 注册/注销由 Agent 经 MCP 工具操作，此 Controller 仅提供列表查询。
/// </summary>
[ApiController]
[Route("api/local-models")]
public class LocalModelRegistryController : ControllerBase
{
    private readonly LocalModelRegistryService _registry;
    private readonly LocalRuntimeService _runtime;
    private readonly LocalRuntimeSettingsService _runtimeSettings;

    public LocalModelRegistryController(
        LocalModelRegistryService registry,
        LocalRuntimeService runtime,
        LocalRuntimeSettingsService runtimeSettings)
    {
        _registry = registry;
        _runtime = runtime;
        _runtimeSettings = runtimeSettings;
    }

    [HttpGet("registry")]
    public async Task<IActionResult> GetRegistry()
    {
        var models = await _registry.ListAsync();
        return Ok(models);
    }

    /// <summary>本机推理服务（mlx / mlx-vlm）状态列表，供「本地模型」页启停按钮展示。</summary>
    [HttpGet("runtime")]
    public async Task<IActionResult> GetRuntimeStatus(CancellationToken ct)
        => Ok(await _runtime.GetStatusAsync(ct));

    /// <summary>本地推理服务偏好（按需自动启动；默认关闭）。</summary>
    [HttpGet("runtime/settings")]
    public ActionResult<LocalRuntimeSettingsDto> GetRuntimeSettings()
        => Ok(new LocalRuntimeSettingsDto { AutoStart = _runtimeSettings.GetAutoStart() });

    [HttpPost("runtime/settings")]
    public ActionResult<LocalRuntimeSettingsDto> SetRuntimeSettings([FromBody] LocalRuntimeSettingsDto request)
    {
        _runtimeSettings.SetAutoStart(request?.AutoStart == true);
        return Ok(new LocalRuntimeSettingsDto { AutoStart = _runtimeSettings.GetAutoStart() });
    }

    // 注意：不要写成 runtime/{id}/{action} —— 属性路由里 {action} 是保留 token（见 StudioController 注释）。
    [HttpPost("runtime/{id}/start")]
    public async Task<IActionResult> StartRuntime(string id, CancellationToken ct)
    {
        try
        {
            return Ok(await _runtime.StartAsync(id, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpPost("runtime/{id}/stop")]
    public async Task<IActionResult> StopRuntime(string id, CancellationToken ct)
    {
        try
        {
            return Ok(await _runtime.StopAsync(id, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
