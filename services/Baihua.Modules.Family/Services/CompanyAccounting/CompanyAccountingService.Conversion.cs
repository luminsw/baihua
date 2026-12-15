using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>公司记账：电子发票半自动转记账（匹配已有流水 / 一键生成并关联流水）。</summary>
public partial class CompanyAccountingService
{
    public async Task<List<CompanyInvoiceTransactionSuggestionDto>> GetInvoiceTransactionSuggestionsAsync(
        Guid invoiceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var invoice = await db.CompanyInvoices.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == invoiceId && i.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("发票不存在");
        if (invoice.Status != CompanyInvoiceStatuses.Valid || invoice.TransactionId.HasValue
            || invoice.TotalAmount == 0m)
            return new List<CompanyInvoiceTransactionSuggestionDto>();

        var expectedType = invoice.Direction == CompanyInvoiceDirections.Output
            ? CompanyTransactionTypes.Income
            : CompanyTransactionTypes.Expense;

        var candidates = await db.CompanyTransactions.AsNoTracking()
            .Where(t => t.BookId == book.Id && t.Type == expectedType && t.Amount == invoice.TotalAmount)
            .ToListAsync(ct);
        if (candidates.Count == 0) return new List<CompanyInvoiceTransactionSuggestionDto>();

        var linkedIds = await db.CompanyInvoices.AsNoTracking()
            .Where(i => i.BookId == book.Id && i.Status == CompanyInvoiceStatuses.Valid
                        && i.TransactionId != null && i.Direction == invoice.Direction)
            .Select(i => i.TransactionId!.Value)
            .ToListAsync(ct);
        var linkedSet = linkedIds.ToHashSet();
        candidates = candidates.Where(t => !linkedSet.Contains(t.Id)).ToList();
        if (candidates.Count == 0) return new List<CompanyInvoiceTransactionSuggestionDto>();

        var counterparty = (invoice.CounterpartyName ?? "").Trim();
        var scored = candidates.Select(t =>
        {
            var reasons = new List<string> { "金额一致" };
            var score = 60;
            var days = (int)Math.Round(Math.Abs((t.Date.Date - invoice.IssueDate.Date).TotalDays));
            if (days == 0)
            {
                score += 25;
                reasons.Add("同日");
            }
            else if (days <= 3)
            {
                score += 25;
                reasons.Add($"日期相差 {days} 天");
            }
            else if (days <= 31)
            {
                score += 15;
                reasons.Add($"日期相差 {days} 天");
            }
            else if (days <= 90)
            {
                score += 8;
                reasons.Add($"日期相差 {days} 天");
            }

            var txCounterparty = (t.Counterparty ?? "").Trim();
            if (counterparty.Length > 0 && txCounterparty.Length > 0)
            {
                if (string.Equals(counterparty, txCounterparty, StringComparison.OrdinalIgnoreCase))
                {
                    score += 25;
                    reasons.Add("对方一致");
                }
                else if (counterparty.Contains(txCounterparty, StringComparison.OrdinalIgnoreCase)
                         || txCounterparty.Contains(counterparty, StringComparison.OrdinalIgnoreCase))
                {
                    score += 15;
                    reasons.Add("对方相近");
                }
            }
            if (!string.IsNullOrWhiteSpace(t.Note)
                && t.Note.Contains(invoice.Number, StringComparison.OrdinalIgnoreCase))
            {
                score += 15;
                reasons.Add("备注含发票号码");
            }

            return (Transaction: t, Score: score, Reason: string.Join(" · ", reasons), Days: days);
        })
        .OrderByDescending(x => x.Score)
        .ThenBy(x => x.Days)
        .ThenByDescending(x => x.Transaction.Date)
        .ThenByDescending(x => x.Transaction.CreatedAt)
        .Take(10)
        .ToList();

        var dtos = await MapTransactionsAsync(db, book.Id, scored.Select(x => x.Transaction).ToList(), ct);
        var byId = dtos.ToDictionary(d => d.Id);
        return scored
            .Where(x => byId.ContainsKey(x.Transaction.Id))
            .Select(x => new CompanyInvoiceTransactionSuggestionDto
            {
                Transaction = byId[x.Transaction.Id],
                Score = x.Score,
                MatchReason = x.Reason
            })
            .ToList();
    }

    public async Task<CompanyInvoiceConvertResultDto> CreateTransactionFromInvoiceAsync(
        Guid invoiceId, CompanyInvoiceConvertRequest? req, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var invoice = await db.CompanyInvoices
            .FirstOrDefaultAsync(i => i.Id == invoiceId && i.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("发票不存在");

        if (invoice.Status != CompanyInvoiceStatuses.Valid)
            throw new ArgumentException("作废发票不能转记账");
        if (invoice.TransactionId.HasValue)
            throw new ArgumentException("该发票已关联流水，不能重复转记账");
        if (invoice.TotalAmount <= 0m)
            throw new ArgumentException("红冲或负数发票不能一键转记账，请手工录入流水");

        var type = invoice.Direction == CompanyInvoiceDirections.Output
            ? CompanyTransactionTypes.Income
            : CompanyTransactionTypes.Expense;
        var category = string.IsNullOrWhiteSpace(req?.Category)
            ? (type == CompanyTransactionTypes.Income ? "主营业务收入" : "其他支出")
            : req!.Category!.Trim();
        var counterparty = string.IsNullOrWhiteSpace(req?.Counterparty)
            ? invoice.CounterpartyName
            : req!.Counterparty!.Trim();
        var note = string.IsNullOrWhiteSpace(req?.Note)
            ? $"发票 {invoice.Number}"
            : req!.Note!.Trim();

        var normalized = ValidateTransactionRequest(new CompanyTransactionRequest
        {
            Type = type,
            Amount = invoice.TotalAmount,
            Date = req?.Date ?? invoice.IssueDate,
            Category = category,
            Counterparty = counterparty,
            AccountId = req?.AccountId,
            RequiresInvoice = true,
            Note = note
        });
        await ValidateTransactionAccountsAsync(db, book.Id, normalized, ct);

        var now = DateTime.UtcNow;
        var txEntity = new CompanyTransaction
        {
            Id = Guid.NewGuid(),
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
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.CompanyTransactions.Add(txEntity);
        await db.SaveChangesAsync(ct);
        var affected = await db.CompanyInvoices
            .Where(i => i.Id == invoiceId && i.BookId == book.Id && i.TransactionId == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(i => i.TransactionId, txEntity.Id)
                .SetProperty(i => i.UpdatedAt, now), ct);
        if (affected != 1)
        {
            await transaction.RollbackAsync(ct);
            throw new ArgumentException("该发票已关联流水，不能重复转记账");
        }
        await transaction.CommitAsync(ct);

        invoice.TransactionId = txEntity.Id;
        invoice.UpdatedAt = now;
        var invoiceDto = (await MapInvoicesAsync(db, book.Id, [invoice], ct))[0];
        var txDto = (await MapTransactionsAsync(db, book.Id, [txEntity], ct))[0];
        return new CompanyInvoiceConvertResultDto { Invoice = invoiceDto, Transaction = txDto };
    }
}
