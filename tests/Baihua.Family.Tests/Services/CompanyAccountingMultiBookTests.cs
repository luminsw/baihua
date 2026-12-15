using Baihua.Contracts.CompanyAccounting;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I10：多账套（列表 / 新建 / 切换默认账套）与切换后的数据隔离。</summary>
public class CompanyAccountingMultiBookTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task Books_InitializesDefaultAndCreatesNewWithValidation()
    {
        // 首次访问列表即幂等创建默认账套「我的公司」
        var initial = await Svc.GetBooksAsync();
        var defaultBook = Assert.Single(initial);
        Assert.Equal("我的公司", defaultBook.Name);
        Assert.True(defaultBook.IsDefault);

        var created = await Svc.CreateBookAsync(new CompanyBookCreateRequest
        {
            Name = "  工作室  ",
            CompanyName = "  花阁工作室  ",
            TaxNo = " 91310000TEST ",
            Note = "  第二家公司  "
        });
        Assert.NotEqual(defaultBook.Id, created.Id);
        Assert.Equal("工作室", created.Name);
        Assert.Equal("花阁工作室", created.CompanyName);
        Assert.Equal("91310000TEST", created.TaxNo);
        Assert.Equal("第二家公司", created.Note);
        Assert.False(created.IsDefault);

        // 选填字段缺省为空串（不为 null）
        var minimal = await Svc.CreateBookAsync(new CompanyBookCreateRequest { Name = "副业" });
        Assert.Equal("", minimal.CompanyName);
        Assert.Equal("", minimal.TaxNo);
        Assert.Equal("", minimal.Note);
        Assert.False(minimal.IsDefault);

        // 列表：默认账套排最前，其余按创建时间升序
        var all = await Svc.GetBooksAsync();
        Assert.Equal(["我的公司", "工作室", "副业"], all.Select(b => b.Name));
        Assert.True(all[0].IsDefault);
        Assert.Single(all, b => b.IsDefault);

        // 账套名重复 → 冲突；空名 / 超长 → 参数错误
        var dup = await Assert.ThrowsAsync<CompanyConflictException>(() =>
            Svc.CreateBookAsync(new CompanyBookCreateRequest { Name = " 工作室 " }));
        Assert.Contains("已存在", dup.Message);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateBookAsync(new CompanyBookCreateRequest { Name = "   " }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateBookAsync(new CompanyBookCreateRequest { Name = new string('a', 101) }));
    }

    [Fact]
    public async Task UpdateBook_RejectsDuplicateName_ButAllowsOwnName()
    {
        var defaultBook = (await Svc.GetBookAsync()).Book;
        await Svc.CreateBookAsync(new CompanyBookCreateRequest { Name = "第二家公司" });

        // 改成其他账套已用的名称 → 409
        var dup = await Assert.ThrowsAsync<CompanyConflictException>(() =>
            Svc.UpdateBookAsync(new CompanyBookUpdateRequest { Name = " 第二家公司 " }));
        Assert.Contains("已存在", dup.Message);
        Assert.Equal("我的公司", (await Svc.GetBookAsync()).Book.Name);

        // 改成自己当前名字、以及未被占用的新名字 → 正常
        var same = await Svc.UpdateBookAsync(new CompanyBookUpdateRequest { Name = defaultBook.Name });
        Assert.Equal(defaultBook.Name, same.Name);
        var renamed = await Svc.UpdateBookAsync(new CompanyBookUpdateRequest { Name = "改名后的公司" });
        Assert.Equal("改名后的公司", renamed.Name);
    }

    [Fact]
    public async Task ActivateBook_KeepsSingleDefaultAndReturnsBookWithTaxSettings()
    {
        var defaultBook = (await Svc.GetBookAsync()).Book;
        var second = await Svc.CreateBookAsync(new CompanyBookCreateRequest
        {
            Name = "第二家公司", CompanyName = "第二公司抬头"
        });

        var activated = await Svc.ActivateBookAsync(second.Id);
        Assert.Equal(second.Id, activated.Book.Id);
        Assert.True(activated.Book.IsDefault);
        Assert.Equal("第二公司抬头", activated.Book.CompanyName);
        Assert.Equal(CompanyTaxDefaults.VatRate, activated.TaxSettings.VatRate);
        // 新建账套的税务参数独立：启用为默认后立即有默认参数对象
        Assert.NotNull(activated.TaxSettings);

        // 数据库层面只保留一个默认账套，且切换为新账套
        var all = await Svc.GetBooksAsync();
        var onlyDefault = Assert.Single(all, b => b.IsDefault);
        Assert.Equal(second.Id, onlyDefault.Id);
        Assert.Equal(second.Id, all[0].Id);

        // GetBook 反映当前激活账套
        var current = await Svc.GetBookAsync();
        Assert.Equal(second.Id, current.Book.Id);
        Assert.Equal("第二家公司", current.Book.Name);

        // 重复激活当前账套（幂等）
        var again = await Svc.ActivateBookAsync(second.Id);
        Assert.Equal(second.Id, again.Book.Id);
        Assert.True(again.Book.IsDefault);
        Assert.Single(await Svc.GetBooksAsync(), b => b.IsDefault);

        // 切回原账套
        var back = await Svc.ActivateBookAsync(defaultBook.Id);
        Assert.Equal(defaultBook.Id, back.Book.Id);
        Assert.Equal("我的公司", back.Book.Name);
        var afterBack = await Svc.GetBooksAsync();
        Assert.Equal(defaultBook.Id, Assert.Single(afterBack, b => b.IsDefault).Id);

        // 未知账套 → KeyNotFoundException；空 Guid 同样
        var missing = await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.ActivateBookAsync(Guid.NewGuid()));
        Assert.Contains("账套不存在", missing.Message);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.ActivateBookAsync(Guid.Empty));
    }

    [Fact]
    public async Task SwitchedBook_DataAndProfileAreIsolated()
    {
        // 账套 A（默认）：建账户 + 流水 + 发票
        var bookA = (await Svc.GetBookAsync()).Book;
        var accountA = await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = "A 对公账户", Kind = CompanyAccountKinds.Bank, OpeningBalance = 100m
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 1000m, Date = new DateTime(2026, 4, 8),
            Category = "主营业务收入", AccountId = accountA.Id, RequiresInvoice = false
        });
        await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Output, Kind = CompanyInvoiceKinds.General,
            Number = "A-001", IssueDate = new DateTime(2026, 4, 8), CounterpartyName = "A 客户",
            AmountExclTax = 100m, TaxRate = 0.13m
        });
        await Svc.UpdateTaxSettingsAsync(new CompanyTaxSettingUpdateRequest
        {
            TaxpayerType = CompanyTaxpayerTypes.General,
            IncomeTaxKind = CompanyIncomeTaxKinds.Corporate,
            VatRate = 0.06m,
            VatQuarterExempt = 0m,
            SurtaxRate = 0.12m,
            SurtaxHalved = true,
            CorpSmallProfitThreshold = 3000000m,
            CorpSmallProfitRate = 0.05m,
            CorpStandardRate = 0.25m,
            OwnerDeductionMonthly = 5000m
        });

        // 新建账套 B 并切换
        var bookB = await Svc.CreateBookAsync(new CompanyBookCreateRequest
        {
            Name = "B 公司", CompanyName = "B 抬头"
        });
        await Svc.ActivateBookAsync(bookB.Id);

        // B 看不到 A 的账户 / 流水 / 发票 / 汇总
        Assert.Empty(await Svc.GetAccountsAsync(includeArchived: true));
        Assert.Empty(await Svc.GetTransactionsAsync());
        Assert.Empty(await Svc.GetInvoicesAsync());
        Assert.Equal(0m, (await Svc.GetSummaryAsync(2026, 4)).PeriodIncome);
        var pendingB = await Svc.GetPendingInvoicesAsync();
        Assert.Empty(pendingB.UninvoicedIncomes);
        Assert.Empty(pendingB.MissingExpenseInvoices);
        // B 的税务参数为默认值，不是 A 改过的
        Assert.Equal(CompanyTaxpayerTypes.SmallScale, (await Svc.GetTaxSettingsAsync()).TaxpayerType);
        Assert.Equal(0m, (await Svc.GetTaxEstimateAsync(2026, 2)).UninvoicedIncome);
        // 导出只含当前账套（B 为空）
        var exportB = await Svc.ExportTransactionsCsvAsync(2026, 2);
        var textB = System.Text.Encoding.UTF8.GetString(exportB.Bytes, 3, exportB.Bytes.Length - 3);
        Assert.DoesNotContain("主营业务收入", textB);
        var invoiceExportB = await Svc.ExportInvoicesCsvAsync(2026, 2);
        Assert.DoesNotContain("A-001", System.Text.Encoding.UTF8.GetString(
            invoiceExportB.Bytes, 3, invoiceExportB.Bytes.Length - 3));

        // B 里建自己的数据
        var accountB = await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = "B 基本户", Kind = CompanyAccountKinds.Bank
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense, Amount = 50m, Date = new DateTime(2026, 4, 9),
            Category = "办公费", AccountId = accountB.Id, RequiresInvoice = false
        });

        // 跨账套不能引用 A 的账户
        var cross = await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateTransactionAsync(new CompanyTransactionRequest
            {
                Type = CompanyTransactionTypes.Expense, Amount = 10m, Date = new DateTime(2026, 4, 10),
                Category = "办公费", AccountId = accountA.Id
            }));
        Assert.Contains("账户", cross.Message);

        // 修改 B 的资料不影响 A
        var updatedB = await Svc.UpdateBookAsync(new CompanyBookUpdateRequest
        {
            Name = "B 公司改名", CompanyName = "B 新抬头"
        });
        Assert.Equal(bookB.Id, updatedB.Id);
        Assert.Equal("B 公司改名", updatedB.Name);

        // 切回 A：A 的数据 / 资料 / 税务参数原样保留，B 不可见
        await Svc.ActivateBookAsync(bookA.Id);
        var currentA = await Svc.GetBookAsync();
        Assert.Equal("我的公司", currentA.Book.Name);
        Assert.Equal(CompanyTaxpayerTypes.General, currentA.TaxSettings.TaxpayerType);
        Assert.Equal(["A 对公账户"], (await Svc.GetAccountsAsync()).Select(a => a.Name));
        var txA = await Svc.GetTransactionsAsync();
        Assert.Single(txA);
        Assert.Equal(1000m, txA[0].Amount);
        Assert.Equal(1000m, (await Svc.GetSummaryAsync(2026, 4)).PeriodIncome);
        Assert.Single(await Svc.GetInvoicesAsync());
        Assert.Equal("A-001", (await Svc.GetInvoicesAsync())[0].Number);

        // 导出恢复为 A 的数据
        var exportA = await Svc.ExportTransactionsCsvAsync(2026, 2);
        var textA = System.Text.Encoding.UTF8.GetString(exportA.Bytes, 3, exportA.Bytes.Length - 3);
        Assert.Contains("A 对公账户", textA);
        Assert.DoesNotContain("B 基本户", textA);

        // B 的资料仍保存（切回 B 可见）
        await Svc.ActivateBookAsync(bookB.Id);
        var currentB = await Svc.GetBookAsync();
        Assert.Equal("B 公司改名", currentB.Book.Name);
        Assert.Equal("B 新抬头", currentB.Book.CompanyName);
        Assert.Equal(["B 基本户"], (await Svc.GetAccountsAsync()).Select(a => a.Name));
        var txB = await Svc.GetTransactionsAsync();
        Assert.Single(txB);
        Assert.Equal(50m, txB[0].Amount);
    }
}
