using Baihua.Contracts.CompanyAccounting;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.CompanyAccounting;

/// <summary>公司记账 API：发票管理。</summary>
public partial class CompanyAccountingController
{
    /// <summary>发票列表（年/季度、方向、状态、关键字筛选，开票日期倒序）</summary>
    [HttpGet("invoices")]
    [ProducesResponseType(typeof(List<CompanyInvoiceDto>), 200)]
    public Task<IActionResult> GetInvoices(
        [FromQuery] int? year = null, [FromQuery] int? quarter = null,
        [FromQuery] string? direction = null, [FromQuery] string? status = null,
        [FromQuery] string? keyword = null, CancellationToken ct = default)
        => RunAsync(async () => Ok(await _service.GetInvoicesAsync(year, quarter, direction, status, keyword, ct)),
            "获取公司发票失败");

    /// <summary>新增发票（金额自动补齐/校验、唯一号检查；重复号返回 409）</summary>
    [HttpPost("invoices")]
    [ProducesResponseType(typeof(CompanyInvoiceDto), 200)]
    public Task<IActionResult> CreateInvoice([FromBody] CompanyInvoiceRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.CreateInvoiceAsync(request, ct)), "新增公司发票失败");

    /// <summary>修改发票（含作废/恢复、改关联流水）</summary>
    [HttpPut("invoices/{id:guid}")]
    [ProducesResponseType(typeof(CompanyInvoiceDto), 200)]
    public Task<IActionResult> UpdateInvoice(Guid id, [FromBody] CompanyInvoiceRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.UpdateInvoiceAsync(id, request, ct)), "修改公司发票失败");

    /// <summary>删除误录发票（仅未关联流水时允许；已关联请改为作废）</summary>
    [HttpDelete("invoices/{id:guid}")]
    public Task<IActionResult> DeleteInvoice(Guid id, CancellationToken ct)
        => RunAsync(async () =>
        {
            await _service.DeleteInvoiceAsync(id, ct);
            return Ok(new { ok = true });
        }, "删除公司发票失败");
}
