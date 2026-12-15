using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>
/// 公司记账：银行流水 CSV 导入（预览 + 确认导入）。
/// 同一账户下按「日期 + 收支 + 金额 + 对方 + 备注 + 同键序号」的 SHA-256 指纹去重，
/// 重复导入同一份（或有重叠的）对账单不会产生重复流水。
/// </summary>
public partial class CompanyAccountingService
{
    // ---------------- 预览 ----------------

    public async Task<CompanyBankImportPreviewDto> PreviewBankImportAsync(
        CompanyBankImportPreviewRequest req, CancellationToken ct = default)
    {
        var bytes = DecodeImportContent(req.ContentBase64);
        var parse = BankStatementCsvParser.Parse(bytes, req.FileName);
        var fileName = NormalizeImportFileName(req.FileName);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        await ValidateImportAccountAsync(db, book.Id, req.AccountId, ct);

        var existingHashes = await LoadImportHashesAsync(db, book.Id, ct);

        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var rows = new List<CompanyBankImportRowDto>(parse.Rows.Count);
        var duplicateCount = 0;
        decimal incomeAmount = 0m, expenseAmount = 0m;
        foreach (var r in parse.Rows)
        {
            var hash = NextImportHash(req.AccountId, r, occurrences);
            var category = string.IsNullOrWhiteSpace(r.Category)
                ? BankStatementCsvParser.SuggestCategory(r.Type, r.Counterparty, r.Note)
                : r.Category!;
            var isDuplicate = existingHashes.Contains(hash);
            if (isDuplicate) duplicateCount++;
            if (r.Type == CompanyTransactionTypes.Income) incomeAmount += r.Amount;
            else expenseAmount += r.Amount;
            rows.Add(new CompanyBankImportRowDto
            {
                LineNumber = r.LineNumber,
                Date = r.Date,
                Type = r.Type,
                Amount = r.Amount,
                Counterparty = r.Counterparty,
                Note = r.Note,
                SuggestedCategory = category,
                SuggestedRequiresInvoice = BankStatementCsvParser.SuggestRequiresInvoice(category),
                IsDuplicate = isDuplicate
            });
        }

        return new CompanyBankImportPreviewDto
        {
            FileName = fileName,
            Rows = rows,
            Errors = parse.Errors
                .Select(e => new CompanyBankImportRowErrorDto { LineNumber = e.LineNumber, Message = e.Message })
                .ToList(),
            TotalRows = parse.Rows.Count + parse.Errors.Count + parse.SkippedCount,
            SkippedCount = parse.SkippedCount,
            DuplicateCount = duplicateCount,
            IncomeAmount = incomeAmount,
            ExpenseAmount = expenseAmount
        };
    }

    // ---------------- 确认导入 ----------------

    public async Task<CompanyBankImportResultDto> CommitBankImportAsync(
        CompanyBankImportCommitRequest req, CancellationToken ct = default)
    {
        var bytes = DecodeImportContent(req.ContentBase64);
        if (req.SelectedLineNumbers is null || req.SelectedLineNumbers.Count == 0)
            throw new ArgumentException("请至少勾选一笔要导入的流水");
        var selected = req.SelectedLineNumbers.Distinct().ToHashSet();
        if (selected.Count > BankStatementCsvParser.MaxRows)
            throw new ArgumentException($"一次最多导入 {BankStatementCsvParser.MaxRows} 笔流水");

        var incomeDefault = NormalizeRequired(req.IncomeCategory, "默认收入分类", 50);
        var expenseDefault = NormalizeRequired(req.ExpenseCategory, "默认支出分类", 50);
        var overridesByLine = new Dictionary<int, CompanyBankImportRowOverride>();
        foreach (var o in req.Overrides ?? [])
        {
            if (o is null) continue;
            overridesByLine[o.LineNumber] = o;
        }

        var parse = BankStatementCsvParser.Parse(bytes, req.FileName);
        var validLines = parse.Rows.Select(r => r.LineNumber).ToHashSet();
        var unknown = selected.Where(line => !validLines.Contains(line)).OrderBy(l => l).ToList();
        if (unknown.Count > 0)
            throw new ArgumentException($"第 {unknown[0]} 行不在可导入流水中，请重新预览后再导入");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        await ValidateImportAccountAsync(db, book.Id, req.AccountId, ct);

        var existingHashes = await LoadImportHashesAsync(db, book.Id, ct);
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var now = DateTime.UtcNow;
        var imported = 0;
        var skippedDuplicate = 0;
        decimal incomeAmount = 0m, expenseAmount = 0m;

        // 按文件顺序遍历全部行：未勾选的行也要推进同键序号，保证指纹与预览一致
        foreach (var r in parse.Rows)
        {
            var hash = NextImportHash(req.AccountId, r, occurrences);
            if (!selected.Contains(r.LineNumber)) continue;
            if (!existingHashes.Add(hash))
            {
                skippedDuplicate++;
                continue;
            }

            overridesByLine.TryGetValue(r.LineNumber, out var ov);
            var defaultCategory = string.IsNullOrWhiteSpace(r.Category)
                ? (r.Type == CompanyTransactionTypes.Income ? incomeDefault : expenseDefault)
                : NormalizeRequired(r.Category, "分类", 50);
            var category = string.IsNullOrWhiteSpace(ov?.Category)
                ? defaultCategory
                : NormalizeRequired(ov!.Category, "分类", 50);
            var requiresInvoice = ov?.RequiresInvoice ?? req.RequiresInvoice;

            db.CompanyTransactions.Add(new CompanyTransaction
            {
                BookId = book.Id,
                Type = r.Type,
                Amount = r.Amount,
                Date = r.Date,
                Category = category,
                Counterparty = r.Counterparty,
                AccountId = req.AccountId,
                ToAccountId = null,
                RequiresInvoice = requiresInvoice,
                Note = r.Note,
                ImportHash = hash,
                CreatedAt = now,
                UpdatedAt = now
            });
            imported++;
            if (r.Type == CompanyTransactionTypes.Income) incomeAmount += r.Amount;
            else expenseAmount += r.Amount;
        }

        if (imported > 0) await db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "公司记账：银行流水导入账套 {BookId} 共 {Imported} 笔（跳过重复 {Skipped} 笔）",
            book.Id, imported, skippedDuplicate);

