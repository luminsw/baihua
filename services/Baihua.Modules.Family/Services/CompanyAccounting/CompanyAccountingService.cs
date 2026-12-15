using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>公司记账冲突（如发票号重复），控制器映射为 409。</summary>
public sealed class CompanyConflictException(string message) : Exception(message);

/// <summary>
/// 一人公司记账服务：账套 / 税务参数 / 资金账户 / 流水 / 发票 / 汇总 / 税务估算。
/// 持久化到 SQLite（FamilyDbContext 的 Company* 表），与家庭记账的 JSON 文件完全独立；
/// 所有读写按账套（BookId）隔离，IsDefault 标记当前激活账套（多账套切换即改默认标记）。
/// </summary>
public partial class CompanyAccountingService
{
    private readonly IDbContextFactory<FamilyDbContext> _dbFactory;
    private readonly ILogger<CompanyAccountingService> _logger;
    private readonly string _attachmentRoot;
    private readonly SemaphoreSlim _bookInitLock = new(1, 1);

    public CompanyAccountingService(
        IDbContextFactory<FamilyDbContext> dbFactory,
        ILogger<CompanyAccountingService> logger)
        : this(dbFactory, logger, CompanyAccountingStorage.AttachmentsRoot)
    {
    }

    internal CompanyAccountingService(
        IDbContextFactory<FamilyDbContext> dbFactory,
        ILogger<CompanyAccountingService> logger,
        string attachmentRoot)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _attachmentRoot = attachmentRoot;
    }

    // ---------------- 账套与税务参数 ----------------

    public async Task<CompanyBookResponse> GetBookAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var tax = await EnsureTaxSettingAsync(db, book.Id, ct);
        return new CompanyBookResponse { Book = ToDto(book), TaxSettings = ToDto(tax) };
    }

    public async Task<CompanyBookDto> UpdateBookAsync(CompanyBookUpdateRequest req, CancellationToken ct = default)
    {
        var name = NormalizeRequired(req.Name, "账套名", 100);
        var companyName = NormalizeOptional(req.CompanyName, "公司抬头", 100) ?? "";
        var taxNo = NormalizeOptional(req.TaxNo, "税号", 40) ?? "";
        var note = NormalizeOptional(req.Note, "备注", 500) ?? "";

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);

        // 与 CreateBookAsync 共用同一把锁 + 同名检查：账套名唯一，重名返回 409。
        await _bookInitLock.WaitAsync(ct);
        try
        {
            if (await db.CompanyBooks.AnyAsync(b => b.Name == name && b.Id != book.Id, ct))
                throw new CompanyConflictException($"账套名已存在：{name}");

            book.Name = name;
            book.CompanyName = companyName;
            book.TaxNo = taxNo;
            book.Note = note;
            book.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _bookInitLock.Release();
        }
        return ToDto(book);
    }

    /// <summary>账套列表：默认（当前激活）账套排最前，其余按创建时间升序。</summary>
    public async Task<List<CompanyBookDto>> GetBooksAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EnsureDefaultBookAsync(db, ct);
        var books = await db.CompanyBooks.AsNoTracking()
            .OrderByDescending(b => b.IsDefault)
            .ThenBy(b => b.CreatedAt)
            .ThenBy(b => b.Name)
            .ToListAsync(ct);
        return books.Select(ToDto).ToList();
    }

    /// <summary>新建账套（不自动切换；名称不可与现有账套重复）。</summary>
    public async Task<CompanyBookDto> CreateBookAsync(CompanyBookCreateRequest req, CancellationToken ct = default)
    {
        var name = NormalizeRequired(req.Name, "账套名", 100);
        var companyName = NormalizeOptional(req.CompanyName, "公司抬头", 100) ?? "";
        var taxNo = NormalizeOptional(req.TaxNo, "税号", 40) ?? "";
        var note = NormalizeOptional(req.Note, "备注", 500) ?? "";

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EnsureDefaultBookAsync(db, ct);

        await _bookInitLock.WaitAsync(ct);
        try
        {
            if (await db.CompanyBooks.AnyAsync(b => b.Name == name, ct))
                throw new CompanyConflictException($"账套名已存在：{name}");

            var now = DateTime.UtcNow;
            var book = new CompanyBook
            {
                Name = name,
                CompanyName = companyName,
                TaxNo = taxNo,
                Note = note,
                IsDefault = false,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.CompanyBooks.Add(book);
            await db.SaveChangesAsync(ct);
            return ToDto(book);
        }
        finally
        {
            _bookInitLock.Release();
        }
    }

    /// <summary>切换当前默认（激活）账套：同一事务内只保留一个 IsDefault。</summary>
    public async Task<CompanyBookResponse> ActivateBookAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await EnsureDefaultBookAsync(db, ct);

        CompanyBook target;
        await _bookInitLock.WaitAsync(ct);
        try
        {
            target = await db.CompanyBooks.FirstOrDefaultAsync(b => b.Id == id, ct)
                     ?? throw new KeyNotFoundException("账套不存在");
            if (!target.IsDefault)
            {
                var now = DateTime.UtcNow;
                var books = await db.CompanyBooks.ToListAsync(ct);
                foreach (var b in books)
                {
                    var shouldDefault = b.Id == id;
                    if (b.IsDefault == shouldDefault) continue;
                    b.IsDefault = shouldDefault;
                    b.UpdatedAt = now;
                }
                await db.SaveChangesAsync(ct);
            }
        }
        finally
        {
            _bookInitLock.Release();
        }

        var tax = await EnsureTaxSettingAsync(db, target.Id, ct);
        return new CompanyBookResponse { Book = ToDto(target), TaxSettings = ToDto(tax) };
    }

    public async Task<CompanyTaxSettingDto> GetTaxSettingsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var tax = await EnsureTaxSettingAsync(db, book.Id, ct);
        return ToDto(tax);
    }

    public async Task<CompanyTaxSettingDto> UpdateTaxSettingsAsync(CompanyTaxSettingUpdateRequest req, CancellationToken ct = default)
    {
        var taxpayerType = (req.TaxpayerType ?? "").Trim();
        var incomeTaxKind = (req.IncomeTaxKind ?? "").Trim();
        var collectionMode = (req.IncomeTaxCollectionMode ?? "").Trim();
        ValidateTaxSettings(taxpayerType, incomeTaxKind, collectionMode, req);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var tax = await EnsureTaxSettingAsync(db, book.Id, ct);

        tax.TaxpayerType = taxpayerType;
        tax.IncomeTaxKind = incomeTaxKind;
        tax.IncomeTaxCollectionMode = collectionMode;
        tax.DeemedProfitRate = req.DeemedProfitRate;
        tax.VatRate = req.VatRate;
        tax.VatQuarterExempt = req.VatQuarterExempt;
        tax.SurtaxRate = req.SurtaxRate;
        tax.SurtaxHalved = req.SurtaxHalved;
        tax.CorpSmallProfitThreshold = req.CorpSmallProfitThreshold;
        tax.CorpSmallProfitRate = req.CorpSmallProfitRate;
        tax.CorpStandardRate = req.CorpStandardRate;
        tax.OwnerDeductionMonthly = req.OwnerDeductionMonthly;
        tax.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return ToDto(tax);
    }

    /// <summary>
    /// 取默认账套；不存在则创建（幂等）。并发下用进程内锁 + 重查保证只建一个。
    /// </summary>
    private async Task<CompanyBook> EnsureDefaultBookAsync(FamilyDbContext db, CancellationToken ct)
    {
        var book = await db.CompanyBooks.FirstOrDefaultAsync(b => b.IsDefault, ct);
        if (book != null) return book;

        await _bookInitLock.WaitAsync(ct);
        try
        {
            book = await db.CompanyBooks.FirstOrDefaultAsync(b => b.IsDefault, ct);
            if (book != null) return book;

            var now = DateTime.UtcNow;
            book = new CompanyBook
            {
                Name = "我的公司",
                CompanyName = "",
                TaxNo = "",
                Note = "",
                IsDefault = true,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.CompanyBooks.Add(book);
            await db.SaveChangesAsync(ct);
            return book;
        }
        finally
        {
            _bookInitLock.Release();
        }
    }

    private async Task<CompanyTaxSetting> EnsureTaxSettingAsync(FamilyDbContext db, Guid bookId, CancellationToken ct)
    {
        var tax = await db.CompanyTaxSettings.FirstOrDefaultAsync(t => t.BookId == bookId, ct);
        if (tax != null) return tax;

        await _bookInitLock.WaitAsync(ct);
        try
        {
            tax = await db.CompanyTaxSettings.FirstOrDefaultAsync(t => t.BookId == bookId, ct);
            if (tax != null) return tax;

            tax = new CompanyTaxSetting { BookId = bookId, UpdatedAt = DateTime.UtcNow };
            db.CompanyTaxSettings.Add(tax);
            await db.SaveChangesAsync(ct);
            return tax;
        }
        finally
        {
            _bookInitLock.Release();
        }
    }

    private static void ValidateTaxSettings(
        string taxpayerType, string incomeTaxKind, string collectionMode, CompanyTaxSettingUpdateRequest req)
    {
        if (taxpayerType is not (CompanyTaxpayerTypes.SmallScale or CompanyTaxpayerTypes.General))
            throw new ArgumentException("增值税身份只能是 small_scale 或 general");
        if (incomeTaxKind is not (CompanyIncomeTaxKinds.Corporate or CompanyIncomeTaxKinds.Operating))
            throw new ArgumentException("所得税主体只能是 corporate 或 operating");
        if (collectionMode is not (CompanyIncomeTaxCollectionModes.Audit or CompanyIncomeTaxCollectionModes.Deemed))
            throw new ArgumentException("所得税征收方式只能是 audit（查账征收）或 deemed（核定应税所得率征收）");

        RequireRate(req.VatRate, "小规模征收率");
        RequireRate(req.SurtaxRate, "附加税税率");
        RequireRate(req.CorpSmallProfitRate, "小微企业实际税负");
        RequireRate(req.CorpStandardRate, "企业所得税标准税率");
        RequireRate(req.DeemedProfitRate, "核定应税所得率");
        RequireNonNegative(req.VatQuarterExempt, "季度免征额");
        RequireNonNegative(req.CorpSmallProfitThreshold, "小微企业应纳税所得额上限");
        RequireNonNegative(req.OwnerDeductionMonthly, "投资者减除费用");
    }

    private static void RequireRate(decimal value, string field)
    {
        if (value < 0 || value > 1)
            throw new ArgumentException($"{field}必须在 0 到 1 之间（小数形式，如 0.01 表示 1%）");
    }

    private static void RequireNonNegative(decimal value, string field)
    {
        if (value < 0) throw new ArgumentException($"{field}不能为负数");
        if (value > 1_000_000_000_000m) throw new ArgumentException($"{field}超出合理范围");
    }

    // ---------------- 资金账户 ----------------

    public async Task<List<CompanyAccountDto>> GetAccountsAsync(bool includeArchived = false, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var query = db.CompanyAccounts.AsNoTracking().Where(a => a.BookId == book.Id);
        if (!includeArchived) query = query.Where(a => !a.IsArchived);
        var accounts = await query
            .OrderBy(a => a.SortOrder).ThenBy(a => a.CreatedAt).ThenBy(a => a.Name)
            .ToListAsync(ct);
        var deltas = await ComputeBalanceDeltasAsync(db, book.Id, accounts.Select(a => a.Id), ct);
        return accounts.Select(a => ToDto(a, a.OpeningBalance + deltas.GetValueOrDefault(a.Id))).ToList();
    }

    public async Task<CompanyAccountDto> CreateAccountAsync(CompanyAccountRequest req, CancellationToken ct = default)
    {
        var name = NormalizeRequired(req.Name, "账户名称", 100);
        var kind = NormalizeAccountKind(req.Kind);
        var openingBalance = RoundMoney(req.OpeningBalance);
        RequireAmountRange(openingBalance, "期初余额", allowNegative: true);
        var note = NormalizeOptional(req.Note, "备注", 500) ?? "";

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var exists = await db.CompanyAccounts.AnyAsync(a => a.BookId == book.Id && a.Name == name, ct);
        if (exists) throw new CompanyConflictException($"账户名称已存在：{name}");

        var sortOrder = req.SortOrder ?? 0;
        if (sortOrder <= 0)
        {
            var maxSort = await db.CompanyAccounts
                .Where(a => a.BookId == book.Id)
                .MaxAsync(a => (int?)a.SortOrder, ct) ?? 0;
            sortOrder = maxSort + 1;
        }

        var now = DateTime.UtcNow;
        var entity = new CompanyAccount
        {
            BookId = book.Id,
            Name = name,
            Kind = kind,
            OpeningBalance = openingBalance,
            SortOrder = sortOrder,
            IsArchived = req.IsArchived,
            Note = note,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.CompanyAccounts.Add(entity);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            // 并发下唯一索引兜底
            throw new CompanyConflictException($"账户名称已存在：{name}");
        }
        return ToDto(entity, entity.OpeningBalance);
    }

    public async Task<CompanyAccountDto> UpdateAccountAsync(Guid id, CompanyAccountRequest req, CancellationToken ct = default)
    {
        var name = NormalizeRequired(req.Name, "账户名称", 100);
        var kind = NormalizeAccountKind(req.Kind);
        var openingBalance = RoundMoney(req.OpeningBalance);
        RequireAmountRange(openingBalance, "期初余额", allowNegative: true);
        var note = NormalizeOptional(req.Note, "备注", 500) ?? "";

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyAccounts.FirstOrDefaultAsync(a => a.Id == id && a.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("账户不存在");

        if (name != entity.Name)
        {
            var duplicate = await db.CompanyAccounts
                .AnyAsync(a => a.BookId == book.Id && a.Name == name && a.Id != id, ct);
            if (duplicate) throw new CompanyConflictException($"账户名称已存在：{name}");
            entity.Name = name;
        }

        entity.Kind = kind;
        entity.OpeningBalance = openingBalance;
        if (req.SortOrder.HasValue) entity.SortOrder = req.SortOrder.Value;
        entity.IsArchived = req.IsArchived;
        entity.Note = note;
        entity.UpdatedAt = DateTime.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            // 并发下唯一索引兜底
            throw new CompanyConflictException($"账户名称已存在：{name}");
        }

        var deltas = await ComputeBalanceDeltasAsync(db, book.Id, [entity.Id], ct);
        return ToDto(entity, entity.OpeningBalance + deltas.GetValueOrDefault(entity.Id));
    }

    public async Task DeleteAccountAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await EnsureDefaultBookAsync(db, ct);
        var entity = await db.CompanyAccounts.FirstOrDefaultAsync(a => a.Id == id && a.BookId == book.Id, ct)
            ?? throw new KeyNotFoundException("账户不存在");

        var referenced = await db.CompanyTransactions
            .AnyAsync(t => t.BookId == book.Id && (t.AccountId == id || t.ToAccountId == id), ct);
        if (referenced) throw new ArgumentException("该账户已有流水引用，不能删除，请改为归档");

        db.CompanyAccounts.Remove(entity);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>各账户相对期初余额的净变动：收入 +、支出 −、transfer 转出 −/转入 +。</summary>
    private static async Task<Dictionary<Guid, decimal>> ComputeBalanceDeltasAsync(
        FamilyDbContext db, Guid bookId, IEnumerable<Guid> accountIds, CancellationToken ct)
    {
        var ids = accountIds.Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<Guid, decimal>();

        var flows = await db.CompanyTransactions.AsNoTracking()
            .Where(t => t.BookId == bookId && (t.AccountId != null || t.ToAccountId != null))
            .Select(t => new { t.Type, t.Amount, t.AccountId, t.ToAccountId })
            .ToListAsync(ct);

        var deltas = ids.ToDictionary(id => id, _ => 0m);
        foreach (var f in flows)
        {
            if (f.AccountId is Guid from && deltas.ContainsKey(from))
                deltas[from] += f.Type == CompanyTransactionTypes.Income ? f.Amount : -f.Amount;
            if (f.Type == CompanyTransactionTypes.Transfer
                && f.ToAccountId is Guid to && deltas.ContainsKey(to))
                deltas[to] += f.Amount;
        }
        return deltas;
    }

    // ---------------- 校验与映射 ----------------

    private static string NormalizeRequired(string? value, string fieldName, int maxLength)
    {
        var trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0) throw new ArgumentException($"{fieldName}不能为空");
        if (trimmed.Length > maxLength) throw new ArgumentException($"{fieldName}不能超过 {maxLength} 个字符");
        return trimmed;
    }

    private static string? NormalizeOptional(string? value, string fieldName, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength) throw new ArgumentException($"{fieldName}不能超过 {maxLength} 个字符");
        return trimmed;
    }

    private static string NormalizeAccountKind(string? kind)
    {
        var k = (kind ?? "").Trim();
        if (k.Length == 0) return CompanyAccountKinds.Bank;
        if (k is not (CompanyAccountKinds.Bank or CompanyAccountKinds.Alipay or CompanyAccountKinds.Wechat
            or CompanyAccountKinds.Cash or CompanyAccountKinds.PersonalAdvance))
            throw new ArgumentException("账户类型只能是 bank / alipay / wechat / cash / personal_advance");
        return k;
    }

    private static void RequireAmountRange(decimal value, string fieldName, bool allowNegative = false)
    {
        if (!allowNegative && value <= 0) throw new ArgumentException($"{fieldName}必须大于 0");
        if (value < -1_000_000_000_000m || value > 1_000_000_000_000m)
            throw new ArgumentException($"{fieldName}超出合理范围");
    }

    private static decimal RoundMoney(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static CompanyBookDto ToDto(CompanyBook b) => new()
    {
        Id = b.Id,
        Name = b.Name,
        CompanyName = b.CompanyName,
        TaxNo = b.TaxNo,
        Note = b.Note,
        IsDefault = b.IsDefault,
        CreatedAt = b.CreatedAt,
        UpdatedAt = b.UpdatedAt
    };

    private static CompanyTaxSettingDto ToDto(CompanyTaxSetting t) => new()
    {
        TaxpayerType = t.TaxpayerType,
        IncomeTaxKind = t.IncomeTaxKind,
        IncomeTaxCollectionMode = t.IncomeTaxCollectionMode,
        DeemedProfitRate = t.DeemedProfitRate,
        VatRate = t.VatRate,
        VatQuarterExempt = t.VatQuarterExempt,
        SurtaxRate = t.SurtaxRate,
        SurtaxHalved = t.SurtaxHalved,
        CorpSmallProfitThreshold = t.CorpSmallProfitThreshold,
        CorpSmallProfitRate = t.CorpSmallProfitRate,
        CorpStandardRate = t.CorpStandardRate,
        OwnerDeductionMonthly = t.OwnerDeductionMonthly,
        UpdatedAt = t.UpdatedAt
    };

    private static CompanyAccountDto ToDto(CompanyAccount a, decimal balance) => new()
    {
        Id = a.Id,
        BookId = a.BookId,
        Name = a.Name,
        Kind = a.Kind,
        OpeningBalance = a.OpeningBalance,
        Balance = balance,
        SortOrder = a.SortOrder,
        IsArchived = a.IsArchived,
        Note = a.Note,
        CreatedAt = a.CreatedAt,
        UpdatedAt = a.UpdatedAt
    };
}
