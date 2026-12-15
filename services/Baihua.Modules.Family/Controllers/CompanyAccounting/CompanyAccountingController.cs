using Baihua.Contracts.CompanyAccounting;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.CompanyAccounting;

/// <summary>
/// 一人公司记账 API（/api/company-accounting）。
/// 账套 / 税务参数 / 资金账户 / 流水 / 发票 / 汇总 / 税费估算 / 导出。
/// </summary>
[ApiController]
[Route("api/company-accounting")]
public partial class CompanyAccountingController : ControllerBase
{
    private readonly CompanyAccountingService _service;
    private readonly CompanyInvoiceOcrService _ocrService;
    private readonly ILogger<CompanyAccountingController> _logger;

    public CompanyAccountingController(
        CompanyAccountingService service,
        CompanyInvoiceOcrService ocrService,
        ILogger<CompanyAccountingController> logger)
    {
        _service = service;
        _ocrService = ocrService;
        _logger = logger;
    }

    // ---------------- 账套与税务参数 ----------------

    /// <summary>获取默认账套（不存在则创建）+ 税务参数</summary>
    [HttpGet("book")]
    [ProducesResponseType(typeof(CompanyBookResponse), 200)]
    public Task<IActionResult> GetBook(CancellationToken ct)
        => RunAsync(async () => Ok(await _service.GetBookAsync(ct)), "获取公司账套失败");

    /// <summary>更新默认账套资料</summary>
    [HttpPut("book")]
    [ProducesResponseType(typeof(CompanyBookDto), 200)]
    public Task<IActionResult> UpdateBook([FromBody] CompanyBookUpdateRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.UpdateBookAsync(request, ct)), "更新公司账套失败");

    /// <summary>账套列表（默认/当前激活账套排最前）</summary>
    [HttpGet("books")]
    [ProducesResponseType(typeof(List<CompanyBookDto>), 200)]
    public Task<IActionResult> GetBooks(CancellationToken ct)
        => RunAsync(async () => Ok(await _service.GetBooksAsync(ct)), "获取公司账套列表失败");

    /// <summary>新建账套（不自动切换）</summary>
    [HttpPost("books")]
    [ProducesResponseType(typeof(CompanyBookDto), 200)]
    public Task<IActionResult> CreateBook([FromBody] CompanyBookCreateRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.CreateBookAsync(request, ct)), "新建公司账套失败");

    /// <summary>切换当前默认（激活）账套</summary>
    [HttpPost("books/{id:guid}/activate")]
    [ProducesResponseType(typeof(CompanyBookResponse), 200)]
    public Task<IActionResult> ActivateBook(Guid id, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.ActivateBookAsync(id, ct)), "切换公司账套失败");

    /// <summary>获取税务参数</summary>
    [HttpGet("tax-settings")]
    [ProducesResponseType(typeof(CompanyTaxSettingDto), 200)]
    public Task<IActionResult> GetTaxSettings(CancellationToken ct)
        => RunAsync(async () => Ok(await _service.GetTaxSettingsAsync(ct)), "获取税务参数失败");

    /// <summary>更新税务参数</summary>
    [HttpPut("tax-settings")]
    [ProducesResponseType(typeof(CompanyTaxSettingDto), 200)]
    public Task<IActionResult> UpdateTaxSettings([FromBody] CompanyTaxSettingUpdateRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.UpdateTaxSettingsAsync(request, ct)), "更新税务参数失败");

    /// <summary>季度税费估算（内部测算，附参数快照与口径提示）</summary>
    [HttpGet("tax-estimate")]
    [ProducesResponseType(typeof(CompanyTaxEstimateDto), 200)]
    public Task<IActionResult> GetTaxEstimate(
        [FromQuery] int? year = null, [FromQuery] int? quarter = null, CancellationToken ct = default)
        => RunAsync(async () => Ok(await _service.GetTaxEstimateAsync(year, quarter, ct)), "税费估算失败");

    // ---------------- 资金账户 ----------------

    /// <summary>账户列表（含实时余额；includeArchived=true 时包含归档账户）</summary>
    [HttpGet("accounts")]
    [ProducesResponseType(typeof(List<CompanyAccountDto>), 200)]
    public Task<IActionResult> GetAccounts([FromQuery] bool includeArchived = false, CancellationToken ct = default)
        => RunAsync(async () => Ok(await _service.GetAccountsAsync(includeArchived, ct)), "获取资金账户失败");

    /// <summary>新建账户</summary>
    [HttpPost("accounts")]
    [ProducesResponseType(typeof(CompanyAccountDto), 200)]
    public Task<IActionResult> CreateAccount([FromBody] CompanyAccountRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.CreateAccountAsync(request, ct)), "新建资金账户失败");

    /// <summary>修改账户</summary>
    [HttpPut("accounts/{id:guid}")]
    [ProducesResponseType(typeof(CompanyAccountDto), 200)]
    public Task<IActionResult> UpdateAccount(Guid id, [FromBody] CompanyAccountRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.UpdateAccountAsync(id, request, ct)), "修改资金账户失败");

    /// <summary>删除账户（有流水引用时 400，提示改为归档）</summary>
    [HttpDelete("accounts/{id:guid}")]
    public Task<IActionResult> DeleteAccount(Guid id, CancellationToken ct)
        => RunAsync(async () =>
        {
            await _service.DeleteAccountAsync(id, ct);
            return Ok(new { ok = true });
        }, "删除资金账户失败");

    // ---------------- 统一错误映射 ----------------

    private async Task<IActionResult> RunAsync(Func<Task<IActionResult>> action, string failureMessage)
    {
        try
        {
            return await action();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (CompanyConflictException ex)
        {
            return Conflict(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Message}", failureMessage);
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
