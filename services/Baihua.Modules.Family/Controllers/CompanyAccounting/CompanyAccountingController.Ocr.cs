using Baihua.Contracts.CompanyAccounting;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.CompanyAccounting;

/// <summary>公司记账 API：发票 OCR 辅助识别（仅识别并返回字段，不落库）。</summary>
public partial class CompanyAccountingController
{
    /// <summary>识别发票图片并返回可预填的字段（需本机视觉模型服务可用）</summary>
    [HttpPost("invoices/ocr")]
    [ProducesResponseType(typeof(CompanyInvoiceOcrResultDto), 200)]
    public Task<IActionResult> RecognizeInvoice([FromBody] CompanyInvoiceOcrRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _ocrService.RecognizeAsync(request, ct)), "识别发票失败");
}
