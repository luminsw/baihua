using Baihua.Contracts.CompanyAccounting;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.CompanyAccounting;

/// <summary>公司记账 API：流水与汇总。</summary>
public partial class CompanyAccountingController
{
    /// <summary>流水列表（按年/月、类型、账户、关键字筛选，日期倒序）</summary>
    [HttpGet("transactions")]
    [ProducesResponseType(typeof(List<CompanyTransactionDto>), 200)]
    public Task<IActionResult> GetTransactions(
        [FromQuery] int? year = null, [FromQuery] int? month = null, [FromQuery] string? type = null,
        [FromQuery] Guid? accountId = null, [FromQuery] string? keyword = null, [FromQuery] int? limit = null,
        CancellationToken ct = default)
        => RunAsync(async () => Ok(await _service.GetTransactionsAsync(year, month, type, accountId, keyword, limit, ct)),
            "获取公司流水失败");

    /// <summary>新增流水</summary>
    [HttpPost("transactions")]
    [ProducesResponseType(typeof(CompanyTransactionDto), 200)]
    public Task<IActionResult> AddTransaction([FromBody] CompanyTransactionRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.CreateTransactionAsync(request, ct)), "新增公司流水失败");

    /// <summary>修改流水</summary>
    [HttpPut("transactions/{id:guid}")]
    [ProducesResponseType(typeof(CompanyTransactionDto), 200)]
    public Task<IActionResult> UpdateTransaction(Guid id, [FromBody] CompanyTransactionRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.UpdateTransactionAsync(id, request, ct)), "修改公司流水失败");

    /// <summary>删除流水（已关联发票仅解除关联，发票保留）</summary>
    [HttpDelete("transactions/{id:guid}")]
    public Task<IActionResult> DeleteTransaction(Guid id, CancellationToken ct)
        => RunAsync(async () =>
        {
            await _service.DeleteTransactionAsync(id, ct);
            return Ok(new { ok = true });
        }, "删除公司流水失败");

    /// <summary>月度/季度汇总（year + month 或 year + quarter，缺省为本月）</summary>
    [HttpGet("summary")]
    [ProducesResponseType(typeof(CompanySummaryDto), 200)]
    public Task<IActionResult> GetSummary(
        [FromQuery] int? year = null, [FromQuery] int? month = null, [FromQuery] int? quarter = null,
        CancellationToken ct = default)
        => RunAsync(async () => Ok(await _service.GetSummaryAsync(year, month, quarter, ct)),
            "获取公司记账汇总失败");

    /// <summary>待开票收入 / 缺成本票支出清单</summary>
    [HttpGet("pending-invoices")]
    [ProducesResponseType(typeof(CompanyPendingInvoicesDto), 200)]
    public Task<IActionResult> GetPendingInvoices(CancellationToken ct)
        => RunAsync(async () => Ok(await _service.GetPendingInvoicesAsync(ct)), "获取待票清单失败");
}
