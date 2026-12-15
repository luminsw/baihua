using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

public partial class CompanyAccountingService
{
    /// <summary>当前账套可用分类：预置分类（固定顺序）+ 自定义分类（按 SortOrder、Name）。</summary>
    public async Task<CompanyCategoryListDto> GetCategoriesAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var custom = await db.CompanyCategories.AsNoTracking()
            .Where(c => c.BookId == book.Id)
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Name)
            .ToListAsync(ct);
        return BuildCategoryList(custom);
    }

    /// <summary>新增自定义分类（同账套同类型内名称唯一；预置分类与「内部转账」不可重复/占用）。</summary>
    public async Task<CompanyCategoryDto> CreateCategoryAsync(CompanyCategoryRequest req, CancellationToken ct = default)
    {
        var type = NormalizeCategoryType(req.Type);
        var name = NormalizeRequired(req.Name, "分类名称", 50);
        if (name == CompanyAccountingCategories.Transfer)
            throw new ArgumentException($"「{CompanyAccountingCategories.Transfer}」为系统保留分类");
        var presets = type == CompanyTransactionTypes.Income
            ? CompanyAccountingCategories.Income
            : CompanyAccountingCategories.Expense;
        if (presets.Contains(name))
            throw new CompanyConflictException($"分类「{name}」已存在");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        if (await db.CompanyCategories.AnyAsync(c => c.BookId == book.Id && c.Type == type && c.Name == name, ct))
            throw new CompanyConflictException($"分类「{name}」已存在");

        var maxSort = await db.CompanyCategories
            .Where(c => c.BookId == book.Id && c.Type == type)
            .Select(c => (int?)c.SortOrder)
            .MaxAsync(ct) ?? 0;

        var entity = new CompanyCategory
        {
            BookId = book.Id,
            Name = name,
            Type = type,
            IsVatTaxable = type != CompanyTransactionTypes.Income || req.IsVatTaxable,
            SortOrder = maxSort + 1,
            CreatedAt = DateTime.UtcNow
        };
        db.CompanyCategories.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // 并发下唯一索引兜底
            throw new CompanyConflictException($"分类「{name}」已存在");
        }
        return ToDto(entity);
    }

    /// <summary>删除自定义分类（仅限当前账套；历史流水保留原分类文字）。</summary>
    public async Task DeleteCategoryAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyCategories
            .FirstOrDefaultAsync(c => c.Id == id && c.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("分类不存在");
        db.CompanyCategories.Remove(entity);
        await db.SaveChangesAsync(ct);
    }

    private static string NormalizeCategoryType(string? type)
    {
        var t = (type ?? "").Trim();
        if (t is not (CompanyTransactionTypes.Income or CompanyTransactionTypes.Expense))
            throw new ArgumentException("分类类型只能是 income 或 expense");
        return t;
    }

    private static CompanyCategoryListDto BuildCategoryList(IEnumerable<CompanyCategory> custom)
    {
        var result = new CompanyCategoryListDto();
        var order = 0;
        foreach (var name in CompanyAccountingCategories.Income)
        {
            result.Income.Add(new CompanyCategoryDto
            {
                Name = name,
                Type = CompanyTransactionTypes.Income,
                IsPreset = true,
                IsVatTaxable = CompanyAccountingCategories.IsPresetIncomeVatTaxable(name),
                SortOrder = order++
            });
        }
        order = 0;
        foreach (var name in CompanyAccountingCategories.Expense)
        {
            result.Expense.Add(new CompanyCategoryDto
            {
                Name = name,
                Type = CompanyTransactionTypes.Expense,
                IsPreset = true,
                IsVatTaxable = true,
                SortOrder = order++
            });
        }
        foreach (var c in custom)
        {
            var target = c.Type == CompanyTransactionTypes.Income ? result.Income : result.Expense;
            if (target.Any(x => x.Name == c.Name)) continue;
            target.Add(ToDto(c));
        }
        return result;
    }

    private static CompanyCategoryDto ToDto(CompanyCategory c) => new()
    {
        Id = c.Id,
        Name = c.Name,
        Type = c.Type,
        IsPreset = false,
        IsVatTaxable = c.IsVatTaxable,
        SortOrder = c.SortOrder
    };
}
