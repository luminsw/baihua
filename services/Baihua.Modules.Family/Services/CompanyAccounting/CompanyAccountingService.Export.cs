using System.Globalization;
using System.Text;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>导出的 CSV 文件：带 UTF-8 BOM 的字节内容 + 建议文件名。</summary>
public sealed record CompanyCsvExport(string FileName, byte[] Bytes);

/// <summary>公司记账：流水 / 发票 CSV 导出（UTF-8 BOM、RFC 4180 转义）。</summary>
public partial class CompanyAccountingService
{
    public async Task<CompanyCsvExport> ExportTransactionsCsvAsync(
        int? year = null, int? quarter = null, DateTime? from = null, DateTime? to = null,
        CancellationToken ct = default)
    {
        var (start, end) = ResolveExportRange(year, quarter, from, to);
        var fileName = BuildCsvFileName("company-transactions", year, quarter, from, to);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);

        var query = db.CompanyTransactions.AsNoTracking().Where(t => t.BookId == book.Id);
        if (start.HasValue) query = query.Where(t => t.Date >= start.Value);
        if (end.HasValue) query = query.Where(t => t.Date < end.Value);
        var rows = await query.OrderBy(t => t.Date).ThenBy(t => t.CreatedAt).ToListAsync(ct);
        var dtos = await MapTransactionsAsync(db, book.Id, rows, ct);

