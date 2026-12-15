using Baihua.Contracts.CompanyAccounting;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.CompanyAccounting;

/// <summary>公司记账 API：电子发票原件附件与半自动转记账（I13）。</summary>
public partial class CompanyAccountingController
{
    /// <summary>上传/替换发票原件（JPG/PNG/WebP/GIF/PDF/OFD/XML，≤ 20 MB）</summary>
    [HttpPost("invoices/{id:guid}/attachment")]
    [ProducesResponseType(typeof(CompanyInvoiceDto), 200)]
    public Task<IActionResult> UploadInvoiceAttachment(
        Guid id, [FromBody] CompanyInvoiceAttachmentRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.UploadInvoiceAttachmentAsync(id, request, ct)), "上传发票原件失败");

    /// <summary>读取发票原件二进制（供 WebUI 预览 / 下载）</summary>
    [HttpGet("invoices/{id:guid}/attachment")]
    public Task<IActionResult> GetInvoiceAttachment(Guid id, CancellationToken ct)
        => RunAsync(async () =>
        {
            var content = await _service.OpenInvoiceAttachmentStreamAsync(id, ct);
            return new FileStreamResult(content.Content, content.ContentType)
            {
                FileDownloadName = content.FileName,
                EnableRangeProcessing = true
            };
        }, "读取发票原件失败");

    /// <summary>删除发票原件附件（发票记录保留）</summary>
    [HttpDelete("invoices/{id:guid}/attachment")]
    [ProducesResponseType(typeof(CompanyInvoiceDto), 200)]
    public Task<IActionResult> DeleteInvoiceAttachment(Guid id, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.DeleteInvoiceAttachmentAsync(id, ct)), "删除发票原件失败");

    /// <summary>发票可匹配的已有流水建议（同方向、金额一致，按日期/对方/备注排序；仅建议不自动关联）</summary>
    [HttpGet("invoices/{id:guid}/transaction-suggestions")]
    [ProducesResponseType(typeof(List<CompanyInvoiceTransactionSuggestionDto>), 200)]
    public Task<IActionResult> GetInvoiceTransactionSuggestions(Guid id, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.GetInvoiceTransactionSuggestionsAsync(id, ct)),
            "获取发票匹配流水建议失败");

    /// <summary>将有效正数发票一键转成记账流水并关联（半自动，用户确认后调用）</summary>
    [HttpPost("invoices/{id:guid}/convert-to-transaction")]
    [ProducesResponseType(typeof(CompanyInvoiceConvertResultDto), 200)]
    public Task<IActionResult> ConvertInvoiceToTransaction(
        Guid id, [FromBody] CompanyInvoiceConvertRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.CreateTransactionFromInvoiceAsync(id, request, ct)),
            "发票转记账失败");
}
