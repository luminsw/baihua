using Baihua.Contracts.CompanyAccounting;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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
        Assert.Contains("CompanyTransactions", tables);
        Assert.Contains("CompanyInvoices", tables);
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
