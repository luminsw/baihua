using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>公司记账：收支流水 CRUD、月度/季度汇总、待票统计。</summary>
public partial class CompanyAccountingService
{
    // ---------------- 流水查询 ----------------

    public async Task<List<CompanyTransactionDto>> GetTransactionsAsync(
        int? year = null, int? month = null, string? type = null,
        Guid? accountId = null, string? keyword = null, int? limit = null, CancellationToken ct = default)
    {
        if (month.HasValue && (month < 1 || month > 12))
            throw new ArgumentException("月份必须在 1 到 12 之间");
        if (limit.HasValue && limit.Value <= 0)
            throw new ArgumentException("limit 必须大于 0");
        // 只指定月份时按当年处理，避免月份筛选被静默忽略（与 GetSummaryAsync 口径一致）
        if (month.HasValue && !year.HasValue) year = DateTime.Today.Year;
        if (year.HasValue && (year < 2000 || year > 2100))
            throw new ArgumentException("年份超出合理范围");

        var typeFilter = string.IsNullOrWhiteSpace(type) ? null : ValidateTransactionType(type);
        var keywordFilter = NormalizeOptional(keyword, "关键字", 100);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);

        var query = db.CompanyTransactions.AsNoTracking().Where(t => t.BookId == book.Id);
        if (year.HasValue)
        {
            if (month.HasValue)
            {
                var start = new DateTime(year.Value, month.Value, 1);
                var end = start.AddMonths(1);
                query = query.Where(t => t.Date >= start && t.Date < end);
            }
            else
            {
                var start = new DateTime(year.Value, 1, 1);
                var end = start.AddYears(1);
                query = query.Where(t => t.Date >= start && t.Date < end);
            }
        }
        if (typeFilter != null) query = query.Where(t => t.Type == typeFilter);
        if (accountId.HasValue)
        {
            var aid = accountId.Value;
            query = query.Where(t => t.AccountId == aid || t.ToAccountId == aid);
        }
        if (keywordFilter != null)
        {
            query = query.Where(t =>
                t.Category.Contains(keywordFilter) ||
                (t.Counterparty != null && t.Counterparty.Contains(keywordFilter)) ||
                (t.Note != null && t.Note.Contains(keywordFilter)));
        }

