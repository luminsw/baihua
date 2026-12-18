using Baihua.Contracts.Uplink;
using Baihua.Modules.Vault.Services.Uplink;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Vault.Controllers;

/// <summary>
/// 百花 → 花阁 上行入口。
/// 路由不在 publicPaths 内，因此天然受 AdminNetworkPolicy（loopback / BAIHUA_ADMIN_ALLOWED_NETS）限制；
/// WebUI 侧还会再校验「本机管理员 + 已绑定」，普通用户与局域网访客都看不到也用不了。
/// </summary>
[ApiController]
[Route("api/vault-uplink")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class VaultUplinkController : ControllerBase
{
    private readonly VaultUplinkService _uplink;
    private readonly ILogger<VaultUplinkController> _logger;

    public VaultUplinkController(VaultUplinkService uplink, ILogger<VaultUplinkController> logger)
    {
        _uplink = uplink;
        _logger = logger;
    }

    /// <summary>绑定状态。</summary>
    [HttpGet("status")]
    public async Task<ActionResult<UplinkStatusDto>> GetStatusAsync(CancellationToken ct)
        => Ok(await _uplink.GetStatusAsync(ct));

    /// <summary>用配对码绑定花阁来源。</summary>
    [HttpPost("pair")]
    public async Task<IActionResult> PairAsync([FromBody] UplinkPairRequestDto request, CancellationToken ct)
    {
        var outcome = await _uplink.PairAsync(request, ct);
        if (outcome.Error != null)
        {
            _logger.LogWarning("绑定花阁失败：{Error}", outcome.Error);
            return StatusCode(outcome.StatusCode, new { error = outcome.Error });
        }

        return Ok(outcome.Value);
    }

    /// <summary>解除本地绑定（不会吊销花阁侧来源，需要在花阁 WUC 里吊销）。</summary>
    [HttpPost("unbind")]
    public async Task<IActionResult> UnbindAsync(CancellationToken ct)
    {
        var removed = await _uplink.UnbindAsync(ct);
        return removed
            ? Ok(new { success = true })
            : BadRequest(new { error = "当前没有绑定" });
    }

    /// <summary>可上行的知识库。</summary>
    [HttpGet("vaults")]
    public async Task<ActionResult<List<UplinkVaultCandidateDto>>> GetVaultsAsync(CancellationToken ct)
        => Ok(await _uplink.GetCandidatesAsync(ct));

    /// <summary>发起一次上行。</summary>
    [HttpPost("transfers")]
    public async Task<IActionResult> StartAsync([FromBody] UplinkTransferRequestDto request, CancellationToken ct)
    {
        var outcome = await _uplink.StartTransferAsync(request, ct);
        if (outcome.Error != null)
        {
            return StatusCode(outcome.StatusCode, new { error = outcome.Error });
        }

        return Ok(new { jobId = outcome.Value });
    }

    /// <summary>任务进度。</summary>
    [HttpGet("transfers/{jobId}")]
    public async Task<ActionResult<UplinkTransferJobDto>> GetJobAsync(string jobId, CancellationToken ct)
    {
        var job = await _uplink.GetJobAsync(jobId, ct);
        return job == null ? NotFound(new { error = "任务不存在" }) : Ok(job);
    }

    /// <summary>最近的任务历史。</summary>
    [HttpGet("transfers")]
    public async Task<ActionResult<List<UplinkTransferJobDto>>> ListJobsAsync(CancellationToken ct)
        => Ok(await _uplink.ListJobsAsync(20, ct));

    /// <summary>取消正在传输的任务。</summary>
    [HttpPost("transfers/{jobId}/cancel")]
    public async Task<IActionResult> CancelAsync(string jobId, CancellationToken ct)
    {
        var outcome = await _uplink.CancelAsync(jobId, ct);
        return outcome.Error != null
            ? StatusCode(outcome.StatusCode, new { error = outcome.Error })
            : Ok(new { cancelled = true });
    }

    /// <summary>按原参数重试（只补传云端还缺的内容）。</summary>
    [HttpPost("transfers/{jobId}/retry")]
    public async Task<IActionResult> RetryAsync(string jobId, CancellationToken ct)
    {
        var outcome = await _uplink.RetryAsync(jobId, ct);
        return outcome.Error != null
            ? StatusCode(outcome.StatusCode, new { error = outcome.Error })
            : Ok(new { jobId = outcome.Value });
    }

    /// <summary>冲突详情：本地与云端正文。</summary>
    [HttpGet("transfers/{jobId}/conflicts/{*path}")]
    public async Task<IActionResult> GetConflictAsync(string jobId, string path, CancellationToken ct)
    {
        var outcome = await _uplink.GetConflictDetailAsync(jobId, path, ct);
        return outcome.Error != null
            ? StatusCode(outcome.StatusCode, new { error = outcome.Error })
            : Ok(outcome.Value);
    }

    /// <summary>某知识库的忽略清单。</summary>
    [HttpGet("vaults/{vaultId}/ignored")]
    public async Task<ActionResult<List<string>>> ListIgnoredAsync(string vaultId, CancellationToken ct)
        => Ok(await _uplink.ListIgnoredAsync(vaultId, ct));

    /// <summary>忽略一篇笔记（之后整库传输不再包含它）。</summary>
    [HttpPost("vaults/{vaultId}/ignored")]
    public async Task<IActionResult> AddIgnoredAsync(string vaultId, [FromBody] UplinkIgnoreRequestDto request, CancellationToken ct)
    {
        var outcome = await _uplink.AddIgnoredAsync(vaultId, request.Path, ct);
        return outcome.Error != null
            ? StatusCode(outcome.StatusCode, new { error = outcome.Error })
            : Ok(new { added = outcome.Value });
    }

    /// <summary>取消忽略。</summary>
    [HttpDelete("vaults/{vaultId}/ignored")]
    public async Task<IActionResult> RemoveIgnoredAsync(string vaultId, [FromQuery] string path, CancellationToken ct)
        => Ok(new { removed = await _uplink.RemoveIgnoredAsync(vaultId, path, ct) });
}