        return new CompanyBankImportResultDto
        {
            ImportedCount = imported,
            SkippedDuplicateCount = skippedDuplicate,
            IncomeAmount = incomeAmount,
            ExpenseAmount = expenseAmount
        };
    }

    // ---------------- 辅助 ----------------

    private static byte[] DecodeImportContent(string? contentBase64)
    {
        if (string.IsNullOrWhiteSpace(contentBase64))
            throw new ArgumentException("请先选择要导入的 CSV 文件");
        var trimmed = contentBase64.Trim();
        if (trimmed.Length > (BankStatementCsvParser.MaxCsvBytes * 4 / 3) + 32)
            throw new ArgumentException($"文件过大（最多 {BankStatementCsvParser.MaxCsvBytes / 1024 / 1024} MB）");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(trimmed);
        }
        catch (FormatException)
        {
            throw new ArgumentException("文件内容不是有效的 Base64 编码");
        }
        if (bytes.Length == 0) throw new ArgumentException("CSV 文件为空");
        if (bytes.Length > BankStatementCsvParser.MaxCsvBytes)
            throw new ArgumentException($"文件过大（最多 {BankStatementCsvParser.MaxCsvBytes / 1024 / 1024} MB）");
        return bytes;
    }

    private static string NormalizeImportFileName(string? fileName)
    {
        var name = (fileName ?? "").Trim();
        if (name.Length == 0) return "bank-statement.csv";
        var slash = name.LastIndexOfAny(['/', '\\']);
        if (slash >= 0) name = name[(slash + 1)..];
        name = name.Trim();
        if (name.Length == 0) return "bank-statement.csv";
        return name.Length > 200 ? name[..200] : name;
    }

    private static async Task ValidateImportAccountAsync(
        FamilyDbContext db, Guid bookId, Guid accountId, CancellationToken ct)
    {
        if (accountId == Guid.Empty) throw new ArgumentException("请选择导入到的资金账户");
        var exists = await db.CompanyAccounts.AsNoTracking()
            .AnyAsync(a => a.BookId == bookId && a.Id == accountId, ct);
        if (!exists) throw new ArgumentException("指定的资金账户不存在");
    }

    private static async Task<HashSet<string>> LoadImportHashesAsync(
        FamilyDbContext db, Guid bookId, CancellationToken ct)
    {
        var hashes = await db.CompanyTransactions.AsNoTracking()
            .Where(t => t.BookId == bookId && t.ImportHash != null)
            .Select(t => t.ImportHash!)
            .ToListAsync(ct);
        return hashes.ToHashSet(StringComparer.Ordinal);
    }

    private static string NextImportHash(Guid accountId, BankStatementRow row, Dictionary<string, int> occurrences)
    {
        var key = BankStatementCsvParser.ImportKey(accountId, row.Date, row.Type, row.Amount, row.Counterparty, row.Note);
        var index = occurrences.GetValueOrDefault(key) + 1;
        occurrences[key] = index;
        return BankStatementCsvParser.ComputeImportHash(
            accountId, row.Date, row.Type, row.Amount, row.Counterparty, row.Note, index);
    }
}
