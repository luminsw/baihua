using Baihua.Contracts.CompanyAccounting;
using Baihua.Data.Entities;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I2：账套 / 税务参数 / 资金账户的服务层行为。</summary>
public class CompanyAccountingAccountTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    // ---------------- 账套与税务参数 ----------------

    [Fact]
    public async Task GetBook_CreatesDefaultBookAndTaxSettings_Once()
    {
        var first = await Svc.GetBookAsync();
        var second = await Svc.GetBookAsync();

        Assert.Equal(first.Book.Id, second.Book.Id);
        Assert.Equal("我的公司", first.Book.Name);
        Assert.True(first.Book.IsDefault);
        Assert.Equal(CompanyTaxDefaults.VatRate, first.TaxSettings.VatRate);
        Assert.Equal(CompanyTaxDefaults.VatQuarterExempt, first.TaxSettings.VatQuarterExempt);

        using var db = _host.CreateDb();
        Assert.Single(db.CompanyBooks);
        Assert.Single(db.CompanyTaxSettings);
    }

    [Fact]
    public async Task GetBook_ConcurrentCalls_CreateSingleDefaultBook()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Svc.GetBookAsync()));

        Assert.Single(results.Select(r => r.Book.Id).Distinct());
        using var db = _host.CreateDb();
        Assert.Single(db.CompanyBooks.Where(b => b.IsDefault));
        Assert.Single(db.CompanyTaxSettings);
    }

    [Fact]
    public async Task UpdateBook_TrimsAndPersists()
    {
        await Svc.GetBookAsync();
        var updated = await Svc.UpdateBookAsync(new CompanyBookUpdateRequest
        {
            Name = "  百花工作室  ",
            CompanyName = " 上海百花科技有限公司 ",
            TaxNo = " 91310000XXXXXXXX ",
            Note = " 个体转公司 "
        });

        Assert.Equal("百花工作室", updated.Name);
        Assert.Equal("上海百花科技有限公司", updated.CompanyName);
        Assert.Equal("91310000XXXXXXXX", updated.TaxNo);
        Assert.Equal("个体转公司", updated.Note);

        var reloaded = await Svc.GetBookAsync();
        Assert.Equal(updated.Id, reloaded.Book.Id);
        Assert.Equal("上海百花科技有限公司", reloaded.Book.CompanyName);
    }

    [Fact]
    public async Task UpdateBook_EmptyName_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.UpdateBookAsync(new CompanyBookUpdateRequest { Name = "   " }));
    }

    [Fact]
    public async Task UpdateTaxSettings_ValidatesAndPersists()
    {
        await Svc.GetTaxSettingsAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateTaxSettingsAsync(ValidTaxRequest(r => r.VatRate = 1.5m)));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateTaxSettingsAsync(ValidTaxRequest(r => r.TaxpayerType = "other")));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateTaxSettingsAsync(ValidTaxRequest(r => r.IncomeTaxKind = "other")));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateTaxSettingsAsync(ValidTaxRequest(r => r.VatQuarterExempt = -1)));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateTaxSettingsAsync(ValidTaxRequest(r => r.SurtaxRate = -0.1m)));

        var saved = await Svc.UpdateTaxSettingsAsync(ValidTaxRequest(r =>
        {
            r.TaxpayerType = CompanyTaxpayerTypes.General;
            r.IncomeTaxKind = CompanyIncomeTaxKinds.Operating;
            r.VatRate = 0.03m;
            r.VatQuarterExempt = 300000m;
            r.SurtaxRate = 0.06m;
            r.SurtaxHalved = false;
            r.OwnerDeductionMonthly = 5000m;
        }));

        Assert.Equal(CompanyTaxpayerTypes.General, saved.TaxpayerType);
        Assert.Equal(CompanyIncomeTaxKinds.Operating, saved.IncomeTaxKind);
        Assert.Equal(0.03m, saved.VatRate);
        Assert.False(saved.SurtaxHalved);

        var reloaded = await Svc.GetTaxSettingsAsync();
        Assert.Equal(CompanyTaxpayerTypes.General, reloaded.TaxpayerType);
        Assert.Equal(0.06m, reloaded.SurtaxRate);
    }

    private static CompanyTaxSettingUpdateRequest ValidTaxRequest(Action<CompanyTaxSettingUpdateRequest>? mutate = null)
    {
        var req = new CompanyTaxSettingUpdateRequest();
        mutate?.Invoke(req);
        return req;
    }

    // ---------------- 资金账户 ----------------

    [Fact]
    public async Task CreateAccount_AssignsSortOrder_AndListsSorted()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户", Kind = CompanyAccountKinds.Bank });
        var alipay = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "支付宝", Kind = CompanyAccountKinds.Alipay });
        var advance = await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = "个人垫付", Kind = CompanyAccountKinds.PersonalAdvance, OpeningBalance = -500m
        });

        Assert.Equal(1, bank.SortOrder);
        Assert.Equal(2, alipay.SortOrder);
        Assert.Equal(3, advance.SortOrder);

        var list = await Svc.GetAccountsAsync();
        Assert.Equal(["对公账户", "支付宝", "个人垫付"], list.Select(a => a.Name));
        Assert.Equal(-500m, list[2].Balance);
    }

    [Fact]
    public async Task CreateAccount_RejectsBlankNameDuplicateNameAndBadKind()
    {
        await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户" });

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateAccountAsync(new CompanyAccountRequest { Name = " " }));
        await Assert.ThrowsAsync<CompanyConflictException>(() => Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户" }));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "零钱", Kind = "bitcoin" }));
    }

    [Fact]
    public async Task UpdateAccount_AllowsZeroSortOrder_AndNullKeepsExisting()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户", SortOrder = 5 });
        Assert.Equal(5, bank.SortOrder);

        var zero = await Svc.UpdateAccountAsync(bank.Id, new CompanyAccountRequest
        {
            Name = "对公账户", Kind = CompanyAccountKinds.Bank, SortOrder = 0
        });
        Assert.Equal(0, zero.SortOrder);

        var unchanged = await Svc.UpdateAccountAsync(bank.Id, new CompanyAccountRequest
        {
            Name = "对公账户", Kind = CompanyAccountKinds.Bank, OpeningBalance = 10m
        });
        Assert.Equal(0, unchanged.SortOrder);
    }

    [Fact]
    public async Task AccountOpeningBalance_RoundsToCents_OnCreateAndUpdate()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = "对公账户", OpeningBalance = 100.005m
        });
        Assert.Equal(100.01m, bank.OpeningBalance);
        Assert.Equal(100.01m, bank.Balance);

        var updated = await Svc.UpdateAccountAsync(bank.Id, new CompanyAccountRequest
        {
            Name = "对公账户", Kind = CompanyAccountKinds.Bank, OpeningBalance = -0.004m
        });
        Assert.Equal(0m, updated.OpeningBalance);
        Assert.Equal(0m, updated.Balance);
    }

    [Fact]
    public async Task AccountBalances_ReflectIncomeExpenseAndTransfer()
    {
        var book = (await Svc.GetBookAsync()).Book;
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户", OpeningBalance = 10000m });
        var advance = await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = "个人垫付", Kind = CompanyAccountKinds.PersonalAdvance, OpeningBalance = 0m
        });

        using (var db = _host.CreateDb())
        {
            db.CompanyTransactions.AddRange(
                Tx(book.Id, CompanyTransactionTypes.Income, 5000m, bank.Id, null),
                Tx(book.Id, CompanyTransactionTypes.Expense, 1200m, bank.Id, null),
                Tx(book.Id, CompanyTransactionTypes.Expense, 2000m, advance.Id, null),
                Tx(book.Id, CompanyTransactionTypes.Transfer, 2000m, bank.Id, advance.Id));
            db.SaveChanges();
        }

        var list = await Svc.GetAccountsAsync();
        var bankDto = list.Single(a => a.Id == bank.Id);
        var advanceDto = list.Single(a => a.Id == advance.Id);

        Assert.Equal(10000m + 5000m - 1200m - 2000m, bankDto.Balance); // 11800
        Assert.Equal(0m - 2000m + 2000m, advanceDto.Balance);          // 报销后不欠
    }

    [Fact]
    public async Task UpdateAccount_RecalculatesBalanceAndRejectsRenameConflict()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户", OpeningBalance = 100m });
        await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "支付宝" });

        var updated = await Svc.UpdateAccountAsync(bank.Id, new CompanyAccountRequest
        {
            Name = "基本户", Kind = CompanyAccountKinds.Bank, OpeningBalance = 300m, SortOrder = 9, Note = " 招行 "
        });
        Assert.Equal("基本户", updated.Name);
        Assert.Equal(300m, updated.Balance);
        Assert.Equal(9, updated.SortOrder);
        Assert.Equal("招行", updated.Note);

        await Assert.ThrowsAsync<CompanyConflictException>(() => Svc.UpdateAccountAsync(bank.Id, new CompanyAccountRequest
        {
            Name = "支付宝", Kind = CompanyAccountKinds.Bank, OpeningBalance = 300m
        }));

        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.UpdateAccountAsync(Guid.NewGuid(), new CompanyAccountRequest
        {
            Name = "不存在", Kind = CompanyAccountKinds.Bank
        }));
    }

    [Fact]
    public async Task DeleteAccount_RejectedWhenReferencedByTransaction_ElseDeleted()
    {
        var book = (await Svc.GetBookAsync()).Book;
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户" });
        var unused = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "现金" });

        using (var db = _host.CreateDb())
        {
            db.CompanyTransactions.Add(Tx(book.Id, CompanyTransactionTypes.Expense, 10m, bank.Id, null));
            db.SaveChanges();
        }

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.DeleteAccountAsync(bank.Id));
        await Svc.DeleteAccountAsync(unused.Id);
        Assert.DoesNotContain((await Svc.GetAccountsAsync(true)).Select(a => a.Id), id => id == unused.Id);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.DeleteAccountAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task ArchivedAccount_HiddenByDefault_ShownWhenRequested()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户" });
        await Svc.UpdateAccountAsync(bank.Id, new CompanyAccountRequest
        {
            Name = "对公账户", Kind = CompanyAccountKinds.Bank, IsArchived = true
        });

        Assert.Empty(await Svc.GetAccountsAsync());
        var all = await Svc.GetAccountsAsync(includeArchived: true);
        Assert.Single(all);
        Assert.True(all[0].IsArchived);
    }

    [Fact]
    public async Task Accounts_AreIsolatedPerBook()
    {
        var book = (await Svc.GetBookAsync()).Book;
        await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "默认账套账户" });

        using (var db = _host.CreateDb())
        {
            var otherBook = new CompanyBook { Name = "另一家公司", IsDefault = false, CompanyName = "" };
            db.CompanyBooks.Add(otherBook);
            db.CompanyAccounts.Add(new CompanyAccount { BookId = otherBook.Id, Name = "别人的账户" });
            db.SaveChanges();
        }

        var list = await Svc.GetAccountsAsync(true);
        Assert.Equal(["默认账套账户"], list.Select(a => a.Name));
        Assert.All(list, a => Assert.Equal(book.Id, a.BookId));

        // 其他账套的账户 id 对本账套服务不可见/不可改
        Guid otherAccountId;
        using (var db = _host.CreateDb())
        {
            otherAccountId = db.CompanyAccounts.Single(a => a.Name == "别人的账户").Id;
        }
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.DeleteAccountAsync(otherAccountId));
    }

    private static CompanyTransaction Tx(Guid bookId, string type, decimal amount, Guid? accountId, Guid? toAccountId) => new()
    {
        BookId = bookId,
        Type = type,
        Amount = amount,
        Date = new DateTime(2026, 12, 15),
        Category = type == CompanyTransactionTypes.Transfer ? CompanyAccountingCategories.Transfer : "其他支出",
        AccountId = accountId,
        ToAccountId = toAccountId
    };
}
