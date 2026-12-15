using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>公司记账：季度税费估算（内部测算）。</summary>
public partial class CompanyAccountingService
{
    public async Task<CompanyTaxEstimateDto> GetTaxEstimateAsync(
        int? year = null, int? quarter = null, CancellationToken ct = default)
    {
        var now = DateTime.Today;
        var y = year ?? now.Year;
        var q = quarter ?? ((now.Month - 1) / 3 + 1);
        if (q < 1 || q > 4)
            throw new ArgumentException("季度必须在 1 到 4 之间");
        if (y < 2000 || y > 2100)
            throw new ArgumentException("年份超出合理范围");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var tax = await EnsureTaxSettingAsync(db, book.Id, ct);

        var quarterStart = new DateTime(y, (q - 1) * 3 + 1, 1);
        var quarterEnd = quarterStart.AddMonths(3);
        var yearStart = new DateTime(y, 1, 1);

        var quarterInvoices = await db.CompanyInvoices.AsNoTracking()
            .Where(i => i.BookId == book.Id && i.Status == CompanyInvoiceStatuses.Valid &&
                        i.IssueDate >= quarterStart && i.IssueDate < quarterEnd)
            .Select(i => new { i.Direction, i.Kind, i.AmountExclTax, i.TaxAmount, i.Deductible })
            .ToListAsync(ct);

        var outputInvoices = quarterInvoices
            .Where(i => i.Direction == CompanyInvoiceDirections.Output)
            .ToList();
        var specialSales = outputInvoices
            .Where(i => i.Kind == CompanyInvoiceKinds.Special)
            .Sum(i => i.AmountExclTax);
        var otherSales = outputInvoices
            .Where(i => i.Kind != CompanyInvoiceKinds.Special)
            .Sum(i => i.AmountExclTax);
        var outputTax = outputInvoices.Sum(i => i.TaxAmount);
        var deductibleInputTax = quarterInvoices
            .Where(i => i.Direction == CompanyInvoiceDirections.Input &&
                        i.Kind == CompanyInvoiceKinds.Special && i.Deductible)
            .Sum(i => i.TaxAmount);

        // 本季未开票收入：本季收入流水中没有关联任何有效销项发票的部分（含税金额）。
        // 只统计「增值税应税」分类：预置利息收入/政府补贴/营业外收入与自定义的非应税分类不计入。
        var nonVatTaxableIncomeCategories = new HashSet<string>(
            CompanyAccountingCategories.NonVatTaxableIncome, StringComparer.Ordinal);
        var customIncomeCategories = await db.CompanyCategories.AsNoTracking()
            .Where(c => c.BookId == book.Id && c.Type == CompanyTransactionTypes.Income)
            .Select(c => new { c.Name, c.IsVatTaxable })
            .ToListAsync(ct);
        foreach (var c in customIncomeCategories)
        {
            if (c.IsVatTaxable) nonVatTaxableIncomeCategories.Remove(c.Name);
            else nonVatTaxableIncomeCategories.Add(c.Name);
        }
        var linkedOutputTxIds = (await db.CompanyInvoices.AsNoTracking()
                .Where(i => i.BookId == book.Id &&
                            i.Status == CompanyInvoiceStatuses.Valid &&
                            i.Direction == CompanyInvoiceDirections.Output &&
                            i.TransactionId != null)
                .Select(i => i.TransactionId!.Value)
                .ToListAsync(ct))
            .ToHashSet();
        var quarterIncome = await db.CompanyTransactions.AsNoTracking()
            .Where(t => t.BookId == book.Id &&
                        t.Type == CompanyTransactionTypes.Income &&
                        t.Date >= quarterStart && t.Date < quarterEnd)
            .Select(t => new { t.Id, t.Amount, t.Category })
            .ToListAsync(ct);
        var uninvoicedIncome = quarterIncome
            .Where(t => !linkedOutputTxIds.Contains(t.Id) &&
                        !nonVatTaxableIncomeCategories.Contains(t.Category))
            .Sum(t => t.Amount);

        // 年度累计收支：年初至所选季度末（不含 transfer）
        var ytdTx = await db.CompanyTransactions.AsNoTracking()
            .Where(t => t.BookId == book.Id &&
                        t.Date >= yearStart && t.Date < quarterEnd &&
                        (t.Type == CompanyTransactionTypes.Income || t.Type == CompanyTransactionTypes.Expense))
            .Select(t => new { t.Type, t.Amount })
            .ToListAsync(ct);
        var ytdIncome = ytdTx.Where(t => t.Type == CompanyTransactionTypes.Income).Sum(t => t.Amount);
        var ytdExpense = ytdTx.Where(t => t.Type == CompanyTransactionTypes.Expense).Sum(t => t.Amount);

        return CompanyTaxCalculator.Calculate(new CompanyTaxInput
        {
            Year = y,
            Quarter = q,
            Settings = ToDto(tax),
            OutputSpecialSalesExTax = specialSales,
            OutputOtherSalesExTax = otherSales,
            OutputTax = outputTax,
            DeductibleInputTax = deductibleInputTax,
            UninvoicedIncome = uninvoicedIncome,
            YtdIncome = ytdIncome,
            YtdExpense = ytdExpense
        });
    }
}