        IQueryable<CompanyTransaction> ordered = query
            .OrderByDescending(t => t.Date).ThenByDescending(t => t.CreatedAt);
        if (limit.HasValue) ordered = ordered.Take(limit.Value);
        var rows = await ordered.ToListAsync(ct);
        return await MapTransactionsAsync(db, book.Id, rows, ct);
    }

    // ---------------- 流水增删改 ----------------

    public async Task<CompanyTransactionDto> CreateTransactionAsync(CompanyTransactionRequest req, CancellationToken ct = default)
    {
        var normalized = ValidateTransactionRequest(req);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        await ValidateTransactionAccountsAsync(db, book.Id, normalized, ct);

        var now = DateTime.UtcNow;
        var entity = new CompanyTransaction
        {
            BookId = book.Id,
            Type = normalized.Type,
            Amount = normalized.Amount,
            Date = normalized.Date,
            Category = normalized.Category,
            Counterparty = normalized.Counterparty,
            AccountId = normalized.AccountId,
            ToAccountId = normalized.ToAccountId,
            RequiresInvoice = normalized.RequiresInvoice,
            Note = normalized.Note,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.CompanyTransactions.Add(entity);
        await db.SaveChangesAsync(ct);
        var dtos = await MapTransactionsAsync(db, book.Id, [entity], ct);
        return dtos[0];
    }

    public async Task<CompanyTransactionDto> UpdateTransactionAsync(Guid id, CompanyTransactionRequest req, CancellationToken ct = default)
    {
        var normalized = ValidateTransactionRequest(req);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyTransactions.FirstOrDefaultAsync(t => t.Id == id && t.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("流水不存在");

        if (normalized.Type != entity.Type)
        {
            var hasInvoices = await db.CompanyInvoices.AnyAsync(i => i.BookId == book.Id && i.TransactionId == id, ct);
            if (hasInvoices)
                throw new ArgumentException("该流水已关联发票，不能修改收支类型；请先解除发票关联");
        }
        await ValidateTransactionAccountsAsync(db, book.Id, normalized, ct);

        entity.Type = normalized.Type;
        entity.Amount = normalized.Amount;
        entity.Date = normalized.Date;
        entity.Category = normalized.Category;
        entity.Counterparty = normalized.Counterparty;
        entity.AccountId = normalized.AccountId;
        entity.ToAccountId = normalized.ToAccountId;
        entity.RequiresInvoice = normalized.RequiresInvoice;
        entity.Note = normalized.Note;
        entity.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var dtos = await MapTransactionsAsync(db, book.Id, [entity], ct);
        return dtos[0];
    }

    public async Task DeleteTransactionAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyTransactions.FirstOrDefaultAsync(t => t.Id == id && t.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("流水不存在");

        // 发票不随流水删除，只解除关联（随后续核对重新挂接）
        var linked = await db.CompanyInvoices
            .Where(i => i.BookId == book.Id && i.TransactionId == id)
            .ToListAsync(ct);
        foreach (var invoice in linked)
        {
            invoice.TransactionId = null;
            invoice.UpdatedAt = DateTime.UtcNow;
        }

        db.CompanyTransactions.Remove(entity);
        await db.SaveChangesAsync(ct);
    }

    // ---------------- 汇总 ----------------

    public async Task<CompanySummaryDto> GetSummaryAsync(
        int? year = null, int? month = null, int? quarter = null, CancellationToken ct = default)
    {
        if (month.HasValue && quarter.HasValue)
            throw new ArgumentException("month 和 quarter 不能同时指定");
        if (month.HasValue && (month < 1 || month > 12))
            throw new ArgumentException("月份必须在 1 到 12 之间");
        if (quarter.HasValue && (quarter < 1 || quarter > 4))
            throw new ArgumentException("季度必须在 1 到 4 之间");

        var now = DateTime.Now;
        var y = year ?? now.Year;
        if (y < 2000 || y > 2100) throw new ArgumentException("年份超出合理范围");

        int? effectiveMonth;
        int? effectiveQuarter;
        DateTime periodStart;
        DateTime periodEnd;
        if (quarter.HasValue)
        {
            effectiveMonth = null;
            effectiveQuarter = quarter.Value;
            var startMonth = (quarter.Value - 1) * 3 + 1;
            periodStart = new DateTime(y, startMonth, 1);
            periodEnd = periodStart.AddMonths(3);
        }
        else
        {
            var m = month ?? now.Month;
            effectiveMonth = m;
            effectiveQuarter = null;
            periodStart = new DateTime(y, m, 1);
            periodEnd = periodStart.AddMonths(1);
        }

        var yearStart = new DateTime(y, 1, 1);
        var yearEnd = yearStart.AddYears(1);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);

        var yearTx = await db.CompanyTransactions.AsNoTracking()
            .Where(t => t.BookId == book.Id && t.Date >= yearStart && t.Date < yearEnd)
            .ToListAsync(ct);
        var periodTx = yearTx.Where(t => t.Date >= periodStart && t.Date < periodEnd).ToList();

        var summary = new CompanySummaryDto
        {
            Year = y,
            Month = effectiveMonth,
            Quarter = effectiveQuarter,
            PeriodIncome = periodTx.Where(t => t.Type == CompanyTransactionTypes.Income).Sum(t => t.Amount),
            PeriodExpense = periodTx.Where(t => t.Type == CompanyTransactionTypes.Expense).Sum(t => t.Amount),
            YtdIncome = yearTx.Where(t => t.Type == CompanyTransactionTypes.Income).Sum(t => t.Amount),
            YtdExpense = yearTx.Where(t => t.Type == CompanyTransactionTypes.Expense).Sum(t => t.Amount)
        };
        summary.PeriodBalance = summary.PeriodIncome - summary.PeriodExpense;
        summary.YtdBalance = summary.YtdIncome - summary.YtdExpense;

        summary.ExpenseCategoryStats = BuildCategoryStats(periodTx, CompanyTransactionTypes.Expense);
        summary.IncomeCategoryStats = BuildCategoryStats(periodTx, CompanyTransactionTypes.Income);
        summary.MonthlyTrend = BuildMonthlyTrend(y, yearTx);

        // 账户余额看全量流水（不受所选年月限制）
        var accounts = await db.CompanyAccounts.AsNoTracking()
            .Where(a => a.BookId == book.Id && !a.IsArchived)
            .OrderBy(a => a.SortOrder).ThenBy(a => a.CreatedAt).ThenBy(a => a.Name)
            .ToListAsync(ct);
        var deltas = await ComputeBalanceDeltasAsync(db, book.Id, accounts.Select(a => a.Id), ct);
        summary.AccountBalances = accounts
            .Select(a => ToDto(a, a.OpeningBalance + deltas.GetValueOrDefault(a.Id)))
            .ToList();

        // 待票统计（不限于所选期间）
        var pending = await ComputePendingInvoicesAsync(db, book.Id, ct);
        summary.PendingInvoices = new CompanyPendingInvoiceSummary
        {
            UninvoicedIncomeCount = pending.UninvoicedIncomes.Count,
            UninvoicedIncomeAmount = pending.UninvoicedIncomeAmount,
            MissingExpenseInvoiceCount = pending.MissingExpenseInvoices.Count,
            MissingExpenseInvoiceAmount = pending.MissingExpenseInvoiceAmount
        };

        return summary;
    }

    private static List<CompanyCategoryStat> BuildCategoryStats(List<CompanyTransaction> rows, string type)
        => rows.Where(t => t.Type == type)
            .GroupBy(t => t.Category)
            .Select(g => new CompanyCategoryStat
            {
                Category = g.Key,
                Amount = g.Sum(t => t.Amount),
                Count = g.Count()
            })
            .OrderByDescending(s => s.Amount).ThenBy(s => s.Category)
            .ToList();

    private static List<CompanyMonthlyPoint> BuildMonthlyTrend(int year, List<CompanyTransaction> yearTx)
    {
        var points = Enumerable.Range(1, 12)
            .Select(m => new CompanyMonthlyPoint { Month = m })
            .ToList();
        foreach (var t in yearTx)
        {
            if (t.Date.Year != year || t.Date.Month is < 1 or > 12) continue;
            if (t.Type == CompanyTransactionTypes.Income)
                points[t.Date.Month - 1].Income += t.Amount;
            else if (t.Type == CompanyTransactionTypes.Expense)
                points[t.Date.Month - 1].Expense += t.Amount;
        }
        foreach (var p in points) p.Balance = p.Income - p.Expense;
        return points;
    }

    // ---------------- 待票清单 ----------------

    /// <summary>待开票收入 / 缺成本票支出：需票流水里没有挂上「有效且同方向」发票的那些。</summary>
    public async Task<CompanyPendingInvoicesDto> GetPendingInvoicesAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        return await ComputePendingInvoicesAsync(db, book.Id, ct);
    }

    private async Task<CompanyPendingInvoicesDto> ComputePendingInvoicesAsync(FamilyDbContext db, Guid bookId, CancellationToken ct)
    {
        var candidates = await db.CompanyTransactions.AsNoTracking()
            .Where(t => t.BookId == bookId && t.RequiresInvoice &&
                        (t.Type == CompanyTransactionTypes.Income || t.Type == CompanyTransactionTypes.Expense))
            .OrderByDescending(t => t.Date).ThenByDescending(t => t.CreatedAt)
            .ToListAsync(ct);

        var linked = await db.CompanyInvoices.AsNoTracking()
            .Where(i => i.BookId == bookId && i.Status == CompanyInvoiceStatuses.Valid && i.TransactionId != null)
            .Select(i => new { i.TransactionId, i.Direction })
            .ToListAsync(ct);
        var outputLinked = linked
            .Where(x => x.Direction == CompanyInvoiceDirections.Output)
            .Select(x => x.TransactionId!.Value).ToHashSet();
        var inputLinked = linked
            .Where(x => x.Direction == CompanyInvoiceDirections.Input)
            .Select(x => x.TransactionId!.Value).ToHashSet();

        var uninvoiced = candidates
            .Where(t => t.Type == CompanyTransactionTypes.Income && !outputLinked.Contains(t.Id)).ToList();
        var missing = candidates
            .Where(t => t.Type == CompanyTransactionTypes.Expense && !inputLinked.Contains(t.Id)).ToList();

        var uninvoicedDtos = await MapTransactionsAsync(db, bookId, uninvoiced, ct);
        var missingDtos = await MapTransactionsAsync(db, bookId, missing, ct);

        return new CompanyPendingInvoicesDto
        {
            UninvoicedIncomes = uninvoicedDtos,
            MissingExpenseInvoices = missingDtos,
            UninvoicedIncomeAmount = uninvoiced.Sum(t => t.Amount),
            MissingExpenseInvoiceAmount = missing.Sum(t => t.Amount)
        };
    }

    // ---------------- 校验与映射 ----------------

    private sealed record NormalizedTransaction(
        string Type, decimal Amount, DateTime Date, string Category, string? Counterparty,
        Guid? AccountId, Guid? ToAccountId, bool RequiresInvoice, string? Note);

    private static NormalizedTransaction ValidateTransactionRequest(CompanyTransactionRequest req)
    {
        var type = ValidateTransactionType(req.Type);
        // 金额统一到分，避免存 3 位小数导致界面/导出显示与余额/汇总不一致
        var amount = RoundMoney(req.Amount);
        RequireAmountRange(amount, "金额");
        var date = (req.Date ?? DateTime.Today).Date;
        if (date.Year < 2000 || date.Year > 2100) throw new ArgumentException("日期超出合理范围");

        var counterparty = NormalizeOptional(req.Counterparty, "对方单位", 100);
        var note = NormalizeOptional(req.Note, "备注", 500);

        string category;
        Guid? accountId;
        Guid? toAccountId;
        bool requiresInvoice;
        if (type == CompanyTransactionTypes.Transfer)
        {
            category = CompanyAccountingCategories.Transfer;
            if (req.AccountId is null) throw new ArgumentException("内部转账必须指定转出账户");
            if (req.ToAccountId is null) throw new ArgumentException("内部转账必须指定转入账户");
            if (req.AccountId == req.ToAccountId) throw new ArgumentException("转出和转入账户不能相同");
            accountId = req.AccountId;
            toAccountId = req.ToAccountId;
            requiresInvoice = false;
        }
        else
        {
            category = NormalizeRequired(req.Category, "分类", 50);
            if (req.ToAccountId is not null) throw new ArgumentException("只有内部转账才能指定转入账户");
            accountId = req.AccountId;
            toAccountId = null;
            requiresInvoice = req.RequiresInvoice;
        }

        return new NormalizedTransaction(type, amount, date, category, counterparty, accountId, toAccountId, requiresInvoice, note);
    }

    private static string ValidateTransactionType(string? type)
    {
        var t = (type ?? "").Trim().ToLowerInvariant();
        if (t is not (CompanyTransactionTypes.Income or CompanyTransactionTypes.Expense or CompanyTransactionTypes.Transfer))
            throw new ArgumentException("流水类型只能是 income / expense / transfer");
        return t;
    }

    private static async Task ValidateTransactionAccountsAsync(
        FamilyDbContext db, Guid bookId, NormalizedTransaction tx, CancellationToken ct)
    {
        var ids = new[] { tx.AccountId, tx.ToAccountId }
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
        if (ids.Count == 0) return;
        var existing = await db.CompanyAccounts.AsNoTracking()
            .Where(a => a.BookId == bookId && ids.Contains(a.Id))
            .Select(a => a.Id)
            .ToListAsync(ct);
        if (existing.Count != ids.Count)
            throw new ArgumentException("指定的资金账户不存在");
    }

    private async Task<List<CompanyTransactionDto>> MapTransactionsAsync(
        FamilyDbContext db, Guid bookId, List<CompanyTransaction> txns, CancellationToken ct)
    {
        if (txns.Count == 0) return new List<CompanyTransactionDto>();

        var accountIds = txns
            .SelectMany(t => new[] { t.AccountId, t.ToAccountId })
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
        var accountNames = accountIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.CompanyAccounts.AsNoTracking()
                .Where(a => a.BookId == bookId && accountIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        var txIds = txns.Select(t => t.Id).ToHashSet();
        var validLinked = await db.CompanyInvoices.AsNoTracking()
            .Where(i => i.BookId == bookId && i.Status == CompanyInvoiceStatuses.Valid && i.TransactionId != null)
            .Select(i => new { i.TransactionId, i.Direction })
            .ToListAsync(ct);
        var outputLinked = validLinked
            .Where(x => x.Direction == CompanyInvoiceDirections.Output && txIds.Contains(x.TransactionId!.Value))
            .Select(x => x.TransactionId!.Value).ToHashSet();
        var inputLinked = validLinked
            .Where(x => x.Direction == CompanyInvoiceDirections.Input && txIds.Contains(x.TransactionId!.Value))
            .Select(x => x.TransactionId!.Value).ToHashSet();

        return txns.Select(t =>
        {
            var hasLinked = t.Type == CompanyTransactionTypes.Income
                ? outputLinked.Contains(t.Id)
                : t.Type == CompanyTransactionTypes.Expense && inputLinked.Contains(t.Id);
            return ToDto(t, accountNames, hasLinked);
        }).ToList();
    }

    private static CompanyTransactionDto ToDto(
        CompanyTransaction t, IReadOnlyDictionary<Guid, string> accountNames, bool hasLinkedInvoice) => new()
    {
        Id = t.Id,
        BookId = t.BookId,
        Type = t.Type,
        Amount = t.Amount,
        Date = t.Date,
        Category = t.Category,
        Counterparty = t.Counterparty,
        AccountId = t.AccountId,
        ToAccountId = t.ToAccountId,
        AccountName = t.AccountId is Guid a && accountNames.TryGetValue(a, out var an) ? an : null,
        ToAccountName = t.ToAccountId is Guid to && accountNames.TryGetValue(to, out var tn) ? tn : null,
        RequiresInvoice = t.RequiresInvoice,
        HasLinkedInvoice = hasLinkedInvoice,
        Note = t.Note,
        CreatedAt = t.CreatedAt,
        UpdatedAt = t.UpdatedAt
    };
}
