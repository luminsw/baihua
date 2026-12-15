using Baihua.Contracts.CompanyAccounting;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I13：发票匹配已有流水建议 + 一键生成并关联流水（半自动，仅用户确认后调用）。</summary>
public class CompanyAccountingInvoiceConversionTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    private static CompanyInvoiceRequest InvoiceReq(string number = "CONV-1", string direction = CompanyInvoiceDirections.Output,
        decimal total = 113m, string counterparty = "客户甲", DateTime? date = null) => new()
    {
        Direction = direction,
        Kind = CompanyInvoiceKinds.General,
        Number = number,
        IssueDate = date ?? new DateTime(2026, 4, 5),
        CounterpartyName = counterparty,
        AmountExclTax = total == 0m ? 0m : null,
        TotalAmount = total,
        TaxRate = 0.13m
    };

    [Fact]
    public async Task AutoConvert_OutputInvoice_CreatesIncomeWithDefaults()
    {
        var invoice = await Svc.CreateInvoiceAsync(InvoiceReq("C-1", total: 113m));

        var result = await Svc.CreateTransactionFromInvoiceAsync(invoice.Id, null);

        Assert.Equal(invoice.Id, result.Invoice.Id);
        Assert.Equal(result.Transaction.Id, result.Invoice.TransactionId);
        Assert.NotNull(result.Invoice.TransactionInfo);
        Assert.Contains("主营业务收入", result.Invoice.TransactionInfo!);
        Assert.Equal(CompanyTransactionTypes.Income, result.Transaction.Type);
        Assert.Equal(113m, result.Transaction.Amount);
        Assert.Equal(new DateTime(2026, 4, 5), result.Transaction.Date);
        Assert.Equal("主营业务收入", result.Transaction.Category);
        Assert.Equal("客户甲", result.Transaction.Counterparty);
        Assert.Equal("发票 C-1", result.Transaction.Note);
        Assert.True(result.Transaction.RequiresInvoice);
        Assert.Null(result.Transaction.AccountId);
        Assert.True(result.Transaction.HasLinkedInvoice);

        var transactions = await Svc.GetTransactionsAsync();
        Assert.Single(transactions);
        Assert.Equal(result.Transaction.Id, transactions[0].Id);
        Assert.True(transactions[0].HasLinkedInvoice);

        var duplicate = await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateTransactionFromInvoiceAsync(invoice.Id, null));
        Assert.Contains("已关联流水", duplicate.Message);
    }

    [Fact]
    public async Task AutoConvert_ConcurrentRequests_CreateExactlyOneTransaction()
    {
        var invoice = await Svc.CreateInvoiceAsync(InvoiceReq("C-CONC-1", total: 113m));

        async Task<(CompanyInvoiceConvertResultDto? Result, Exception? Error)> AttemptAsync()
        {
            try
            {
                return (await Svc.CreateTransactionFromInvoiceAsync(invoice.Id, null), null);
            }
            catch (Exception ex)
            {
                return (null, ex);
            }
        }

        var attempts = await Task.WhenAll(AttemptAsync(), AttemptAsync());
        var winner = Assert.Single(attempts, a => a.Result != null).Result!;
        var loser = Assert.Single(attempts, a => a.Error != null).Error!;
        Assert.IsType<ArgumentException>(loser);
        Assert.Contains("已关联流水", loser.Message);

        var transactions = await Svc.GetTransactionsAsync();
        var only = Assert.Single(transactions);
        Assert.Equal(winner.Transaction.Id, only.Id);
        Assert.True(only.HasLinkedInvoice);

        var stored = await Svc.GetInvoiceAsync(invoice.Id);
        Assert.Equal(winner.Transaction.Id, stored.TransactionId);
        Assert.NotNull(stored.TransactionInfo);
    }

    [Fact]
    public async Task AutoConvert_ConflictAtLinkStep_RollsBackInsertedTransaction()
    {
        var invoice = await Svc.CreateInvoiceAsync(InvoiceReq("C-ROLLBACK-1", total: 113m));

        await using (var db = _host.CreateDb())
        {
            await db.Database.ExecuteSqlRawAsync(
                """
                CREATE TRIGGER trg_test_link_conflict BEFORE INSERT ON CompanyTransactions
                BEGIN
                    UPDATE CompanyInvoices SET TransactionId = '00000000-0000-0000-0000-000000000001';
                END;
                """);
        }

        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateTransactionFromInvoiceAsync(invoice.Id, null));
        Assert.Contains("已关联流水", error.Message);

        Assert.Empty(await Svc.GetTransactionsAsync());
        var stored = await Svc.GetInvoiceAsync(invoice.Id);
        Assert.Null(stored.TransactionId);
        Assert.Null(stored.TransactionInfo);
    }

    [Fact]
    public async Task AutoConvert_InputInvoiceWithOverrides_UsesExpenseDefaultsAndOverrides()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = "对公账户", Kind = CompanyAccountKinds.Bank
        });

        var inputInvoice = await Svc.CreateInvoiceAsync(InvoiceReq("C-2", CompanyInvoiceDirections.Input, 106m, "供应商乙"));
        var defaultResult = await Svc.CreateTransactionFromInvoiceAsync(inputInvoice.Id, null);
        Assert.Equal(CompanyTransactionTypes.Expense, defaultResult.Transaction.Type);
        Assert.Equal("其他支出", defaultResult.Transaction.Category);
        Assert.Equal("供应商乙", defaultResult.Transaction.Counterparty);
        Assert.Equal("发票 C-2", defaultResult.Transaction.Note);
        Assert.Equal(106m, defaultResult.Transaction.Amount);

        var inputInvoice2 = await Svc.CreateInvoiceAsync(InvoiceReq("C-3", CompanyInvoiceDirections.Input, 50m, "供应商丙"));
        var overridden = await Svc.CreateTransactionFromInvoiceAsync(inputInvoice2.Id, new CompanyInvoiceConvertRequest
        {
            Date = new DateTime(2026, 4, 10),
            Category = "云服务与软件",
            AccountId = bank.Id,
            Counterparty = "覆盖对方",
            Note = "自定义备注"
        });
        Assert.Equal(new DateTime(2026, 4, 10), overridden.Transaction.Date);
        Assert.Equal("云服务与软件", overridden.Transaction.Category);
        Assert.Equal(bank.Id, overridden.Transaction.AccountId);
        Assert.Equal("对公账户", overridden.Transaction.AccountName);
        Assert.Equal("覆盖对方", overridden.Transaction.Counterparty);
        Assert.Equal("自定义备注", overridden.Transaction.Note);
        Assert.Equal(inputInvoice2.Id, overridden.Invoice.Id);
        Assert.Equal(overridden.Transaction.Id, overridden.Invoice.TransactionId);
    }

    [Fact]
    public async Task AutoConvert_RejectsVoidRedNegativeAndInvalidInputs()
    {
        var voidInvoice = await Svc.CreateInvoiceAsync(InvoiceReq("C-4"));
        var voidReq = InvoiceReq("C-4");
        voidReq.Status = CompanyInvoiceStatuses.Void;
        await Svc.UpdateInvoiceAsync(voidInvoice.Id, voidReq);
        var voidError = await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateTransactionFromInvoiceAsync(voidInvoice.Id, null));
        Assert.Contains("作废发票", voidError.Message);

        var red = await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            Kind = CompanyInvoiceKinds.General,
            Number = "C-RED",
            IssueDate = new DateTime(2026, 4, 6),
            CounterpartyName = "客户甲",
            AmountExclTax = -100m,
            TaxRate = 0.13m
        });
        Assert.True(red.TotalAmount < 0);
        var redError = await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateTransactionFromInvoiceAsync(red.Id, null));
        Assert.Contains("红冲或负数发票", redError.Message);

        var invoice = await Svc.CreateInvoiceAsync(InvoiceReq("C-5"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateTransactionFromInvoiceAsync(invoice.Id, new CompanyInvoiceConvertRequest
            {
                AccountId = Guid.NewGuid()
            }));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            Svc.CreateTransactionFromInvoiceAsync(Guid.NewGuid(), null));
    }

    [Fact]
    public async Task Suggestions_RanksMatchesAndExcludesWrongTypeAmountOrLinkedTransactions()
    {
        var invoice = await Svc.CreateInvoiceAsync(InvoiceReq("C-6", total: 113m, date: new DateTime(2026, 4, 5)));

        var exact = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 113m, Date = new DateTime(2026, 4, 5),
            Category = "主营业务收入", Counterparty = "客户甲", Note = "发票 C-6"
        });
        var near = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 113m, Date = new DateTime(2026, 4, 6),
            Category = "主营业务收入", Counterparty = "不一样的公司"
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense, Amount = 113m, Date = new DateTime(2026, 4, 5),
            Category = "办公费"
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 112m, Date = new DateTime(2026, 4, 5),
            Category = "主营业务收入"
        });
        var linked = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 113m, Date = new DateTime(2026, 4, 5),
            Category = "主营业务收入", Counterparty = "客户甲"
        });
        await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            Kind = CompanyInvoiceKinds.General,
            Number = "C-6-LINKED",
            IssueDate = new DateTime(2026, 4, 5),
            CounterpartyName = "客户甲",
            AmountExclTax = 100m,
            TaxRate = 0.13m,
            TransactionId = linked.Id
        });

        var suggestions = await Svc.GetInvoiceTransactionSuggestionsAsync(invoice.Id);
        Assert.Equal(2, suggestions.Count);
        Assert.Equal(exact.Id, suggestions[0].Transaction.Id);
        Assert.Equal(125, suggestions[0].Score); // 60 金额 + 25 同日 + 25 对方 + 15 备注含票号
        Assert.Contains("金额一致", suggestions[0].MatchReason);
        Assert.Contains("同日", suggestions[0].MatchReason);
        Assert.Contains("对方一致", suggestions[0].MatchReason);
        Assert.Contains("备注含发票号码", suggestions[0].MatchReason);
        Assert.Equal(near.Id, suggestions[1].Transaction.Id);
        Assert.Equal(85, suggestions[1].Score); // 60 金额 + 25 日期相差 1 天
        Assert.Contains("日期相差 1 天", suggestions[1].MatchReason);
        Assert.DoesNotContain(suggestions, s => s.Transaction.Id == linked.Id);

        // 已关联发票不再给建议；作废发票也不给建议
        var linkedReq = InvoiceReq("C-6", total: 113m);
        linkedReq.TransactionId = exact.Id;
        await Svc.UpdateInvoiceAsync(invoice.Id, linkedReq);
        Assert.Empty(await Svc.GetInvoiceTransactionSuggestionsAsync(invoice.Id));

        var voidInvoice = await Svc.CreateInvoiceAsync(InvoiceReq("C-7", total: 50m, date: new DateTime(2026, 4, 5)));
        var voidReq2 = InvoiceReq("C-7", total: 50m);
        voidReq2.Status = CompanyInvoiceStatuses.Void;
        await Svc.UpdateInvoiceAsync(voidInvoice.Id, voidReq2);
        Assert.Empty(await Svc.GetInvoiceTransactionSuggestionsAsync(voidInvoice.Id));

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            Svc.GetInvoiceTransactionSuggestionsAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task LinkExistingTransaction_ViaInvoiceUpdate_ClearsSuggestionsAndLinks()
    {
        var invoice = await Svc.CreateInvoiceAsync(InvoiceReq("C-8", total: 113m, date: new DateTime(2026, 4, 5)));
        var tx = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 113m, Date = new DateTime(2026, 4, 5),
            Category = "主营业务收入", Counterparty = "客户甲"
        });
        var suggestions = await Svc.GetInvoiceTransactionSuggestionsAsync(invoice.Id);
        Assert.Single(suggestions);
        Assert.Equal(tx.Id, suggestions[0].Transaction.Id);

        var linkReq = InvoiceReq("C-8", total: 113m, date: new DateTime(2026, 4, 5));
        linkReq.TransactionId = suggestions[0].Transaction.Id;
        var linked = await Svc.UpdateInvoiceAsync(invoice.Id, linkReq);
        Assert.Equal(tx.Id, linked.TransactionId);
        Assert.NotNull(linked.TransactionInfo);
        Assert.Contains("主营业务收入", linked.TransactionInfo!);
        Assert.Empty(await Svc.GetInvoiceTransactionSuggestionsAsync(invoice.Id));

        var transactions = await Svc.GetTransactionsAsync();
        Assert.Single(transactions);
        Assert.True(transactions[0].HasLinkedInvoice);
    }
}
