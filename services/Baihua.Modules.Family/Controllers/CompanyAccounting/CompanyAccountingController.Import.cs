using Baihua.Contracts.CompanyAccounting;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.CompanyAccounting;

/// <summary>公司记账 API：银行流水 CSV 导入（预览 + 确认导入）。</summary>
public partial class CompanyAccountingController
{
    /// <summary>解析上传的银行流水 CSV 并返回预览（含重复标记、建议分类、逐行错误）</summary>
    [HttpPost("import/bank-csv/preview")]
    [ProducesResponseType(typeof(CompanyBankImportPreviewDto), 200)]
    public Task<IActionResult> PreviewBankImport([FromBody] CompanyBankImportPreviewRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.PreviewBankImportAsync(request, ct)), "解析银行流水 CSV 失败");

    /// <summary>确认导入勾选的行（按指纹去重；逐行可覆盖分类与是否需票）</summary>
    [HttpPost("import/bank-csv/commit")]
    [ProducesResponseType(typeof(CompanyBankImportResultDto), 200)]
    public Task<IActionResult> CommitBankImport([FromBody] CompanyBankImportCommitRequest request, CancellationToken ct)
        => RunAsync(async () => Ok(await _service.CommitBankImportAsync(request, ct)), "导入银行流水失败");
}
