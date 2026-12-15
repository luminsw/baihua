using System.IO.Compression;
using System.Text.Json.Nodes;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Core.Services;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Family.Tests.Learning;
using Baihua.Family.Tests.TestDoubles;
using Baihua.Modules.Family.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>全量备份/恢复包含公司记账数据与发票原件附件。</summary>
public class CompanyAccountingBackupTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _attachmentRoot;
    private readonly SqliteConnection _vaultConn;
    private readonly SqliteConnection _familyConn;
    private readonly IDbContextFactory<VaultDbContext> _vaultFactory;
    private readonly IDbContextFactory<FamilyDbContext> _familyFactory;
    private readonly VaultSettingsService _vaultSettings;

    public CompanyAccountingBackupTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "CompanyBackupTests_" + Guid.NewGuid().ToString("N"));
        _attachmentRoot = Path.Combine(_rootDir, "attachments");
        Directory.CreateDirectory(_attachmentRoot);

        _vaultConn = new SqliteConnection("DataSource=:memory:");
        _vaultConn.Open();
        _familyConn = new SqliteConnection("DataSource=:memory:");
        _familyConn.Open();

        var vaultOptions = new DbContextOptionsBuilder<VaultDbContext>().UseSqlite(_vaultConn).Options;
        var familyOptions = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(_familyConn).Options;
        using (var ctx = new VaultDbContext(vaultOptions)) ctx.Database.EnsureCreated();
        using (var ctx = new FamilyDbContext(familyOptions)) ctx.Database.EnsureCreated();

        _vaultFactory = new FakeDbFactory<VaultDbContext>(() => new VaultDbContext(vaultOptions));
        _familyFactory = new FakeDbFactory<FamilyDbContext>(() => new FamilyDbContext(familyOptions));
        _vaultSettings = new VaultSettingsService(_vaultFactory, NullLogger<VaultSettingsService>.Instance);
    }

    public void Dispose()
    {
        _vaultConn.Dispose();
        _familyConn.Dispose();
        try { Directory.Delete(_rootDir, recursive: true); }
        catch { /* 忽略清理失败 */ }
    }

    private RestoreService CreateRestoreService()
        => new(
            _vaultSettings,
            _vaultFactory,
            _familyFactory,
            StubAiConfigService.Empty,
            NullLogger<RestoreService>.Instance,
            TestLocalizer.Instance,
            companyAttachmentRoot: _attachmentRoot);

    private BackupService CreateBackupService()
        => new(
            _vaultSettings,
            _vaultFactory,
            _familyFactory,
            StubAiConfigService.Empty,
            CreateRestoreService(),
            NullLogger<BackupService>.Instance,
            TestLocalizer.Instance,
            companyAttachmentRoot: _attachmentRoot);

    [Fact]
    public async Task FullBackupAndRestore_RoundTripsCompanyTablesAndAttachments()
    {
        var bookId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var txId = Guid.NewGuid();
        var accountId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var storedName = $"{invoiceId:N}-{Guid.NewGuid():N}.xml";
        var attachmentBytes = System.Text.Encoding.UTF8.GetBytes("<Invoice><TotalTax-includedAmount>106.00</TotalTax-includedAmount></Invoice>");

        await using (var ctx = await _familyFactory.CreateDbContextAsync())
        {
            ctx.CompanyBooks.Add(new CompanyBook
            {
                Id = bookId, Name = "测试账套", CompanyName = "杭州测试有限公司", TaxNo = "91330100TEST",
                IsDefault = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            ctx.CompanyTaxSettings.Add(new CompanyTaxSetting
            {
                BookId = bookId, TaxpayerType = "small_scale", DeemedProfitRate = 0.15m, UpdatedAt = DateTime.UtcNow
            });
            ctx.CompanyAccounts.Add(new CompanyAccount
            {
                Id = accountId, BookId = bookId, Name = "对公账户", Kind = "bank", OpeningBalance = 100m,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            ctx.CompanyCategories.Add(new CompanyCategory
            {
                Id = categoryId, BookId = bookId, Type = "expense", Name = "测试分类", IsVatTaxable = false,
                CreatedAt = DateTime.UtcNow
            });
            ctx.CompanyTransactions.Add(new CompanyTransaction
            {
                Id = txId, BookId = bookId, Type = "expense", Amount = 106m, Date = DateTime.UtcNow.Date,
                Category = "测试分类", Counterparty = "测试供应商", AccountId = accountId,
                RequiresInvoice = true, Note = "发票 12345678", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            ctx.CompanyInvoices.Add(new CompanyInvoice
            {
                Id = invoiceId, BookId = bookId, Direction = "input", Kind = "general", Number = "12345678",
                IssueDate = DateTime.UtcNow.Date, CounterpartyName = "测试供应商", AmountExclTax = 100m,
                TaxRate = 0.06m, TaxAmount = 6m, TotalAmount = 106m, Status = "valid",
                TransactionId = txId, Note = "备注",
                AttachmentFileName = "发票.xml", AttachmentContentType = "application/xml",
                AttachmentSizeBytes = attachmentBytes.Length, AttachmentSha256 = "abc",
                AttachmentStoredName = storedName, AttachmentUploadedAt = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await ctx.SaveChangesAsync();
        }

        var attachmentPath = CompanyAccountingStorage.ResolveAttachmentPath(_attachmentRoot, bookId, storedName)!;
        Directory.CreateDirectory(Path.GetDirectoryName(attachmentPath)!);
        await File.WriteAllBytesAsync(attachmentPath, attachmentBytes);

        var backupDir = Path.Combine(_rootDir, "backups");
        Directory.CreateDirectory(backupDir);
        var backup = await CreateBackupService().CreateFullBackupAsync(backupDir);
        Assert.True(backup.Success, backup.Error);
        Assert.True(File.Exists(backup.BackupPath));

        await using (var ctx = await _familyFactory.CreateDbContextAsync())
        {
            ctx.CompanyInvoices.RemoveRange(ctx.CompanyInvoices);
            ctx.CompanyTransactions.RemoveRange(ctx.CompanyTransactions);
            ctx.CompanyCategories.RemoveRange(ctx.CompanyCategories);
            ctx.CompanyAccounts.RemoveRange(ctx.CompanyAccounts);
            ctx.CompanyTaxSettings.RemoveRange(ctx.CompanyTaxSettings);
            ctx.CompanyBooks.RemoveRange(ctx.CompanyBooks);
            await ctx.SaveChangesAsync();
        }
        Directory.Delete(_attachmentRoot, recursive: true);

        var restore = await CreateRestoreService().RestoreFullBackupAsync(
            backup.BackupPath, vaultRootPathOverride: Path.Combine(_rootDir, "vaults"), overwrite: true);
        Assert.True(restore.Success, restore.Error);
        Assert.NotNull(restore.Company);
        Assert.Equal(1, restore.Company!.Books);
        Assert.Equal(1, restore.Company.TaxSettings);
        Assert.Equal(1, restore.Company.Accounts);
        Assert.Equal(1, restore.Company.Categories);
        Assert.Equal(1, restore.Company.Transactions);
        Assert.Equal(1, restore.Company.Invoices);
        Assert.Equal(1, restore.Company.Attachments);

        await using (var ctx = await _familyFactory.CreateDbContextAsync())
        {
            var book = await ctx.CompanyBooks.SingleAsync();
            Assert.Equal(bookId, book.Id);
            Assert.Equal("杭州测试有限公司", book.CompanyName);
            var tax = await ctx.CompanyTaxSettings.SingleAsync();
            Assert.Equal(0.15m, tax.DeemedProfitRate);
            var account = await ctx.CompanyAccounts.SingleAsync();
            Assert.Equal(accountId, account.Id);
            var category = await ctx.CompanyCategories.SingleAsync();
            Assert.Equal(categoryId, category.Id);
            Assert.False(category.IsVatTaxable);
            var tx = await ctx.CompanyTransactions.SingleAsync();
            Assert.Equal(txId, tx.Id);
            Assert.Equal(106m, tx.Amount);
            var invoice = await ctx.CompanyInvoices.SingleAsync();
            Assert.Equal(invoiceId, invoice.Id);
            Assert.Equal(txId, invoice.TransactionId);
            Assert.Equal("发票.xml", invoice.AttachmentFileName);
            Assert.Equal(storedName, invoice.AttachmentStoredName);
        }

        var restoredAttachment = CompanyAccountingStorage.ResolveAttachmentPath(_attachmentRoot, bookId, storedName)!;
        Assert.True(File.Exists(restoredAttachment));
        Assert.Equal(attachmentBytes, await File.ReadAllBytesAsync(restoredAttachment));
    }

    [Fact]
    public async Task Restore_FailureDuringAccountsStep_RollsBackAllCompanyTables()
    {
        var backupBookId = Guid.NewGuid();
        await using (var ctx = await _familyFactory.CreateDbContextAsync())
        {
            ctx.CompanyBooks.Add(new CompanyBook
            {
                Id = backupBookId, Name = "备份账套", IsDefault = true,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            ctx.CompanyAccounts.Add(new CompanyAccount
            {
                Id = Guid.NewGuid(), BookId = backupBookId, Name = "备份账户", Kind = "bank",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await ctx.SaveChangesAsync();
        }

        var backupDir = Path.Combine(_rootDir, "backups-atomic");
        Directory.CreateDirectory(backupDir);
        var backup = await CreateBackupService().CreateFullBackupAsync(backupDir);
        Assert.True(backup.Success, backup.Error);

        // 在备份包的 company_accounts.json 里追加一条 Name=null 的账户，触发第 3 步 accounts 保存失败
        var extractDir = Path.Combine(_rootDir, "crafted-backup");
        ZipFile.ExtractToDirectory(backup.BackupPath!, extractDir);
        var accountsPath = Path.Combine(extractDir, "db", "company_accounts.json");
        var accounts = JsonNode.Parse(await File.ReadAllTextAsync(accountsPath))!.AsArray();
        var bad = accounts[0]!.AsObject().DeepClone().AsObject();
        bad["Id"] = Guid.NewGuid();
        bad["Name"] = null;
        accounts.Add(bad);
        await File.WriteAllTextAsync(accountsPath, accounts.ToJsonString());
        var craftedZip = Path.Combine(_rootDir, "crafted-atomic.zip");
        ZipFile.CreateFromDirectory(extractDir, craftedZip);

        // 恢复前的现有公司数据（sentinel），失败后必须逐行保留
        var oldBookId = Guid.NewGuid();
        var oldAccountId = Guid.NewGuid();
        var oldCategoryId = Guid.NewGuid();
        var oldTxId = Guid.NewGuid();
        var oldInvoiceId = Guid.NewGuid();
        await using (var ctx = await _familyFactory.CreateDbContextAsync())
        {
            ctx.CompanyInvoices.RemoveRange(ctx.CompanyInvoices);
            ctx.CompanyTransactions.RemoveRange(ctx.CompanyTransactions);
            ctx.CompanyCategories.RemoveRange(ctx.CompanyCategories);
            ctx.CompanyAccounts.RemoveRange(ctx.CompanyAccounts);
            ctx.CompanyTaxSettings.RemoveRange(ctx.CompanyTaxSettings);
            ctx.CompanyBooks.RemoveRange(ctx.CompanyBooks);
            await ctx.SaveChangesAsync();

            ctx.CompanyBooks.Add(new CompanyBook
            {
                Id = oldBookId, Name = "原有账套", IsDefault = true,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            ctx.CompanyTaxSettings.Add(new CompanyTaxSetting
            {
                BookId = oldBookId, TaxpayerType = "general", UpdatedAt = DateTime.UtcNow
            });
            ctx.CompanyAccounts.Add(new CompanyAccount
            {
                Id = oldAccountId, BookId = oldBookId, Name = "原有账户", Kind = "bank",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            ctx.CompanyCategories.Add(new CompanyCategory
            {
                Id = oldCategoryId, BookId = oldBookId, Type = "expense", Name = "原有分类",
                CreatedAt = DateTime.UtcNow
            });
            ctx.CompanyTransactions.Add(new CompanyTransaction
            {
                Id = oldTxId, BookId = oldBookId, Type = "expense", Amount = 88m,
                Date = DateTime.UtcNow.Date, Category = "原有分类",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            ctx.CompanyInvoices.Add(new CompanyInvoice
            {
                Id = oldInvoiceId, BookId = oldBookId, Direction = "input", Kind = "general",
                Number = "OLD-1", IssueDate = DateTime.UtcNow.Date, CounterpartyName = "原供应商",
                AmountExclTax = 80m, TaxRate = 0.1m, TaxAmount = 8m, TotalAmount = 88m,
                Status = "valid", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await ctx.SaveChangesAsync();
        }

        var restore = await CreateRestoreService().RestoreFullBackupAsync(
            craftedZip, vaultRootPathOverride: Path.Combine(_rootDir, "vaults"), overwrite: true);
        Assert.False(restore.Success);

        await using (var ctx = await _familyFactory.CreateDbContextAsync())
        {
            var book = await ctx.CompanyBooks.SingleAsync();
            Assert.Equal(oldBookId, book.Id);
            Assert.Equal("原有账套", book.Name);
            var tax = await ctx.CompanyTaxSettings.SingleAsync();
            Assert.Equal(oldBookId, tax.BookId);
            Assert.Equal("general", tax.TaxpayerType);
            var account = await ctx.CompanyAccounts.SingleAsync();
            Assert.Equal(oldAccountId, account.Id);
            Assert.Equal("原有账户", account.Name);
            var category = await ctx.CompanyCategories.SingleAsync();
            Assert.Equal(oldCategoryId, category.Id);
            Assert.Equal("原有分类", category.Name);
            var tx = await ctx.CompanyTransactions.SingleAsync();
            Assert.Equal(oldTxId, tx.Id);
            Assert.Equal(88m, tx.Amount);
            var invoice = await ctx.CompanyInvoices.SingleAsync();
            Assert.Equal(oldInvoiceId, invoice.Id);
            Assert.Equal("OLD-1", invoice.Number);
        }
    }

    [Fact]
    public async Task Restore_OldBackupWithoutCompanyFiles_LeavesCompanyDataUntouched()
    {
        var bookId = Guid.NewGuid();
        await using (var ctx = await _familyFactory.CreateDbContextAsync())
        {
            ctx.CompanyBooks.Add(new CompanyBook { Id = bookId, Name = "保留账套", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await ctx.SaveChangesAsync();
        }

        var extractDir = Path.Combine(_rootDir, "old-backup-src");
        Directory.CreateDirectory(Path.Combine(extractDir, "db"));
        await File.WriteAllTextAsync(Path.Combine(extractDir, "manifest.json"),
            """{"Version":2,"CreatedAt":"2026-01-01T00:00:00Z","SourcePlatform":"Windows","SourceOS":"Windows","SourceMachineName":"test","HasPassword":false,"AppVersion":"0.0.0"}""");
        var zipPath = Path.Combine(_rootDir, "old.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(extractDir, zipPath);

        var restore = await CreateRestoreService().RestoreFullBackupAsync(
            zipPath, vaultRootPathOverride: Path.Combine(_rootDir, "vaults"), overwrite: true);
        Assert.True(restore.Success, restore.Error);

        await using var ctx2 = await _familyFactory.CreateDbContextAsync();
        Assert.True(await ctx2.CompanyBooks.AnyAsync(b => b.Id == bookId));
    }
}
