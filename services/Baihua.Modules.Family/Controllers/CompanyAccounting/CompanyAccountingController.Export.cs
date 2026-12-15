using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.CompanyAccounting;

/// <summary>公司记账：流水 / 发票 CSV 导出端点。</summary>
public partial class CompanyAccountingController
{
    /// <summary>导出流水 CSV（UTF-8 BOM；支持 year/quarter 或 from/to 日期区间）</summary>
    [HttpGet("export/transactions.csv")]
    public Task<IActionResult> ExportTransactionsCsv(
        [FromQuery] int? year = null, [FromQuery] int? quarter = null,
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        CancellationToken ct = default)
        => RunExportAsync(() => _service.ExportTransactionsCsvAsync(year, quarter, from, to, ct), "导出公司流水 CSV 失败");

    /// <summary>导出发票 CSV（UTF-8 BOM；支持 year/quarter 或 from/to 日期区间）</summary>
    [HttpGet("export/invoices.csv")]
    public Task<IActionResult> ExportInvoicesCsv(
        [FromQuery] int? year = null, [FromQuery] int? quarter = null,
        [FromQuery] DateTime? from = null, [FromQuery] DateTime? to = null,
        CancellationToken ct = default)
        => RunExportAsync(() => _service.ExportInvoicesCsvAsync(year, quarter, from, to, ct), "导出公司发票 CSV 失败");

    private async Task<IActionResult> RunExportAsync(
        Func<Task<Services.CompanyAccounting.CompanyCsvExport>> action, string failureMessage)
    {
        try
        {
            var file = await action();
            return File(file.Bytes, "text/csv; charset=utf-8", file.FileName);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Message}", failureMessage);
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
