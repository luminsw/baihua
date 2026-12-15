using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I1 地基：公司记账 5 张表能随 FamilyDbContext 自动建表，关键唯一约束生效。</summary>
public class CompanyAccountingSchemaTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly DbContextOptions<FamilyDbContext> _options;

    public CompanyAccountingSchemaTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();
        _options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(_conn).Options;
        using var ctx = new FamilyDbContext(_options);
        ctx.Database.EnsureCreated();
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void EnsureCreated_CreatesCompanyAccountingTables()
    {
        using var ctx = new FamilyDbContext(_options);
        var tables = ctx.Database
            .SqlQueryRaw<string>("SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'table'")
            .ToList();

        Assert.Contains("CompanyBooks", tables);
        Assert.Contains("CompanyTaxSettings", tables);
        Assert.Contains("CompanyAccounts", tables);
        Assert.Contains("CompanyCategories", tables);
        Assert.Contains("CompanyTransactions", tables);
        Assert.Contains("CompanyInvoices", tables);
    }

    [Fact]
    public void CategoryName_UniqueWithinBookAndType()
    {
        var bookId = Guid.NewGuid();
        using (var ctx = new FamilyDbContext(_options))
        {
            ctx.CompanyCategories.Add(new CompanyCategory { BookId = bookId, Name = "技术服务费", Type = "expense" });
            ctx.SaveChanges();
        }

        using (var ctx = new FamilyDbContext(_options))
        {
            ctx.CompanyCategories.Add(new CompanyCategory { BookId = bookId, Name = "技术服务费", Type = "expense" });
            Assert.Throws<DbUpdateException>(() => ctx.SaveChanges());
        }

        using var ok = new FamilyDbContext(_options);
        ok.CompanyCategories.AddRange(
            new CompanyCategory { BookId = bookId, Name = "技术服务费", Type = "income" },
            new CompanyCategory { BookId = Guid.NewGuid(), Name = "技术服务费", Type = "expense" });
        ok.SaveChanges();
        Assert.Equal(3, ok.CompanyCategories.Count());
    }

    [Fact]
    public void InvoiceNumber_UniqueWithinBookAndDirection()
    {
        var bookId = Guid.NewGuid();
        using (var ctx = new FamilyDbContext(_options))
        {
            ctx.CompanyInvoices.Add(NewInvoice(bookId, CompanyInvoiceDirections.Output, "2600000001"));
            ctx.SaveChanges();
        }

        using (var ctx = new FamilyDbContext(_options))
        {
            ctx.CompanyInvoices.Add(NewInvoice(bookId, CompanyInvoiceDirections.Output, "2600000001"));
            Assert.Throws<DbUpdateException>(() => ctx.SaveChanges());
        }
    }

    [Fact]
    public void InvoiceNumber_SameNumberDifferentDirectionOrBook_Allowed()
    {
        var bookA = Guid.NewGuid();
        var bookB = Guid.NewGuid();
        using var ctx = new FamilyDbContext(_options);
        ctx.CompanyInvoices.AddRange(
            NewInvoice(bookA, CompanyInvoiceDirections.Output, "1001"),
            NewInvoice(bookA, CompanyInvoiceDirections.Input, "1001"),
            NewInvoice(bookB, CompanyInvoiceDirections.Output, "1001"));
        ctx.SaveChanges();

        Assert.Equal(3, ctx.CompanyInvoices.Count());
    }

    [Fact]
    public void AccountName_UniqueWithinBook()
    {
        var bookId = Guid.NewGuid();
        using (var ctx = new FamilyDbContext(_options))
        {
            ctx.CompanyAccounts.Add(new CompanyAccount { BookId = bookId, Name = "对公账户" });
            ctx.SaveChanges();
        }

        using (var ctx = new FamilyDbContext(_options))
        {
            ctx.CompanyAccounts.Add(new CompanyAccount { BookId = bookId, Name = "对公账户" });
            Assert.Throws<DbUpdateException>(() => ctx.SaveChanges());
        }

        using (var ctx = new FamilyDbContext(_options))
        {
            ctx.CompanyAccounts.Add(new CompanyAccount { BookId = Guid.NewGuid(), Name = "对公账户" });
            ctx.SaveChanges();
        }
    }

    [Fact]
    public void TaxDefaults_MatchDocumentedAppendix()
    {
        var dto = new CompanyTaxSettingDto();
        Assert.Equal(CompanyTaxpayerTypes.SmallScale, dto.TaxpayerType);
        Assert.Equal(CompanyIncomeTaxKinds.Corporate, dto.IncomeTaxKind);
        Assert.Equal(CompanyIncomeTaxCollectionModes.Audit, dto.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, dto.DeemedProfitRate);
        Assert.Equal(0.01m, dto.VatRate);
        Assert.Equal(300000m, dto.VatQuarterExempt);
        Assert.Equal(0.12m, dto.SurtaxRate);
        Assert.True(dto.SurtaxHalved);
        Assert.Equal(3000000m, dto.CorpSmallProfitThreshold);
        Assert.Equal(0.05m, dto.CorpSmallProfitRate);
        Assert.Equal(0.25m, dto.CorpStandardRate);
        Assert.Equal(5000m, dto.OwnerDeductionMonthly);

        var entity = new CompanyTaxSetting();
        Assert.Equal(0.01m, entity.VatRate);
        Assert.Equal(300000m, entity.VatQuarterExempt);
        Assert.Equal(CompanyIncomeTaxCollectionModes.Audit, entity.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, entity.DeemedProfitRate);
    }

    [Fact]
    public async Task EnsureCompanyTaxColumns_AddsDeemedColumnsToLegacyTable_Idempotently()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            // 老库（I7 时期）的 CompanyTaxSettings：没有 IncomeTaxCollectionMode / DeemedProfitRate
            cmd.CommandText = """
                CREATE TABLE "CompanyTaxSettings" (
                    "BookId" TEXT NOT NULL CONSTRAINT "PK_CompanyTaxSettings" PRIMARY KEY,
                    "TaxpayerType" TEXT NOT NULL DEFAULT 'small_scale',
                    "IncomeTaxKind" TEXT NOT NULL DEFAULT 'corporate',
                    "VatRate" TEXT NOT NULL,
                    "VatQuarterExempt" TEXT NOT NULL,
                    "SurtaxRate" TEXT NOT NULL,
                    "SurtaxHalved" INTEGER NOT NULL,
                    "CorpSmallProfitThreshold" TEXT NOT NULL,
                    "CorpSmallProfitRate" TEXT NOT NULL,
                    "CorpStandardRate" TEXT NOT NULL,
                    "OwnerDeductionMonthly" TEXT NOT NULL,
                    "UpdatedAt" TEXT NOT NULL DEFAULT (CURRENT_TIMESTAMP)
                );
                INSERT INTO "CompanyTaxSettings"
                    ("BookId", "TaxpayerType", "IncomeTaxKind", "VatRate", "VatQuarterExempt",
                     "SurtaxRate", "SurtaxHalved", "CorpSmallProfitThreshold", "CorpSmallProfitRate",
                     "CorpStandardRate", "OwnerDeductionMonthly", "UpdatedAt")
                VALUES ('11111111-1111-1111-1111-111111111111', 'small_scale', 'corporate', '0.01', '300000', '0.12', 1,
                        '3000000', '0.05', '0.25', '5000', '2026-01-01 00:00:00');
                """;
            cmd.ExecuteNonQuery();
        }

        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        using var ctx = new FamilyDbContext(options);

        await DatabaseInitializer.EnsureCompanyTaxColumnsAsync(ctx, NullLogger.Instance);
        await DatabaseInitializer.EnsureCompanyTaxColumnsAsync(ctx, NullLogger.Instance); // 幂等

        var columns = ctx.Database
            .SqlQueryRaw<string>(
                "SELECT name AS \"Value\" FROM pragma_table_info('CompanyTaxSettings')")
            .ToList();
        Assert.Contains("IncomeTaxCollectionMode", columns);
        Assert.Contains("DeemedProfitRate", columns);

        var bookId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var row = ctx.CompanyTaxSettings.AsNoTracking().Single(t => t.BookId == bookId);
        Assert.Equal(CompanyIncomeTaxCollectionModes.Audit, row.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, row.DeemedProfitRate);
    }

    [Fact]
    public async Task EnsureCompanyTaxColumns_MissingTable_IsNoOp()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        using var ctx = new FamilyDbContext(options);

        await DatabaseInitializer.EnsureCompanyTaxColumnsAsync(ctx, NullLogger.Instance);
    }

    [Fact]
    public async Task EnsureCompanyTransactionColumns_AddsImportHashToLegacyTable_Idempotently()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            // 老库（I10c 之前）的 CompanyTransactions：没有 ImportHash
            cmd.CommandText = """
                CREATE TABLE "CompanyTransactions" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_CompanyTransactions" PRIMARY KEY,
                    "BookId" TEXT NOT NULL,
                    "Type" TEXT NOT NULL DEFAULT 'expense',
                    "Amount" TEXT NOT NULL,
                    "Date" TEXT NOT NULL,
                    "Category" TEXT NOT NULL DEFAULT '',
                    "Counterparty" TEXT NULL,
                    "AccountId" TEXT NULL,
                    "ToAccountId" TEXT NULL,
                    "RequiresInvoice" INTEGER NOT NULL,
                    "Note" TEXT NULL,
                    "CreatedAt" TEXT NOT NULL DEFAULT (CURRENT_TIMESTAMP),
                    "UpdatedAt" TEXT NOT NULL DEFAULT (CURRENT_TIMESTAMP)
                );
                INSERT INTO "CompanyTransactions"
                    ("Id", "BookId", "Type", "Amount", "Date", "Category", "RequiresInvoice")
                VALUES ('22222222-2222-2222-2222-222222222222', '11111111-1111-1111-1111-111111111111',
                        'expense', '100.5', '2026-01-05 00:00:00', '办公费', 1);
                """;
            cmd.ExecuteNonQuery();
        }

        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        using var ctx = new FamilyDbContext(options);

        await DatabaseInitializer.EnsureCompanyTransactionColumnsAsync(ctx, NullLogger.Instance);
        await DatabaseInitializer.EnsureCompanyTransactionColumnsAsync(ctx, NullLogger.Instance); // 幂等

        var columns = ctx.Database
            .SqlQueryRaw<string>(
                "SELECT name AS \"Value\" FROM pragma_table_info('CompanyTransactions')")
            .ToList();
        Assert.Contains("ImportHash", columns);

        var row = ctx.CompanyTransactions.AsNoTracking()
            .Single(t => t.Id == Guid.Parse("22222222-2222-2222-2222-222222222222"));
        Assert.Null(row.ImportHash);
        Assert.Equal(100.5m, row.Amount);
        Assert.Equal(new DateTime(2026, 1, 5), row.Date);
        Assert.Equal("办公费", row.Category);
    }

    [Fact]
    public async Task EnsureCompanyTransactionColumns_MissingTable_IsNoOp()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        using var ctx = new FamilyDbContext(options);

        await DatabaseInitializer.EnsureCompanyTransactionColumnsAsync(ctx, NullLogger.Instance);
    }

    [Fact]
    public async Task EnsureCompanyCategoryColumns_AddsVatTaxableToLegacyTable_Idempotently()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            // 老库（I11 时期）的 CompanyCategories：没有 IsVatTaxable
            cmd.CommandText = """
                CREATE TABLE "CompanyCategories" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_CompanyCategories" PRIMARY KEY,
                    "BookId" TEXT NOT NULL,
                    "Name" TEXT NOT NULL,
                    "Type" TEXT NOT NULL DEFAULT 'expense',
                    "SortOrder" INTEGER NOT NULL,
                    "CreatedAt" TEXT NOT NULL DEFAULT (CURRENT_TIMESTAMP)
                );
                INSERT INTO "CompanyCategories" ("Id", "BookId", "Name", "Type", "SortOrder")
                VALUES ('33333333-3333-3333-3333-333333333333', '11111111-1111-1111-1111-111111111111',
                        '技术服务费', 'income', 1);
                """;
            cmd.ExecuteNonQuery();
        }

        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        using var ctx = new FamilyDbContext(options);

        await DatabaseInitializer.EnsureCompanyCategoryColumnsAsync(ctx, NullLogger.Instance);
        await DatabaseInitializer.EnsureCompanyCategoryColumnsAsync(ctx, NullLogger.Instance); // 幂等

        var columns = ctx.Database
            .SqlQueryRaw<string>(
                "SELECT name AS \"Value\" FROM pragma_table_info('CompanyCategories')")
            .ToList();
        Assert.Contains("IsVatTaxable", columns);

        var row = ctx.CompanyCategories.AsNoTracking()
            .Single(c => c.Id == Guid.Parse("33333333-3333-3333-3333-333333333333"));
        Assert.True(row.IsVatTaxable); // 老数据默认按应税，保持原有口径
        Assert.Equal("技术服务费", row.Name);
        Assert.Equal(CompanyTransactionTypes.Income, row.Type);
    }

    [Fact]
    public async Task EnsureCompanyCategoryColumns_MissingTable_IsNoOp()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        using var ctx = new FamilyDbContext(options);

        await DatabaseInitializer.EnsureCompanyCategoryColumnsAsync(ctx, NullLogger.Instance);
    }

    [Fact]
    public async Task EnsureCompanyInvoiceColumns_AddsAttachmentColumnsToLegacyTable_Idempotently()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            // 老库（I12 时期）的 CompanyInvoices：没有发票原件附件列
            cmd.CommandText = """
                CREATE TABLE "CompanyInvoices" (
                    "Id" TEXT NOT NULL CONSTRAINT "PK_CompanyInvoices" PRIMARY KEY,
                    "BookId" TEXT NOT NULL,
                    "Direction" TEXT NOT NULL DEFAULT 'output',
                    "Kind" TEXT NOT NULL DEFAULT 'general',
                    "Number" TEXT NOT NULL,
                    "InvoiceCode" TEXT NULL,
                    "IssueDate" TEXT NOT NULL,
                    "CounterpartyName" TEXT NOT NULL DEFAULT '',
                    "CounterpartyTaxNo" TEXT NULL,
                    "ItemName" TEXT NULL,
                    "AmountExclTax" TEXT NOT NULL,
                    "TaxRate" TEXT NOT NULL,
                    "TaxAmount" TEXT NOT NULL,
                    "TotalAmount" TEXT NOT NULL,
                    "Deductible" INTEGER NOT NULL,
                    "Status" TEXT NOT NULL DEFAULT 'valid',
                    "TransactionId" TEXT NULL,
                    "Note" TEXT NULL,
                    "CreatedAt" TEXT NOT NULL DEFAULT (CURRENT_TIMESTAMP),
                    "UpdatedAt" TEXT NOT NULL DEFAULT (CURRENT_TIMESTAMP)
                );
                INSERT INTO "CompanyInvoices"
                    ("Id", "BookId", "Number", "IssueDate", "CounterpartyName",
                     "AmountExclTax", "TaxRate", "TaxAmount", "TotalAmount", "Deductible")
                VALUES ('44444444-4444-4444-4444-444444444444', '11111111-1111-1111-1111-111111111111',
                        'INV-OLD-1', '2026-04-05 00:00:00', '老客户',
                        '100', '0.13', '13', '113', 1);
                """;
            cmd.ExecuteNonQuery();
        }

        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        using var ctx = new FamilyDbContext(options);

        await DatabaseInitializer.EnsureCompanyInvoiceColumnsAsync(ctx, NullLogger.Instance);
        await DatabaseInitializer.EnsureCompanyInvoiceColumnsAsync(ctx, NullLogger.Instance); // 幂等

        var columns = ctx.Database
            .SqlQueryRaw<string>(
                "SELECT name AS \"Value\" FROM pragma_table_info('CompanyInvoices')")
            .ToList();
        Assert.Contains("AttachmentFileName", columns);
        Assert.Contains("AttachmentContentType", columns);
        Assert.Contains("AttachmentSizeBytes", columns);
        Assert.Contains("AttachmentSha256", columns);
        Assert.Contains("AttachmentStoredName", columns);
        Assert.Contains("AttachmentUploadedAt", columns);

        var row = ctx.CompanyInvoices.AsNoTracking()
            .Single(i => i.Id == Guid.Parse("44444444-4444-4444-4444-444444444444"));
        Assert.Null(row.AttachmentFileName);
        Assert.Null(row.AttachmentStoredName);
        Assert.Null(row.AttachmentSizeBytes);
        Assert.Equal("老客户", row.CounterpartyName);
        Assert.Equal(113m, row.TotalAmount);
    }

    [Fact]
    public async Task EnsureCompanyInvoiceColumns_MissingTable_IsNoOp()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        using var ctx = new FamilyDbContext(options);

        await DatabaseInitializer.EnsureCompanyInvoiceColumnsAsync(ctx, NullLogger.Instance);
    }

    private static CompanyInvoice NewInvoice(Guid bookId, string direction, string number) => new()
    {
        BookId = bookId,
        Direction = direction,
        Number = number,
        IssueDate = new DateTime(2026, 12, 15),
        CounterpartyName = "测试客户",
        AmountExclTax = 100m,
        TaxRate = 0.01m,
        TaxAmount = 1m,
        TotalAmount = 101m
    };
}
