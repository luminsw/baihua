using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>公司记账：发票 CRUD、金额补齐与校验、唯一号、作废/红冲、关联流水。</summary>
public partial class CompanyAccountingService
{
    // ---------------- 发票查询 ----------------

    public async Task<List<CompanyInvoiceDto>> GetInvoicesAsync(
        int? year = null, int? quarter = null, string? direction = null, string? status = null,
        string? keyword = null, CancellationToken ct = default)
    {
        if (quarter.HasValue && (quarter < 1 || quarter > 4))
            throw new ArgumentException("季度必须在 1 到 4 之间");
        if (year.HasValue && (year < 2000 || year > 2100))
            throw new ArgumentException("年份超出合理范围");

        DateTime? start = null;
        DateTime? end = null;
        if (year.HasValue)
        {
            if (quarter.HasValue)
            {
                start = new DateTime(year.Value, (quarter.Value - 1) * 3 + 1, 1);
                end = start.Value.AddMonths(3);
            }
            else
            {
                start = new DateTime(year.Value, 1, 1);
                end = start.Value.AddYears(1);
            }
        }
        else if (quarter.HasValue)
        {
            var y = DateTime.Now.Year;
            start = new DateTime(y, (quarter.Value - 1) * 3 + 1, 1);
            end = start.Value.AddMonths(3);
        }

        string? directionFilter = null;
        if (!string.IsNullOrWhiteSpace(direction))
        {
            var d = direction.Trim().ToLowerInvariant();
            if (d is not (CompanyInvoiceDirections.Output or CompanyInvoiceDirections.Input))
                throw new ArgumentException("发票方向只能是 output / input");
            directionFilter = d;
        }

        string? statusFilter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            var s = status.Trim().ToLowerInvariant();
            if (s is not (CompanyInvoiceStatuses.Valid or CompanyInvoiceStatuses.Void))
                throw new ArgumentException("发票状态只能是 valid / void");
            statusFilter = s;
        }

        var keywordFilter = NormalizeOptional(keyword, "关键字", 100);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var query = db.CompanyInvoices.AsNoTracking().Where(i => i.BookId == book.Id);
        if (start.HasValue)
        {
            var from = start.Value;
            var to = end!.Value;
            query = query.Where(i => i.IssueDate >= from && i.IssueDate < to);
        }
        if (directionFilter != null) query = query.Where(i => i.Direction == directionFilter);
        if (statusFilter != null) query = query.Where(i => i.Status == statusFilter);
        if (keywordFilter != null)
        {
            query = query.Where(i =>
                i.Number.Contains(keywordFilter) ||
                i.CounterpartyName.Contains(keywordFilter) ||
                (i.ItemName != null && i.ItemName.Contains(keywordFilter)) ||
                (i.Note != null && i.Note.Contains(keywordFilter)));
        }

