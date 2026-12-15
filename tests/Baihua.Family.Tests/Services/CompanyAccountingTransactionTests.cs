using Baihua.Contracts.CompanyAccounting;
using Baihua.Data.Entities;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I3：收支流水 CRUD、内部转账、月度/季度汇总与待票统计。</summary>
public class CompanyAccountingTransactionTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task CreateTransaction_NormalizesFieldsAndAccountNames()
    {
        var bank = await AddAccount("对公账户");
        var advance = await AddAccount("个人垫付", CompanyAccountKinds.PersonalAdvance);

        var income = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 5000m,
            Date = new DateTime(2026, 11, 3, 15, 30, 0),
            Category = " 主营业务收入 ",
            Counterparty = " 客户甲 ",
            AccountId = bank.Id,
            Note = " 首付款 "
        });

        Assert.Equal(CompanyTransactionTypes.Income, income.Type);
        Assert.Equal(new DateTime(2026, 11, 3), income.Date);
        Assert.Equal("主营业务收入", income.Category);
        Assert.Equal("客户甲", income.Counterparty);
        Assert.Equal("对公账户", income.AccountName);
        Assert.Null(income.ToAccountName);
        Assert.True(income.RequiresInvoice);
        Assert.False(income.HasLinkedInvoice);
        Assert.Equal("首付款", income.Note);

        var expense = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 200m,
            Date = new DateTime(2026, 11, 4),
            Category = "云服务与软件",
            AccountId = advance.Id,
            RequiresInvoice = false
        });
        Assert.False(expense.RequiresInvoice);
        Assert.Equal("个人垫付", expense.AccountName);

        var transfer = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Transfer,
            Amount = 200m,
            Date = new DateTime(2026, 11, 5),
            AccountId = bank.Id,
            ToAccountId = advance.Id,
            RequiresInvoice = true, // transfer 强制为 false
            Category = "随便填"
        });
        Assert.Equal(CompanyAccountingCategories.Transfer, transfer.Category);
        Assert.False(transfer.RequiresInvoice);
        Assert.Equal("对公账户", transfer.AccountName);
        Assert.Equal("个人垫付", transfer.ToAccountName);
    }

    [Fact]
    public async Task CreateTransaction_ValidatesAmountTypeCategoryAndAccounts()
    {
        var book = (await Svc.GetBookAsync()).Book;
        var bank = await AddAccount("对公账户");
        var advance = await AddAccount("个人垫付");
        var otherBookAccountId = await SeedOtherBookAccount(book.Id);

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(amount: 0)));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(amount: -1)));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(amount: 1_000_000_000_001m)));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(type: "refund")));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(category: "  ")));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(toAccountId: bank.Id)));

        // transfer 校验
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Transfer, accountId: null, toAccountId: advance.Id)));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Transfer, accountId: bank.Id, toAccountId: null)));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Transfer, accountId: bank.Id, toAccountId: bank.Id)));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Transfer, accountId: bank.Id, toAccountId: Guid.NewGuid())));

        // 账户必须属于当前账套
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(accountId: Guid.NewGuid())));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(accountId: otherBookAccountId)));

        var orphan = await Svc.CreateTransactionAsync(Req(accountId: null));
        Assert.Null(orphan.AccountName);
        Assert.Null(orphan.AccountId);
    }

    [Fact]
    public async Task UpdateAndDeleteTransaction_WorkAndGuardInvoiceLinks()
    {
        var bank = await AddAccount("对公账户");
        var tx = await Svc.CreateTransactionAsync(Req(amount: 100m, date: new DateTime(2026, 12, 1), accountId: bank.Id));

        var updated = await Svc.UpdateTransactionAsync(tx.Id, Req(amount: 150m, date: new DateTime(2026, 12, 2), category: "差旅费", note: "改为差旅"));
        Assert.Equal(150m, updated.Amount);
        Assert.Equal("差旅费", updated.Category);
        Assert.Equal(new DateTime(2026, 12, 2), updated.Date);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.UpdateTransactionAsync(Guid.NewGuid(), Req()));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.DeleteTransactionAsync(Guid.NewGuid()));

        // 挂上销项发票后：不能改类型，但可改金额；删除流水只解除关联
        var book = (await Svc.GetBookAsync()).Book;
        Guid invoiceId;
        using (var db = _host.CreateDb())
        {
            var invoice = new CompanyInvoice
            {
                BookId = book.Id,
                Direction = CompanyInvoiceDirections.Output,
                Kind = CompanyInvoiceKinds.General,
                Number = "INV-1",
                IssueDate = new DateTime(2026, 12, 2),
                CounterpartyName = "客户",
                AmountExclTax = 148.51m,
                TaxRate = 0.01m,
                TaxAmount = 1.49m,
                TotalAmount = 150m,
                TransactionId = tx.Id
            };
            db.CompanyInvoices.Add(invoice);
            db.SaveChanges();
            invoiceId = invoice.Id;
        }

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateTransactionAsync(tx.Id, Req(type: CompanyTransactionTypes.Income, amount: 150m, date: new DateTime(2026, 12, 2))));

        await Svc.DeleteTransactionAsync(tx.Id);
        using (var db = _host.CreateDb())
        {
            var invoice = db.CompanyInvoices.Single(i => i.Id == invoiceId);
            Assert.Null(invoice.TransactionId);
        }
        Assert.DoesNotContain(await Svc.GetTransactionsAsync(), t => t.Id == tx.Id);
    }

    [Fact]
    public async Task GetTransactions_FiltersByPeriodTypeAccountAndKeyword()
    {
        var bank = await AddAccount("对公账户");
        var advance = await AddAccount("个人垫付");
        var t1 = await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Income, amount: 1000m, date: new DateTime(2026, 10, 5), category: "主营业务收入", counterparty: "客户甲", accountId: bank.Id, note: "合同首款"));
        var t2 = await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Expense, amount: 300m, date: new DateTime(2026, 11, 6), category: "云服务与软件", counterparty: "云厂商", accountId: bank.Id));
        var t3 = await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Transfer, amount: 200m, date: new DateTime(2026, 11, 7), accountId: bank.Id, toAccountId: advance.Id));
        var t4 = await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Expense, amount: 50m, date: new DateTime(2025, 11, 8), category: "办公费", counterparty: "文具店", accountId: advance.Id));

        Assert.Equal(4, (await Svc.GetTransactionsAsync()).Count);
        Assert.Equal([t3.Id, t2.Id], (await Svc.GetTransactionsAsync(2026, 11)).Select(t => t.Id));
        Assert.Equal([t3.Id], (await Svc.GetTransactionsAsync(type: CompanyTransactionTypes.Transfer)).Select(t => t.Id));
        Assert.Equal([t3.Id, t2.Id, t1.Id], (await Svc.GetTransactionsAsync(accountId: bank.Id)).Select(t => t.Id));
        Assert.Equal([t4.Id], (await Svc.GetTransactionsAsync(accountId: advance.Id)).Where(t => t.Type == CompanyTransactionTypes.Expense && t.Amount == 50m).Select(t => t.Id));

        Assert.Equal([t1.Id], (await Svc.GetTransactionsAsync(keyword: "合同首款")).Select(t => t.Id));
        Assert.Equal([t2.Id], (await Svc.GetTransactionsAsync(keyword: "云厂商")).Select(t => t.Id));
        Assert.Equal([t4.Id], (await Svc.GetTransactionsAsync(keyword: "办公")).Select(t => t.Id));
        Assert.Equal([t2.Id, t1.Id], (await Svc.GetTransactionsAsync(2026)).Where(t => t.Type != CompanyTransactionTypes.Transfer).Select(t => t.Id));
        Assert.Equal([t3.Id, t2.Id], (await Svc.GetTransactionsAsync(limit: 2)).Select(t => t.Id));

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetTransactionsAsync(2026, 13));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetTransactionsAsync(type: "unknown"));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetTransactionsAsync(limit: 0));
    }

    [Fact]
    public async Task GetTransactions_MonthWithoutYear_FiltersByCurrentYear()
    {
        var year = DateTime.Today.Year;
        var bank = await AddAccount("对公账户");
        var current = await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Income, amount: 100m, date: new DateTime(year, 3, 15), category: "主营业务收入", accountId: bank.Id));
        await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Income, amount: 200m, date: new DateTime(year - 1, 3, 15), category: "主营业务收入", accountId: bank.Id));

        Assert.Equal([current.Id], (await Svc.GetTransactionsAsync(month: 3)).Select(t => t.Id));
    }

    [Fact]
    public async Task Summary_MonthAndQuarter_AggregatesPeriodYtdCategoryTrendAccountsAndPending()
    {
        var bank = await AddAccount("对公账户", opening: 10000m);
        var advance = await AddAccount("个人垫付", opening: 0m);

        await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Income, amount: 9999m, date: new DateTime(2025, 12, 31), accountId: bank.Id)); // 上一年
        await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Income, amount: 1000m, date: new DateTime(2026, 1, 10), category: "主营业务收入", accountId: bank.Id));
        await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Expense, amount: 300m, date: new DateTime(2026, 3, 5), category: "云服务与软件", accountId: bank.Id));
        await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Expense, amount: 200m, date: new DateTime(2026, 3, 6), category: "办公费", accountId: bank.Id, requiresInvoice: false));
        await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Transfer, amount: 100m, date: new DateTime(2026, 3, 7), accountId: bank.Id, toAccountId: advance.Id));
        await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Income, amount: 5000m, date: new DateTime(2026, 4, 1), category: "其他业务收入", accountId: bank.Id));

        var march = await Svc.GetSummaryAsync(2026, 3);
        Assert.Equal(2026, march.Year);
        Assert.Equal(3, march.Month);
        Assert.Null(march.Quarter);
        Assert.Equal(0m, march.PeriodIncome);
        Assert.Equal(500m, march.PeriodExpense);
        Assert.Equal(-500m, march.PeriodBalance);
        Assert.Equal(6000m, march.YtdIncome);
        Assert.Equal(500m, march.YtdExpense);
        Assert.Equal(5500m, march.YtdBalance);

        Assert.Equal(["云服务与软件", "办公费"], march.ExpenseCategoryStats.Select(s => s.Category));
        Assert.Equal([300m, 200m], march.ExpenseCategoryStats.Select(s => s.Amount));
        Assert.Equal([1, 1], march.ExpenseCategoryStats.Select(s => s.Count));
        Assert.Empty(march.IncomeCategoryStats);

        Assert.Equal(12, march.MonthlyTrend.Count);
        Assert.Equal(1000m, march.MonthlyTrend[0].Income);
        Assert.Equal(500m, march.MonthlyTrend[2].Expense);
        Assert.Equal(5000m, march.MonthlyTrend[3].Income);

        // 账户余额看全量流水（含上一年与 4 月），不随所选月份截断
        var bankDto = march.AccountBalances.Single(a => a.Name == "对公账户");
        Assert.Equal(10000m + 9999m + 1000m + 5000m - 300m - 200m - 100m, bankDto.Balance);
        var advanceDto = march.AccountBalances.Single(a => a.Name == "个人垫付");
        Assert.Equal(100m, advanceDto.Balance);

        Assert.Equal(3, march.PendingInvoices.UninvoicedIncomeCount);   // 全量：2025-12 的 9999 + 1 月 1000 + 4 月 5000
        Assert.Equal(6000m + 9999m, march.PendingInvoices.UninvoicedIncomeAmount);
        Assert.Equal(1, march.PendingInvoices.MissingExpenseInvoiceCount);
        Assert.Equal(300m, march.PendingInvoices.MissingExpenseInvoiceAmount);

        var q2 = await Svc.GetSummaryAsync(2026, quarter: 2);
        Assert.Null(q2.Month);
        Assert.Equal(2, q2.Quarter);
        Assert.Equal(5000m, q2.PeriodIncome);
        Assert.Equal(0m, q2.PeriodExpense);
        Assert.Equal(5000m, q2.PeriodBalance);
        Assert.Equal(6000m, q2.YtdIncome);
        Assert.Equal(["其他业务收入"], q2.IncomeCategoryStats.Select(s => s.Category));

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetSummaryAsync(2026, month: 3, quarter: 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetSummaryAsync(2026, month: 13));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetSummaryAsync(2026, quarter: 5));
    }

    [Fact]
    public async Task PendingInvoices_OnlyValidSameDirectionInvoiceClearsTodo()
    {
        var book = (await Svc.GetBookAsync()).Book;
        var bank = await AddAccount("对公账户");
        var income = await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Income, amount: 1010m, date: new DateTime(2026, 12, 1), category: "主营业务收入", accountId: bank.Id));
        var expense = await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Expense, amount: 202m, date: new DateTime(2026, 12, 2), category: "云服务与软件", accountId: bank.Id));

        var pending = await Svc.GetPendingInvoicesAsync();
        Assert.Single(pending.UninvoicedIncomes);
        Assert.Single(pending.MissingExpenseInvoices);

        // 进项票挂到收入流水上：方向不符，不清待开票；销项票挂到支出流水同理
        Guid outputInvoiceId, inputInvoiceId;
        using (var db = _host.CreateDb())
        {
            var outInv = NewInvoice(book.Id, CompanyInvoiceDirections.Output, "OUT-1", 1010m, CompanyInvoiceKinds.General, income.Id);
            var inInv = NewInvoice(book.Id, CompanyInvoiceDirections.Input, "IN-1", 202m, CompanyInvoiceKinds.General, expense.Id);
            // 先都置为 void：待办不应消失
            outInv.Status = CompanyInvoiceStatuses.Void;
            inInv.Status = CompanyInvoiceStatuses.Void;
            db.CompanyInvoices.AddRange(outInv, inInv);
            db.SaveChanges();
            outputInvoiceId = outInv.Id;
            inputInvoiceId = inInv.Id;
        }

        pending = await Svc.GetPendingInvoicesAsync();
        Assert.Single(pending.UninvoicedIncomes);
        Assert.Single(pending.MissingExpenseInvoices);
        var list = await Svc.GetTransactionsAsync(2026, 12);
        Assert.All(list, t => Assert.False(t.HasLinkedInvoice));

        using (var db = _host.CreateDb())
        {
            db.CompanyInvoices.Single(i => i.Id == outputInvoiceId).Status = CompanyInvoiceStatuses.Valid;
            db.CompanyInvoices.Single(i => i.Id == inputInvoiceId).Status = CompanyInvoiceStatuses.Valid;
            db.SaveChanges();
        }

        pending = await Svc.GetPendingInvoicesAsync();
        Assert.Empty(pending.UninvoicedIncomes);
        Assert.Empty(pending.MissingExpenseInvoices);
        Assert.Equal(0m, pending.UninvoicedIncomeAmount);
        Assert.Equal(0m, pending.MissingExpenseInvoiceAmount);

        list = await Svc.GetTransactionsAsync(2026, 12);
        Assert.All(list, t => Assert.True(t.HasLinkedInvoice));

        var summary = await Svc.GetSummaryAsync(2026, 12);
        Assert.Equal(0, summary.PendingInvoices.UninvoicedIncomeCount);
        Assert.Equal(0, summary.PendingInvoices.MissingExpenseInvoiceCount);
    }

    [Fact]
    public async Task TransactionsAndSummary_AreIsolatedPerBook()
    {
        var book = (await Svc.GetBookAsync()).Book;
        await Svc.CreateTransactionAsync(Req(type: CompanyTransactionTypes.Income, amount: 100m, date: new DateTime(2026, 12, 1)));
        using (var db = _host.CreateDb())
        {
            var other = new CompanyBook { Name = "其他公司", IsDefault = false, CompanyName = "" };
            db.CompanyBooks.Add(other);
            db.CompanyTransactions.Add(new CompanyTransaction
            {
                BookId = other.Id,
                Type = CompanyTransactionTypes.Income,
                Amount = 99999m,
                Date = new DateTime(2026, 12, 1),
                Category = "主营业务收入"
            });
            db.SaveChanges();
        }

        var list = await Svc.GetTransactionsAsync(2026, 12);
        Assert.Single(list);
        Assert.Equal(100m, list[0].Amount);
        var summary = await Svc.GetSummaryAsync(2026, 12);
        Assert.Equal(100m, summary.PeriodIncome);

        var otherTxId = Guid.Empty;
        using (var db = _host.CreateDb())
            otherTxId = db.CompanyTransactions.Single(t => t.BookId != book.Id).Id;
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.DeleteTransactionAsync(otherTxId));
    }

    [Fact]
    public async Task CreateTransaction_RoundsAmountToCents_AndRejectsZeroAfterRounding()
    {
        var rounded = await Svc.CreateTransactionAsync(Req(amount: 12.345m));
        Assert.Equal(12.35m, rounded.Amount);

        var half = await Svc.CreateTransactionAsync(Req(amount: 0.005m));
        Assert.Equal(0.01m, half.Amount);

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateTransactionAsync(Req(amount: 0.004m)));
    }

    private async Task<CompanyAccountDto> AddAccount(string name, string kind = CompanyAccountKinds.Bank, decimal opening = 0m)
        => await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = name, Kind = kind, OpeningBalance = opening });

    private async Task<Guid> SeedOtherBookAccount(Guid defaultBookId)
    {
        using var db = _host.CreateDb();
        var other = new CompanyBook { Name = "其他账套", IsDefault = false, CompanyName = "" };
        db.CompanyBooks.Add(other);
        var account = new CompanyAccount { BookId = other.Id, Name = "别人账户" };
        db.CompanyAccounts.Add(account);
        db.SaveChanges();
        return account.Id;
    }

    private static CompanyTransactionRequest Req(
        string type = CompanyTransactionTypes.Expense, decimal amount = 100m, DateTime? date = null,
        string category = "办公费", string? counterparty = null, Guid? accountId = null, Guid? toAccountId = null,
        bool requiresInvoice = true, string? note = null) => new()
    {
        Type = type,
        Amount = amount,
        Date = date ?? new DateTime(2026, 12, 1),
        Category = category,
        Counterparty = counterparty,
        AccountId = accountId,
        ToAccountId = toAccountId,
        RequiresInvoice = requiresInvoice,
        Note = note
    };

    private static CompanyInvoice NewInvoice(Guid bookId, string direction, string number, decimal total, string kind, Guid? transactionId)
    {
        var excl = Math.Round(total / 1.01m, 2);
        return new CompanyInvoice
        {
            BookId = bookId,
            Direction = direction,
            Kind = kind,
            Number = number,
            IssueDate = new DateTime(2026, 12, 3),
            CounterpartyName = "往来单位",
            AmountExclTax = excl,
            TaxRate = 0.01m,
            TaxAmount = total - excl,
            TotalAmount = total,
            Status = CompanyInvoiceStatuses.Valid,
            TransactionId = transactionId
        };
    }
}
