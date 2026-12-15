using Baihua.Contracts.CompanyAccounting;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I11：按账套自定义收入/支出分类（预置合并、校验去重、删除保留历史流水、账套隔离）。</summary>
public class CompanyAccountingCategoryTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task GetCategories_ReturnsPresetsWithIdNull_AndMergesCustomInOrder()
    {
        var initial = await Svc.GetCategoriesAsync();
        Assert.Equal(CompanyAccountingCategories.Income, initial.Income.Select(c => c.Name));
        Assert.Equal(CompanyAccountingCategories.Expense, initial.Expense.Select(c => c.Name));
        Assert.All(initial.Income, c =>
        {
            Assert.Null(c.Id);
            Assert.True(c.IsPreset);
            Assert.Equal(CompanyTransactionTypes.Income, c.Type);
            Assert.Equal(!CompanyAccountingCategories.NonVatTaxableIncome.Contains(c.Name), c.IsVatTaxable);
        });
        Assert.All(initial.Expense, c =>
        {
            Assert.Null(c.Id);
            Assert.True(c.IsPreset);
            Assert.Equal(CompanyTransactionTypes.Expense, c.Type);
            Assert.True(c.IsVatTaxable);
        });

        var income = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "  技术服务费  ", Type = CompanyTransactionTypes.Income
        });
        Assert.NotEqual(Guid.Empty, income.Id);
        Assert.Equal("技术服务费", income.Name);
        Assert.Equal(CompanyTransactionTypes.Income, income.Type);
        Assert.False(income.IsPreset);
        Assert.Equal(1, income.SortOrder);

        var expense1 = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "服务器托管", Type = CompanyTransactionTypes.Expense
        });
        var expense2 = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "外包设计", Type = CompanyTransactionTypes.Expense
        });
        Assert.Equal(1, expense1.SortOrder);
        Assert.Equal(2, expense2.SortOrder);

        var merged = await Svc.GetCategoriesAsync();
        Assert.Equal([.. CompanyAccountingCategories.Income, "技术服务费"], merged.Income.Select(c => c.Name));
        Assert.Equal([.. CompanyAccountingCategories.Expense, "服务器托管", "外包设计"], merged.Expense.Select(c => c.Name));
        var tail = merged.Expense[^2..];
        Assert.All(tail, c =>
        {
            Assert.NotNull(c.Id);
            Assert.False(c.IsPreset);
        });
    }

    [Fact]
    public async Task VatTaxable_DefaultsPresetAndPersistsCustomIncomeFlag()
    {
        var initial = await Svc.GetCategoriesAsync();
        Assert.Contains(initial.Income, c => c.Name == "利息收入" && !c.IsVatTaxable);
        Assert.Contains(initial.Income, c => c.Name == "政府补贴" && !c.IsVatTaxable);
        Assert.Contains(initial.Income, c => c.Name == "营业外收入" && !c.IsVatTaxable);
        Assert.Contains(initial.Income, c => c.Name == "主营业务收入" && c.IsVatTaxable);
        Assert.Contains(initial.Income, c => c.Name == "其他收入" && c.IsVatTaxable);

        var exempt = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "免税补助", Type = CompanyTransactionTypes.Income, IsVatTaxable = false
        });
        Assert.False(exempt.IsVatTaxable);

        // 默认（不传）按应税
        var taxable = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "技术服务费", Type = CompanyTransactionTypes.Income
        });
        Assert.True(taxable.IsVatTaxable);

        // 支出分类不参与增值税销售额口径，恒为 true
        var expense = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "特殊支出", Type = CompanyTransactionTypes.Expense, IsVatTaxable = false
        });
        Assert.True(expense.IsVatTaxable);

        var merged = await Svc.GetCategoriesAsync();
        Assert.False(Assert.Single(merged.Income, c => c.Name == "免税补助").IsVatTaxable);
        Assert.True(Assert.Single(merged.Income, c => c.Name == "技术服务费").IsVatTaxable);
        Assert.True(Assert.Single(merged.Expense, c => c.Name == "特殊支出").IsVatTaxable);
    }

    [Fact]
    public async Task CreateCategory_ValidatesNameTypeReservedAndDuplicates()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateCategoryAsync(new CompanyCategoryRequest { Name = "   ", Type = CompanyTransactionTypes.Expense }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateCategoryAsync(new CompanyCategoryRequest { Name = new string('a', 51), Type = CompanyTransactionTypes.Expense }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateCategoryAsync(new CompanyCategoryRequest { Name = "咨询费", Type = CompanyTransactionTypes.Transfer }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateCategoryAsync(new CompanyCategoryRequest { Name = "咨询费", Type = "unknown" }));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.CreateCategoryAsync(new CompanyCategoryRequest { Name = " 内部转账 ", Type = CompanyTransactionTypes.Expense }));

        // 与预置分类重名（同类型）→ 冲突
        await Assert.ThrowsAsync<CompanyConflictException>(() =>
            Svc.CreateCategoryAsync(new CompanyCategoryRequest { Name = "办公费", Type = CompanyTransactionTypes.Expense }));
        // 不同类别下的预置名不冲突（如「咨询服务」预置是支出，但收入里可以加）
        var incomeConsult = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "咨询服务", Type = CompanyTransactionTypes.Income
        });
        Assert.Equal(CompanyTransactionTypes.Income, incomeConsult.Type);

        // 自定义重名（同类型）→ 冲突；不同类型允许
        var custom = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "咨询费", Type = CompanyTransactionTypes.Expense
        });
        await Assert.ThrowsAsync<CompanyConflictException>(() =>
            Svc.CreateCategoryAsync(new CompanyCategoryRequest { Name = "咨询费", Type = CompanyTransactionTypes.Expense }));
        var customIncome = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "咨询费", Type = CompanyTransactionTypes.Income
        });
        Assert.NotEqual(custom.Id, customIncome.Id);

        var merged = await Svc.GetCategoriesAsync();
        Assert.Contains("咨询费", merged.Income.Select(c => c.Name));
        Assert.Single(merged.Expense, c => c.Name == "咨询费");
    }

    [Fact]
    public async Task DeleteCategory_RemovesCustom_ButHistoricalTransactionsKeepCategory()
    {
        var custom = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "技术服务费", Type = CompanyTransactionTypes.Expense
        });
        var tx = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 500m,
            Date = new DateTime(2026, 12, 1),
            Category = custom.Name,
            RequiresInvoice = false
        });

        var before = await Svc.GetSummaryAsync(2026, 12);
        var stat = Assert.Single(before.ExpenseCategoryStats, s => s.Category == "技术服务费");
        Assert.Equal(500m, stat.Amount);

        await Svc.DeleteCategoryAsync(custom.Id!.Value);

        var merged = await Svc.GetCategoriesAsync();
        Assert.DoesNotContain(merged.Expense, c => !c.IsPreset);

        // 历史流水与汇总保留原分类文字
        var list = await Svc.GetTransactionsAsync(2026, 12);
        var kept = Assert.Single(list, t => t.Id == tx.Id);
        Assert.Equal("技术服务费", kept.Category);
        var after = await Svc.GetSummaryAsync(2026, 12);
        Assert.Contains(after.ExpenseCategoryStats, s => s.Category == "技术服务费" && s.Amount == 500m);

        // 再次删除 / 未知 ID → 找不到
        var missing = await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.DeleteCategoryAsync(custom.Id.Value));
        Assert.Contains("分类不存在", missing.Message);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.DeleteCategoryAsync(Guid.NewGuid()));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.DeleteCategoryAsync(Guid.Empty));
    }

    [Fact]
    public async Task Categories_AreIsolatedPerBook()
    {
        var bookA = (await Svc.GetBookAsync()).Book;
        var customA = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "A 公司专用", Type = CompanyTransactionTypes.Expense
        });

        var bookB = await Svc.CreateBookAsync(new CompanyBookCreateRequest { Name = "第二家公司" });
        await Svc.ActivateBookAsync(bookB.Id);

        var inB = await Svc.GetCategoriesAsync();
        Assert.Equal(CompanyAccountingCategories.Expense, inB.Expense.Select(c => c.Name));
        Assert.All(inB.Expense, c => Assert.True(c.IsPreset));

        // 在 B 账套下不能删除 A 的自定义分类
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Svc.DeleteCategoryAsync(customA.Id!.Value));

        // 同名分类在 B 账套下可以独立添加
        var customB = await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "A 公司专用", Type = CompanyTransactionTypes.Expense
        });
        Assert.NotEqual(customA.Id, customB.Id);

        // 切回 A：只看到 A 的自定义分类
        await Svc.ActivateBookAsync(bookA.Id);
        var inA = await Svc.GetCategoriesAsync();
        var onlyA = Assert.Single(inA.Expense, c => !c.IsPreset);
        Assert.Equal(customA.Id, onlyA.Id);
        Assert.Equal("A 公司专用", onlyA.Name);

        // 删除 B 的分类不影响 A
        await Svc.DeleteCategoryAsync(customA.Id!.Value);
        Assert.DoesNotContain((await Svc.GetCategoriesAsync()).Expense, c => !c.IsPreset);

        await Svc.ActivateBookAsync(bookB.Id);
        var onlyB = Assert.Single((await Svc.GetCategoriesAsync()).Expense, c => !c.IsPreset);
        Assert.Equal(customB.Id, onlyB.Id);
    }
}