        var rows = await query
            .OrderByDescending(i => i.IssueDate).ThenByDescending(i => i.CreatedAt)
            .ToListAsync(ct);
        return await MapInvoicesAsync(db, book.Id, rows, ct);
    }

    public async Task<CompanyInvoiceDto> GetInvoiceAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyInvoices.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == id && i.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("发票不存在");
        return (await MapInvoicesAsync(db, book.Id, [entity], ct))[0];
    }

    // ---------------- 发票增删改 ----------------

    public async Task<CompanyInvoiceDto> CreateInvoiceAsync(CompanyInvoiceRequest req, CancellationToken ct = default)
    {
        var normalized = ValidateInvoiceRequest(req);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        await EnsureInvoiceNumberUniqueAsync(db, book.Id, normalized.Direction, normalized.Number, excludeId: null, ct);
        await ValidateInvoiceTransactionLinkAsync(db, book.Id, normalized.Direction, normalized.TransactionId, ct);

        var now = DateTime.UtcNow;
        var entity = new CompanyInvoice
        {
            BookId = book.Id,
            Direction = normalized.Direction,
            Kind = normalized.Kind,
            Number = normalized.Number,
            InvoiceCode = normalized.InvoiceCode,
            IssueDate = normalized.IssueDate,
            CounterpartyName = normalized.CounterpartyName,
            CounterpartyTaxNo = normalized.CounterpartyTaxNo,
            ItemName = normalized.ItemName,
            AmountExclTax = normalized.AmountExclTax,
            TaxRate = normalized.TaxRate,
            TaxAmount = normalized.TaxAmount,
            TotalAmount = normalized.TotalAmount,
            Deductible = normalized.Deductible,
            Status = normalized.Status,
            TransactionId = normalized.TransactionId,
            Note = normalized.Note,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.CompanyInvoices.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            throw new CompanyConflictException($"发票号码已存在：{normalized.Number}");
        }

        var dtos = await MapInvoicesAsync(db, book.Id, [entity], ct);
        return dtos[0];
    }

    public async Task<CompanyInvoiceDto> UpdateInvoiceAsync(Guid id, CompanyInvoiceRequest req, CancellationToken ct = default)
    {
        var normalized = ValidateInvoiceRequest(req);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyInvoices.FirstOrDefaultAsync(i => i.Id == id && i.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("发票不存在");
        await EnsureInvoiceNumberUniqueAsync(db, book.Id, normalized.Direction, normalized.Number, excludeId: id, ct);
        await ValidateInvoiceTransactionLinkAsync(db, book.Id, normalized.Direction, normalized.TransactionId, ct);

        entity.Direction = normalized.Direction;
        entity.Kind = normalized.Kind;
        entity.Number = normalized.Number;
        entity.InvoiceCode = normalized.InvoiceCode;
        entity.IssueDate = normalized.IssueDate;
        entity.CounterpartyName = normalized.CounterpartyName;
        entity.CounterpartyTaxNo = normalized.CounterpartyTaxNo;
        entity.ItemName = normalized.ItemName;
        entity.AmountExclTax = normalized.AmountExclTax;
        entity.TaxRate = normalized.TaxRate;
        entity.TaxAmount = normalized.TaxAmount;
        entity.TotalAmount = normalized.TotalAmount;
        entity.Deductible = normalized.Deductible;
        entity.Status = normalized.Status;
        entity.TransactionId = normalized.TransactionId;
        entity.Note = normalized.Note;
        entity.UpdatedAt = DateTime.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            throw new CompanyConflictException($"发票号码已存在：{normalized.Number}");
        }

        var dtos = await MapInvoicesAsync(db, book.Id, [entity], ct);
        return dtos[0];
    }

    public async Task DeleteInvoiceAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyInvoices.FirstOrDefaultAsync(i => i.Id == id && i.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("发票不存在");

        if (entity.TransactionId.HasValue)
            throw new ArgumentException("该发票已关联流水，不能删除；如不再使用请改为作废");

        var storedName = entity.AttachmentStoredName;
        db.CompanyInvoices.Remove(entity);
        await db.SaveChangesAsync(ct);
        DeleteAttachmentFile(book.Id, storedName);
    }

    // ---------------- 校验与映射 ----------------

    private sealed record NormalizedInvoice(
        string Direction, string Kind, string Number, string? InvoiceCode, DateTime IssueDate,
        string CounterpartyName, string? CounterpartyTaxNo, string? ItemName,
        decimal AmountExclTax, decimal TaxRate, decimal TaxAmount, decimal TotalAmount,
        bool Deductible, string Status, Guid? TransactionId, string? Note);

    private static NormalizedInvoice ValidateInvoiceRequest(CompanyInvoiceRequest req)
    {
        var direction = NormalizeInvoiceDirection(req.Direction);
        var kind = NormalizeInvoiceKind(req.Kind);
        var status = NormalizeInvoiceStatus(req.Status);
        var number = NormalizeRequired(req.Number, "发票号码", 40);
        var invoiceCode = NormalizeOptional(req.InvoiceCode, "发票代码", 40);
        var issueDate = (req.IssueDate ?? DateTime.Today).Date;
        if (issueDate.Year < 2000 || issueDate.Year > 2100)
            throw new ArgumentException("开票日期超出合理范围");
        var counterpartyName = NormalizeRequired(req.CounterpartyName, "对方名称", 100);
        var counterpartyTaxNo = NormalizeOptional(req.CounterpartyTaxNo, "对方税号", 40);
        var itemName = NormalizeOptional(req.ItemName, "项目名称", 100);
        var note = NormalizeOptional(req.Note, "备注", 500);

        if (req.TaxRate < 0m || req.TaxRate > 1m)
            throw new ArgumentException("税率必须在 0 到 1 之间（小数形式，如 0.13 表示 13%）");
        var (excl, tax, total) = ResolveInvoiceAmounts(req);

        return new NormalizedInvoice(
            direction, kind, number, invoiceCode, issueDate, counterpartyName, counterpartyTaxNo,
            itemName, excl, req.TaxRate, tax, total, req.Deductible, status, req.TransactionId, note);
    }

    /// <summary>
    /// 金额三项联动：至少填一项，填一项按税率补齐其余，填两项推第三项，
    /// 三项都填时校验 |不含税 + 税额 − 价税合计| ≤ 0.01；红冲允许全负数（同号校验）。
    /// </summary>
    private static (decimal Excl, decimal Tax, decimal Total) ResolveInvoiceAmounts(CompanyInvoiceRequest req)
    {
        var hasExcl = req.AmountExclTax.HasValue;
        var hasTax = req.TaxAmount.HasValue;
        var hasTotal = req.TotalAmount.HasValue;
        if (!hasExcl && !hasTax && !hasTotal)
            throw new ArgumentException("不含税金额、税额、价税合计至少填写一项");

        decimal? excl = hasExcl ? RoundMoney(req.AmountExclTax!.Value) : null;
        decimal? tax = hasTax ? RoundMoney(req.TaxAmount!.Value) : null;
        decimal? total = hasTotal ? RoundMoney(req.TotalAmount!.Value) : null;

        var provided = new[] { excl ?? 0m, tax ?? 0m, total ?? 0m }.Where(v => v != 0).ToList();
        if (provided.Any(v => v > 0) && provided.Any(v => v < 0))
            throw new ArgumentException("发票金额符号必须一致（红冲请将金额全部填为负数）");

        var rate = req.TaxRate;
        if (excl.HasValue && tax.HasValue && total.HasValue)
        {
            if (Math.Abs(excl.Value + tax.Value - total.Value) > 0.01m)
                throw new ArgumentException("不含税金额 + 税额 与价税合计不一致（允许 ±0.01 误差）");
        }
        else if (excl.HasValue && tax.HasValue)
        {
            total = excl.Value + tax.Value;
        }
        else if (excl.HasValue && total.HasValue)
        {
            tax = total.Value - excl.Value;
        }
        else if (tax.HasValue && total.HasValue)
        {
            excl = total.Value - tax.Value;
        }
        else if (excl.HasValue)
        {
            tax = RoundMoney(excl.Value * rate);
            total = excl.Value + tax.Value;
        }
        else if (total.HasValue)
        {
            excl = rate == 0m ? total.Value : RoundMoney(total.Value / (1m + rate));
            tax = total.Value - excl.Value;
        }
        else
        {
            if (rate == 0m)
                throw new ArgumentException("税率为 0 时税额恒为 0，请填写不含税金额或价税合计");
            excl = RoundMoney(tax!.Value / rate);
            total = excl.Value + tax.Value;
        }

        var e = excl!.Value;
        var t = tax!.Value;
        var tt = total!.Value;
        if ((e > 0 && t < 0) || (e < 0 && t > 0) || (e > 0 && tt < 0) || (e < 0 && tt > 0))
            throw new ArgumentException("发票金额符号必须一致（红冲请将金额全部填为负数）");
        if (e == 0m && (t != 0m || tt != 0m))
            throw new ArgumentException("不含税金额为 0 时税额与价税合计也必须为 0");
        if (tt == 0m)
            throw new ArgumentException("发票金额不能为 0");

        RequireAmountRange(e, "不含税金额", allowNegative: true);
        RequireAmountRange(t, "税额", allowNegative: true);
        RequireAmountRange(tt, "价税合计", allowNegative: true);
        return (e, t, tt);
    }

    private static string NormalizeInvoiceDirection(string? direction)
    {
        var d = (direction ?? "").Trim().ToLowerInvariant();
        if (d.Length == 0) return CompanyInvoiceDirections.Output;
        if (d is not (CompanyInvoiceDirections.Output or CompanyInvoiceDirections.Input))
            throw new ArgumentException("发票方向只能是 output / input");
        return d;
    }

    private static string NormalizeInvoiceKind(string? kind)
    {
        var k = (kind ?? "").Trim().ToLowerInvariant();
        if (k.Length == 0) return CompanyInvoiceKinds.General;
        if (k is not (CompanyInvoiceKinds.Special or CompanyInvoiceKinds.General or CompanyInvoiceKinds.Other))
            throw new ArgumentException("票种只能是 special / general / other");
        return k;
    }

    private static string NormalizeInvoiceStatus(string? status)
    {
        var s = (status ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return CompanyInvoiceStatuses.Valid;
        if (s is not (CompanyInvoiceStatuses.Valid or CompanyInvoiceStatuses.Void))
            throw new ArgumentException("发票状态只能是 valid / void");
        return s;
    }

    private static async Task EnsureInvoiceNumberUniqueAsync(
        FamilyDbContext db, Guid bookId, string direction, string number, Guid? excludeId, CancellationToken ct)
    {
        var duplicate = await db.CompanyInvoices.AsNoTracking().AnyAsync(i =>
            i.BookId == bookId && i.Direction == direction && i.Number == number &&
            (excludeId == null || i.Id != excludeId.Value), ct);
        if (duplicate) throw new CompanyConflictException($"发票号码已存在：{number}");
    }

    private static async Task ValidateInvoiceTransactionLinkAsync(
        FamilyDbContext db, Guid bookId, string direction, Guid? transactionId, CancellationToken ct)
    {
        if (!transactionId.HasValue) return;
        var txId = transactionId.Value;
        var tx = await db.CompanyTransactions.AsNoTracking()
            .Where(t => t.Id == txId && t.BookId == bookId)
            .Select(t => new { t.Id, t.Type })
            .FirstOrDefaultAsync(ct);
        if (tx == null) throw new ArgumentException("关联流水不存在");

        var expectedType = direction == CompanyInvoiceDirections.Output
            ? CompanyTransactionTypes.Income
            : CompanyTransactionTypes.Expense;
        if (tx.Type != expectedType)
        {
            throw new ArgumentException(direction == CompanyInvoiceDirections.Output
                ? "销项发票只能关联收入流水"
                : "进项发票只能关联支出流水");
        }
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
        => ex.InnerException?.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<List<CompanyInvoiceDto>> MapInvoicesAsync(
        FamilyDbContext db, Guid bookId, List<CompanyInvoice> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return new List<CompanyInvoiceDto>();

        var txIds = rows.Where(i => i.TransactionId.HasValue)
            .Select(i => i.TransactionId!.Value).Distinct().ToList();
        var info = new Dictionary<Guid, string>();
        if (txIds.Count > 0)
        {
            var txns = await db.CompanyTransactions.AsNoTracking()
                .Where(t => t.BookId == bookId && txIds.Contains(t.Id))
                .Select(t => new { t.Id, t.Date, t.Category, t.Counterparty })
                .ToListAsync(ct);
            foreach (var t in txns)
            {
                var text = $"{t.Date:yyyy-MM-dd} · {t.Category}";
                if (!string.IsNullOrWhiteSpace(t.Counterparty)) text += $" · {t.Counterparty}";
                info[t.Id] = text;
            }
        }

        return rows.Select(i => ToDto(i,
            i.TransactionId is Guid tid && info.TryGetValue(tid, out var text) ? text : null)).ToList();
    }

    private static CompanyInvoiceDto ToDto(CompanyInvoice i, string? transactionInfo) => new()
    {
        Id = i.Id,
        BookId = i.BookId,
        Direction = i.Direction,
        Kind = i.Kind,
        Number = i.Number,
        InvoiceCode = i.InvoiceCode,
        IssueDate = i.IssueDate,
        CounterpartyName = i.CounterpartyName,
        CounterpartyTaxNo = i.CounterpartyTaxNo,
        ItemName = i.ItemName,
        AmountExclTax = i.AmountExclTax,
        TaxRate = i.TaxRate,
        TaxAmount = i.TaxAmount,
        TotalAmount = i.TotalAmount,
        Deductible = i.Deductible,
        Status = i.Status,
        TransactionId = i.TransactionId,
        TransactionInfo = transactionInfo,
        Note = i.Note,
        AttachmentFileName = i.AttachmentFileName,
        AttachmentContentType = i.AttachmentContentType,
        AttachmentSizeBytes = i.AttachmentSizeBytes,
        AttachmentSha256 = i.AttachmentSha256,
        AttachmentUploadedAt = i.AttachmentUploadedAt,
        CreatedAt = i.CreatedAt,
        UpdatedAt = i.UpdatedAt
    };
}