        var sb = new StringBuilder();
        AppendCsvRow(sb, "日期", "类型", "分类", "金额", "对方", "账户", "需票", "已关联发票", "备注");
        foreach (var t in dtos)
        {
            var account = t.Type == CompanyTransactionTypes.Transfer
                ? $"{t.AccountName ?? ""}→{t.ToAccountName ?? ""}"
                : t.AccountName ?? "";
            AppendCsvRow(sb,
                t.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TransactionTypeLabel(t.Type),
                t.Category,
                Money(t.Amount),
                t.Counterparty ?? "",
                account,
                t.RequiresInvoice ? "是" : "否",
                t.HasLinkedInvoice ? "是" : "否",
                t.Note ?? "");
        }
        return new CompanyCsvExport(fileName, ToUtf8Bom(sb.ToString()));
    }

    public async Task<CompanyCsvExport> ExportInvoicesCsvAsync(
        int? year = null, int? quarter = null, DateTime? from = null, DateTime? to = null,
        CancellationToken ct = default)
    {
        var (start, end) = ResolveExportRange(year, quarter, from, to);
        var fileName = BuildCsvFileName("company-invoices", year, quarter, from, to);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);

        var query = db.CompanyInvoices.AsNoTracking().Where(i => i.BookId == book.Id);
        if (start.HasValue) query = query.Where(i => i.IssueDate >= start.Value);
        if (end.HasValue) query = query.Where(i => i.IssueDate < end.Value);
        var invoices = await query.OrderBy(i => i.IssueDate).ThenBy(i => i.CreatedAt).ToListAsync(ct);

        var txIds = invoices
            .Where(i => i.TransactionId.HasValue)
            .Select(i => i.TransactionId!.Value)
            .Distinct()
            .ToList();
        var txById = txIds.Count == 0
            ? new Dictionary<Guid, CompanyTransaction>()
            : await db.CompanyTransactions.AsNoTracking()
                .Where(t => t.BookId == book.Id && txIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, ct);

        var sb = new StringBuilder();
        AppendCsvRow(sb,
            "开票日期", "方向", "票种", "发票号码", "发票代码", "对方名称", "对方税号", "项目名称",
            "不含税金额", "税率", "税额", "价税合计", "可抵扣", "状态", "关联流水日期", "关联流水备注", "备注");
        foreach (var i in invoices)
        {
            CompanyTransaction? tx = null;
            if (i.TransactionId is Guid tid) txById.TryGetValue(tid, out tx);
            AppendCsvRow(sb,
                i.IssueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                InvoiceDirectionLabel(i.Direction),
                InvoiceKindLabel(i.Kind),
                i.Number,
                i.InvoiceCode ?? "",
                i.CounterpartyName,
                i.CounterpartyTaxNo ?? "",
                i.ItemName ?? "",
                Money(i.AmountExclTax),
                Rate(i.TaxRate),
                Money(i.TaxAmount),
                Money(i.TotalAmount),
                i.Deductible ? "是" : "否",
                i.Status == CompanyInvoiceStatuses.Void ? "作废" : "有效",
                tx != null ? tx.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "",
                tx?.Note ?? "",
                i.Note ?? "");
        }
        return new CompanyCsvExport(fileName, ToUtf8Bom(sb.ToString()));
    }

    private static (DateTime? Start, DateTime? End) ResolveExportRange(
        int? year, int? quarter, DateTime? from, DateTime? to)
    {
        if (from.HasValue || to.HasValue)
        {
            if (year.HasValue || quarter.HasValue)
                throw new ArgumentException("不能同时使用 year/quarter 与 from/to");
            if (from.HasValue && (from.Value.Year < 2000 || from.Value.Year > 2100))
                throw new ArgumentException("开始日期超出合理范围");
            if (to.HasValue && (to.Value.Year < 2000 || to.Value.Year > 2100))
                throw new ArgumentException("结束日期超出合理范围");
            DateTime? start = from?.Date;
            DateTime? end = to?.Date.AddDays(1);
            if (start.HasValue && end.HasValue && start.Value >= end.Value)
                throw new ArgumentException("开始日期不能晚于结束日期");
            return (start, end);
        }
        if (quarter.HasValue)
        {
            if (quarter < 1 || quarter > 4)
                throw new ArgumentException("季度必须在 1 到 4 之间");
            if (!year.HasValue)
                throw new ArgumentException("指定季度时必须同时指定年份");
        }
        if (year.HasValue)
        {
            if (year < 2000 || year > 2100)
                throw new ArgumentException("年份超出合理范围");
            if (quarter.HasValue)
            {
                var qStart = new DateTime(year.Value, (quarter.Value - 1) * 3 + 1, 1);
                return (qStart, qStart.AddMonths(3));
            }
            var yStart = new DateTime(year.Value, 1, 1);
            return (yStart, yStart.AddYears(1));
        }
        return (null, null);
    }

    private static string BuildCsvFileName(
        string prefix, int? year, int? quarter, DateTime? from, DateTime? to)
    {
        if (from.HasValue || to.HasValue)
        {
            var f = from?.ToString("yyyyMMdd", CultureInfo.InvariantCulture) ?? "start";
            var t = to?.ToString("yyyyMMdd", CultureInfo.InvariantCulture) ?? "end";
            return $"{prefix}-{f}-{t}.csv";
        }
        if (year.HasValue && quarter.HasValue) return $"{prefix}-{year}Q{quarter}.csv";
        if (year.HasValue) return $"{prefix}-{year}.csv";
        return $"{prefix}-all.csv";
    }

    private static void AppendCsvRow(StringBuilder sb, params string[] fields)
    {
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(EscapeCsvField(fields[i]));
        }
        sb.Append("\r\n");
    }

    private static string EscapeCsvField(string? value)
    {
        var v = value ?? "";
        if (v.IndexOfAny([',', '"', '\r', '\n']) >= 0)
            return "\"" + v.Replace("\"", "\"\"") + "\"";
        return v;
    }

    private static byte[] ToUtf8Bom(string text)
    {
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(text);
        var bytes = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);
        return bytes;
    }

    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Rate(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string TransactionTypeLabel(string type) => type switch
    {
        CompanyTransactionTypes.Income => "收入",
        CompanyTransactionTypes.Expense => "支出",
        CompanyTransactionTypes.Transfer => "内部转账",
        _ => type
    };

    private static string InvoiceDirectionLabel(string direction)
        => direction == CompanyInvoiceDirections.Input ? "进项" : "销项";

    private static string InvoiceKindLabel(string kind) => kind switch
    {
        CompanyInvoiceKinds.Special => "专票",
        CompanyInvoiceKinds.General => "普票",
        CompanyInvoiceKinds.Other => "其他凭证",
        _ => kind
    };
}
