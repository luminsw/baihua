using System.Text;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I10c：银行流水 CSV 导入（解析器口径 + 预览/确认导入 + 指纹去重）。</summary>
public class CompanyAccountingBankImportTests : IDisposable
{
    private const string SimpleBankCsv = """
        交易日期,收入,支出,对方户名,摘要
        2026-01-05,"1,000.00",,某客户,货款
        2026-01-06,,200.00,某云服务,云服务器续费
        2026-01-07,,50.50,某银行,账户管理费
        """;

    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    // ---------------- 解析器 ----------------

    [Fact]
    public void Parse_BankStatement_WithMetadataHeaderPairedColumnsAndFooter()
    {
        var csv = """
            中国某某银行对公账户明细
            账号:6222020200112233445
            户名:某某科技有限公司
            交易日期,交易时间,收入,支出,余额,对方户名,摘要
            2026-01-05 09:30:00,09:30:00,"1,000.00",,5000.00,某某客户,货款
            2026-01-06,10:00:00,,"1,234.56",3765.44,某某云服务,云服务器续费
            合计,,1000.00,1234.56,,,
            """;

        var result = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes(csv));

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(2, result.Rows.Count);

        var first = result.Rows[0];
        Assert.Equal(5, first.LineNumber);
        Assert.Equal(new DateTime(2026, 1, 5), first.Date);
        Assert.Equal(CompanyTransactionTypes.Income, first.Type);
        Assert.Equal(1000.00m, first.Amount);
        Assert.Equal("某某客户", first.Counterparty);
        Assert.Equal("货款", first.Note);

        var second = result.Rows[1];
        Assert.Equal(6, second.LineNumber);
        Assert.Equal(new DateTime(2026, 1, 6), second.Date);
        Assert.Equal(CompanyTransactionTypes.Expense, second.Type);
        Assert.Equal(1234.56m, second.Amount);
        Assert.Equal("某某云服务", second.Counterparty);
        Assert.Equal("云服务器续费", second.Note);
    }

    [Fact]
    public void Parse_BankStatement_SingleAmountWithDirectionColumn()
    {
        var csv = """
            交易日期,摘要,交易金额,借贷标志,余额,对方户名
            20260105,服务费,¥150.00,借,9850.00,某银行
            20260106,收款,"2,000.00",贷,11850.00,某客户
            """;

        var result = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes(csv));

        Assert.Empty(result.Errors);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(2, result.Rows.Count);

        Assert.Equal(CompanyTransactionTypes.Expense, result.Rows[0].Type);
        Assert.Equal(150.00m, result.Rows[0].Amount);
        Assert.Equal("某银行", result.Rows[0].Counterparty);
        Assert.Equal("服务费", result.Rows[0].Note);
        Assert.Equal(new DateTime(2026, 1, 5), result.Rows[0].Date);

        Assert.Equal(CompanyTransactionTypes.Income, result.Rows[1].Type);
        Assert.Equal(2000.00m, result.Rows[1].Amount);
        Assert.Equal("某客户", result.Rows[1].Counterparty);
        Assert.Equal(new DateTime(2026, 1, 6), result.Rows[1].Date);
    }

    [Fact]
    public void Parse_CombinesSummaryAndRemark_AndMapsCategoryColumn()
    {
        var csv = """
            日期,对方户名,摘要,备注,分类,金额,方向
            2026-10-21,客户B,服务费摘要,服务费备注,自定义分类X,123.45,收入
            2026-10-22,供应商C,采购摘要,,自定义分类Y,67.89,支出
            """;

        var result = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes(csv));

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal("服务费摘要；服务费备注", result.Rows[0].Note);
        Assert.Equal("自定义分类X", result.Rows[0].Category);
        Assert.Equal("采购摘要", result.Rows[1].Note);
        Assert.Equal("自定义分类Y", result.Rows[1].Category);
    }

    [Fact]
    public void Parse_AlipayGbk_WithYuanSignAndSkipRows()
    {
        var csv = """
            支付宝交易记录明细查询
            账号:[test@example.com]
            起始日期:[2026-01-01 00:00:00]
            --------------------------------------------------------------------
            交易号,商家订单号,交易创建时间,付款时间,最近修改时间,交易来源地,类型,交易对方,商品名称,金额（元）,收/支,交易状态,服务费（元）,成功退款（元）,备注,资金状态
            2026010512345678,ORDER1,2026-01-05 10:00:00,2026-01-05 10:01:00,2026-01-05 10:01:00,支付宝,即时到账交易,某科技公司,云服务器年费,"¥1,200.00",支出,交易成功,0.00,0.00,,已支出
            2026010612345678,ORDER2,2026-01-06 11:00:00,2026-01-06 11:01:00,2026-01-06 11:01:00,支付宝,即时到账交易,某客户,项目货款,"¥500.00",收入,交易成功,0.00,0.00,,已收入
            2026010712345678,ORDER3,2026-01-07 12:00:00,2026-01-07 12:01:00,2026-01-07 12:01:00,支付宝,即时到账交易,某基金,余额宝收益,¥1.23,不计收支,交易成功,0.00,0.00,,资金转移
            2026010812345678,ORDER4,2026-01-08 13:00:00,2026-01-08 13:01:00,2026-01-08 13:01:00,支付宝,即时到账交易,某商店,充值,¥30.00,支出,交易关闭,0.00,0.00,,未支出
            """;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding("GB18030").GetBytes(csv);

        var result = BankStatementCsvParser.Parse(bytes, "alipay.csv");

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.SkippedCount);
        Assert.Equal(2, result.Rows.Count);

        var expense = result.Rows[0];
        Assert.Equal(6, expense.LineNumber);
        Assert.Equal(CompanyTransactionTypes.Expense, expense.Type);
        Assert.Equal(1200.00m, expense.Amount);
        Assert.Equal("某科技公司", expense.Counterparty);
        Assert.Equal("云服务器年费", expense.Note);
        Assert.Equal("云服务与软件", BankStatementCsvParser.SuggestCategory(expense.Type, expense.Counterparty, expense.Note));

        var income = result.Rows[1];
        Assert.Equal(7, income.LineNumber);
        Assert.Equal(CompanyTransactionTypes.Income, income.Type);
        Assert.Equal(500.00m, income.Amount);
        Assert.Equal("某客户", income.Counterparty);
        Assert.Equal("项目货款", income.Note);
    }

    [Fact]
    public void Parse_WechatUtf8Bom_WithSlashDirectionAndClosedRows()
    {
        var csv = """
            交易时间,交易类型,交易对方,商品,收/支,金额(元),支付方式,当前状态,交易单号,商户单号,备注
            2026-01-07 12:00:00,商户消费,某云公司,云服务器,支出,¥99.00,零钱,支付成功,1001,M1,
            2026-01-07 13:00:00,零钱提现,/,/,/,¥66.00,零钱,提现已到账,1002,M2,
            2026-01-07 14:00:00,商户消费,某商店,商品,支出,¥20.00,零钱,已关闭,1003,M3,
            2026-01-07 15:00:00,转账,某客户,项目款,收入,"¥1,000.00",零钱,已转账,1004,M4,
            """;
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray();

        var result = BankStatementCsvParser.Parse(bytes);

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.SkippedCount);
        Assert.Equal(2, result.Rows.Count);

        Assert.Equal(CompanyTransactionTypes.Expense, result.Rows[0].Type);
        Assert.Equal(99.00m, result.Rows[0].Amount);
        Assert.Equal("某云公司", result.Rows[0].Counterparty);
        Assert.Equal("云服务器", result.Rows[0].Note);

        Assert.Equal(CompanyTransactionTypes.Income, result.Rows[1].Type);
        Assert.Equal(1000.00m, result.Rows[1].Amount);
        Assert.Equal("某客户", result.Rows[1].Counterparty);
        Assert.Equal("项目款", result.Rows[1].Note);
    }

    [Fact]
    public void Parse_PairedColumns_TreatsPlaceholderAsZero()
    {
        var csv = """
            交易日期,借方,贷方,余额
            2026-01-05,-,100.00,200.00
            2026-01-06,/,100.00,300.00
            2026-01-07,—,100.00,400.00
            2026-01-08,200.00,-,200.00
            2026-01-09,200.00,／,0.00
            2026-01-10,200.00,无,0.00
            """;

        var result = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes(csv));

        Assert.Empty(result.Errors);
        Assert.Equal(6, result.Rows.Count);
        Assert.Equal(CompanyTransactionTypes.Income, result.Rows[0].Type);
        Assert.Equal(100.00m, result.Rows[0].Amount);
        Assert.Equal(CompanyTransactionTypes.Income, result.Rows[1].Type);
        Assert.Equal(100.00m, result.Rows[1].Amount);
        Assert.Equal(CompanyTransactionTypes.Income, result.Rows[2].Type);
        Assert.Equal(100.00m, result.Rows[2].Amount);
        Assert.Equal(CompanyTransactionTypes.Expense, result.Rows[3].Type);
        Assert.Equal(200.00m, result.Rows[3].Amount);
        Assert.Equal(CompanyTransactionTypes.Expense, result.Rows[4].Type);
        Assert.Equal(200.00m, result.Rows[4].Amount);
        Assert.Equal(CompanyTransactionTypes.Expense, result.Rows[5].Type);
        Assert.Equal(200.00m, result.Rows[5].Amount);

        // 两边都有金额仍然报错（占位符修复不影响该规则）
        var both = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes(
            "交易日期,收入,支出\n2026-01-05,100.00,50.00\n"));
        Assert.Empty(both.Rows);
        Assert.Contains("收入与支出同时有金额", Assert.Single(both.Errors).Message);

        // 单列金额里的占位符按"无金额"报错，而不是"无法识别"
        var single = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes(
            "日期,金额\n2026-02-01,-\n"));
        Assert.Empty(single.Rows);
        Assert.Contains("金额为空或为 0", Assert.Single(single.Errors).Message);
    }

    [Fact]
    public void Parse_SignedSingleAmountWithoutDirection()
    {
        var csv = """
            日期,对方,备注,金额
            2026-02-01,某客户,货款,500.00
            2026-02-02,某供应商,采购,-300.50
            """;

        var result = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes(csv));

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(CompanyTransactionTypes.Income, result.Rows[0].Type);
        Assert.Equal(500.00m, result.Rows[0].Amount);
        Assert.Equal(CompanyTransactionTypes.Expense, result.Rows[1].Type);
        Assert.Equal(300.50m, result.Rows[1].Amount);
    }

    [Fact]
    public void Parse_RoundsAmountsToCents_AndRejectsZeroAfterRounding()
    {
        var csv = """
            日期,对方,备注,金额
            2026-02-01,某客户,货款,12.345
            2026-02-02,某供应商,采购,-0.005
            """;

        var result = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes(csv));

        Assert.Empty(result.Errors);
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(12.35m, result.Rows[0].Amount);
        Assert.Equal(0.01m, result.Rows[1].Amount);
        Assert.Equal(CompanyTransactionTypes.Expense, result.Rows[1].Type);

        var tiny = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes("日期,金额\n2026-02-01,0.004\n"));
        Assert.Empty(tiny.Rows);
        Assert.Contains("金额不能为 0", Assert.Single(tiny.Errors).Message);
    }

    [Fact]
    public void Parse_CollectsRowErrors_WithLineNumbers()
    {
        var csv = """
            交易日期,交易金额,借贷标志,对方户名
            abc,100,借,某甲

            2026-03-01,abc,借,某乙
            2026-03-01,100,未知,某丙
            2026-03-01,0,借,某丁
            2026-03-01,50,,某戊
            """;

        var result = BankStatementCsvParser.Parse(Encoding.UTF8.GetBytes(csv));

        Assert.Empty(result.Rows);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(5, result.Errors.Count);
        Assert.Equal([2, 4, 5, 6, 7], result.Errors.Select(e => e.LineNumber).ToArray());
        Assert.Contains("日期无法识别", result.Errors[0].Message);
        Assert.Contains("金额无法识别", result.Errors[1].Message);
        Assert.Contains("收支方向无法识别", result.Errors[2].Message);
        Assert.Contains("金额不能为 0", result.Errors[3].Message);
        Assert.Contains("方向列为空", result.Errors[4].Message);
    }

    [Fact]
    public void Parse_RejectsInvalidFiles()
    {
        Assert.Contains("CSV 文件为空",
            Assert.Throws<ArgumentException>(() => BankStatementCsvParser.Parse([])).Message);

        var noHeader = Encoding.UTF8.GetBytes("hello,world\n1,2\n");
        Assert.Contains("未识别到表头",
            Assert.Throws<ArgumentException>(() => BankStatementCsvParser.Parse(noHeader)).Message);

        var tooLarge = new byte[BankStatementCsvParser.MaxCsvBytes + 1];
        Assert.Contains("文件过大",
            Assert.Throws<ArgumentException>(() => BankStatementCsvParser.Parse(tooLarge)).Message);

        var tooManyRows = new StringBuilder("交易日期,收入,支出\n");
        for (var i = 0; i < BankStatementCsvParser.MaxRows + 1; i++)
            tooManyRows.Append("2026-01-05,10.00,\n");
        Assert.Contains("数据行过多",
            Assert.Throws<ArgumentException>(() => BankStatementCsvParser.Parse(
                Encoding.UTF8.GetBytes(tooManyRows.ToString()))).Message);
    }

    [Fact]
    public void SuggestCategory_And_RequiresInvoice_Heuristics()
    {
        Assert.Equal("利息收入", BankStatementCsvParser.SuggestCategory("income", "某银行", "结息"));
        Assert.False(BankStatementCsvParser.SuggestRequiresInvoice("利息收入"));
        Assert.Equal("政府补贴", BankStatementCsvParser.SuggestCategory("income", "某局", "财政补贴"));
        Assert.Equal("主营业务收入", BankStatementCsvParser.SuggestCategory("income", "某客户", "货款"));

        Assert.Equal("银行手续费", BankStatementCsvParser.SuggestCategory("expense", "某银行", "账户管理费"));
        Assert.False(BankStatementCsvParser.SuggestRequiresInvoice("银行手续费"));
        Assert.Equal("工资社保", BankStatementCsvParser.SuggestCategory("expense", "社保中心", "社保缴费"));
        Assert.False(BankStatementCsvParser.SuggestRequiresInvoice("工资社保"));
        Assert.Equal("税费", BankStatementCsvParser.SuggestCategory("expense", "税务局", "增值税"));
        Assert.False(BankStatementCsvParser.SuggestRequiresInvoice("税费"));
        Assert.Equal("云服务与软件", BankStatementCsvParser.SuggestCategory("expense", "阿里云", "云服务器续费"));
        Assert.True(BankStatementCsvParser.SuggestRequiresInvoice("云服务与软件"));
        Assert.Equal("差旅费", BankStatementCsvParser.SuggestCategory("expense", "某航空", "机票"));
        Assert.Equal("房租物业", BankStatementCsvParser.SuggestCategory("expense", "某物业", "物业费"));
        Assert.Equal("其他支出", BankStatementCsvParser.SuggestCategory("expense", "某商店", "日用品"));
        Assert.True(BankStatementCsvParser.SuggestRequiresInvoice("其他支出"));

        Assert.False(CompanyAccountingCategories.SuggestRequiresInvoice("利息收入"));
        Assert.False(CompanyAccountingCategories.SuggestRequiresInvoice("银行手续费"));
        Assert.False(CompanyAccountingCategories.SuggestRequiresInvoice("税费"));
        Assert.False(CompanyAccountingCategories.SuggestRequiresInvoice("工资社保"));
        Assert.False(CompanyAccountingCategories.SuggestRequiresInvoice(CompanyAccountingCategories.Transfer));
        Assert.True(CompanyAccountingCategories.SuggestRequiresInvoice("主营业务收入"));
        Assert.True(CompanyAccountingCategories.SuggestRequiresInvoice("其他支出"));
    }

    [Fact]
    public void ImportHash_DistinguishesOccurrencesAccountsAndAmounts()
    {
        var account = Guid.NewGuid();
        var date = new DateTime(2026, 1, 5);
        var h1 = BankStatementCsvParser.ComputeImportHash(account, date, CompanyTransactionTypes.Expense, 10m, "某咖啡", "咖啡", 1);
        var h1Again = BankStatementCsvParser.ComputeImportHash(account, date, CompanyTransactionTypes.Expense, 10.00m, "某咖啡", "咖啡", 1);
        var h2 = BankStatementCsvParser.ComputeImportHash(account, date, CompanyTransactionTypes.Expense, 10m, "某咖啡", "咖啡", 2);
        var otherAccount = BankStatementCsvParser.ComputeImportHash(Guid.NewGuid(), date, CompanyTransactionTypes.Expense, 10m, "某咖啡", "咖啡", 1);
        var otherAmount = BankStatementCsvParser.ComputeImportHash(account, date, CompanyTransactionTypes.Expense, 10.01m, "某咖啡", "咖啡", 1);
        var otherType = BankStatementCsvParser.ComputeImportHash(account, date, CompanyTransactionTypes.Income, 10m, "某咖啡", "咖啡", 1);

        Assert.Equal(64, h1.Length);
        Assert.Equal(h1, h1Again);
        Assert.NotEqual(h1, h2);
        Assert.NotEqual(h1, otherAccount);
        Assert.NotEqual(h1, otherAmount);
        Assert.NotEqual(h1, otherType);
    }

    // ---------------- 服务：预览 ----------------

    [Fact]
    public async Task Preview_ValidatesAccountAndContent()
    {
        var account = await CreateBankAccountAsync();
        var b64 = ToBase64(SimpleBankCsv);

        var empty = await Assert.ThrowsAsync<ArgumentException>(() => Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = "", AccountId = account.Id
        }));
        Assert.Contains("请先选择", empty.Message);

        var badBase64 = await Assert.ThrowsAsync<ArgumentException>(() => Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = "not-base64!!", AccountId = account.Id
        }));
        Assert.Contains("Base64", badBase64.Message);

        var noAccount = await Assert.ThrowsAsync<ArgumentException>(() => Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = b64, AccountId = Guid.Empty
        }));
        Assert.Contains("请选择导入到的资金账户", noAccount.Message);

        var missingAccount = await Assert.ThrowsAsync<ArgumentException>(() => Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = b64, AccountId = Guid.NewGuid()
        }));
        Assert.Contains("指定的资金账户不存在", missingAccount.Message);

        var badHeader = await Assert.ThrowsAsync<ArgumentException>(() => Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64("hello,world\n1,2\n"), AccountId = account.Id
        }));
        Assert.Contains("未识别到表头", badHeader.Message);
    }

    [Fact]
    public async Task Preview_BuildsRowsSummariesAndSuggestions()
    {
        var account = await CreateBankAccountAsync();
        var preview = await Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            FileName = @"C:\Users\me\Downloads\bank-2026-01.csv",
            ContentBase64 = ToBase64(SimpleBankCsv),
            AccountId = account.Id
        });

        Assert.Equal("bank-2026-01.csv", preview.FileName);
        Assert.Empty(preview.Errors);
        Assert.Equal(3, preview.Rows.Count);
        Assert.Equal(3, preview.TotalRows);
        Assert.Equal(0, preview.SkippedCount);
        Assert.Equal(0, preview.DuplicateCount);
        Assert.Equal(1000m, preview.IncomeAmount);
        Assert.Equal(250.50m, preview.ExpenseAmount);
        Assert.All(preview.Rows, r => Assert.False(r.IsDuplicate));

        var income = preview.Rows[0];
        Assert.Equal(2, income.LineNumber);
        Assert.Equal(new DateTime(2026, 1, 5), income.Date);
        Assert.Equal(CompanyTransactionTypes.Income, income.Type);
        Assert.Equal("主营业务收入", income.SuggestedCategory);
        Assert.True(income.SuggestedRequiresInvoice);

        var cloud = preview.Rows[1];
        Assert.Equal("云服务与软件", cloud.SuggestedCategory);
        Assert.True(cloud.SuggestedRequiresInvoice);
        Assert.Equal("某云服务", cloud.Counterparty);
        Assert.Equal("云服务器续费", cloud.Note);

        var bankFee = preview.Rows[2];
        Assert.Equal("银行手续费", bankFee.SuggestedCategory);
        Assert.False(bankFee.SuggestedRequiresInvoice);
    }

    [Fact]
    public async Task Preview_AndCommit_UseCsvCategory_AndKeepSummaryAndRemark()
    {
        const string csv = """
            日期,对方户名,摘要,备注,分类,金额,方向
            2026-10-21,客户B,服务费摘要,服务费备注,自定义分类X,123.45,收入
            2026-10-22,供应商C,采购摘要,采购备注,自定义分类Y,67.89,支出
            """;
        var account = await CreateBankAccountAsync();

        var preview = await Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64(csv),
            AccountId = account.Id
        });

        Assert.Empty(preview.Errors);
        Assert.Equal(2, preview.Rows.Count);
        Assert.Equal("服务费摘要；服务费备注", preview.Rows[0].Note);
        Assert.Equal("自定义分类X", preview.Rows[0].SuggestedCategory);
        Assert.Equal("采购摘要；采购备注", preview.Rows[1].Note);
        Assert.Equal("自定义分类Y", preview.Rows[1].SuggestedCategory);

        var committed = await Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            ContentBase64 = ToBase64(csv),
            AccountId = account.Id,
            SelectedLineNumbers = [2, 3]
        });
        Assert.Equal(2, committed.ImportedCount);

        var transactions = await Svc.GetTransactionsAsync();
        var income = transactions.Single(t => t.Counterparty == "客户B");
        Assert.Equal("自定义分类X", income.Category);
        Assert.Equal("服务费摘要；服务费备注", income.Note);
        var expense = transactions.Single(t => t.Counterparty == "供应商C");
        Assert.Equal("自定义分类Y", expense.Category);
        Assert.Equal("采购摘要；采购备注", expense.Note);

        var again = await Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64(csv),
            AccountId = account.Id
        });
        Assert.Equal(2, again.DuplicateCount);
    }

    // ---------------- 服务：确认导入 ----------------

    [Fact]
    public async Task Commit_ImportsSelectedRowsWithOverrides_AndUpdatesBalances()
    {
        var account = await CreateBankAccountAsync(opening: 1000m);

        var result = await Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            FileName = "bank.csv",
            ContentBase64 = ToBase64(SimpleBankCsv),
            AccountId = account.Id,
            IncomeCategory = "主营业务收入",
            ExpenseCategory = "外包服务",
            RequiresInvoice = true,
            SelectedLineNumbers = [2, 3, 4],
            Overrides =
            [
                new CompanyBankImportRowOverride { LineNumber = 2, Category = "其他业务收入", RequiresInvoice = false },
                new CompanyBankImportRowOverride { LineNumber = 4, Category = "银行手续费", RequiresInvoice = false }
            ]
        });

        Assert.Equal(3, result.ImportedCount);
        Assert.Equal(0, result.SkippedDuplicateCount);
        Assert.Equal(1000m, result.IncomeAmount);
        Assert.Equal(250.50m, result.ExpenseAmount);

        var transactions = await Svc.GetTransactionsAsync(2026, 1);
        Assert.Equal(3, transactions.Count);
        Assert.All(transactions, t => Assert.Equal(account.Id, t.AccountId));

        var income = transactions.Single(t => t.Type == CompanyTransactionTypes.Income);
        Assert.Equal(1000m, income.Amount);
        Assert.Equal("其他业务收入", income.Category);
        Assert.False(income.RequiresInvoice);
        Assert.Equal("某客户", income.Counterparty);
        Assert.Equal("货款", income.Note);

        var cloud = transactions.Single(t => t.Counterparty == "某云服务");
        Assert.Equal(CompanyTransactionTypes.Expense, cloud.Type);
        Assert.Equal(200m, cloud.Amount);
        Assert.Equal("外包服务", cloud.Category);
        Assert.True(cloud.RequiresInvoice);
        Assert.Equal("云服务器续费", cloud.Note);

        var fee = transactions.Single(t => t.Counterparty == "某银行");
        Assert.Equal(50.50m, fee.Amount);
        Assert.Equal("银行手续费", fee.Category);
        Assert.False(fee.RequiresInvoice);

        var summary = await Svc.GetSummaryAsync(2026, 1);
        Assert.Equal(1000m, summary.PeriodIncome);
        Assert.Equal(250.50m, summary.PeriodExpense);
        Assert.Equal(0, summary.PendingInvoices.UninvoicedIncomeCount);
        Assert.Equal(1, summary.PendingInvoices.MissingExpenseInvoiceCount);

        var refreshed = (await Svc.GetAccountsAsync()).Single(a => a.Id == account.Id);
        Assert.Equal(1749.50m, refreshed.Balance);

        using var db = _host.CreateDb();
        var hashes = db.CompanyTransactions.Where(t => t.BookId == account.BookId)
            .Select(t => t.ImportHash).ToList();
        Assert.Equal(3, hashes.Count);
        Assert.All(hashes, h => Assert.False(string.IsNullOrWhiteSpace(h)));
        Assert.Equal(3, hashes.Distinct().Count());
    }

    [Fact]
    public async Task ReImport_MarksAndSkipsDuplicates()
    {
        var account = await CreateBankAccountAsync();
        var request = new CompanyBankImportCommitRequest
        {
            ContentBase64 = ToBase64(SimpleBankCsv),
            AccountId = account.Id,
            SelectedLineNumbers = [2, 3, 4]
        };
        var first = await Svc.CommitBankImportAsync(request);
        Assert.Equal(3, first.ImportedCount);

        var preview = await Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64(SimpleBankCsv),
            AccountId = account.Id
        });
        Assert.Equal(3, preview.DuplicateCount);
        Assert.All(preview.Rows, r => Assert.True(r.IsDuplicate));
        Assert.Equal(3, preview.TotalRows);
        Assert.Equal(0, preview.SkippedCount);
        Assert.Empty(preview.Errors);

        var second = await Svc.CommitBankImportAsync(request);
        Assert.Equal(0, second.ImportedCount);
        Assert.Equal(3, second.SkippedDuplicateCount);
        Assert.Equal(0m, second.IncomeAmount);
        Assert.Equal(0m, second.ExpenseAmount);
        Assert.Equal(3, (await Svc.GetTransactionsAsync()).Count);
    }

    [Fact]
    public async Task IdenticalRows_AreDistinctByOccurrence_AndPartialSelectionIsStable()
    {
        const string csv = """
            交易日期,支出,对方户名,摘要
            2026-01-05,10.00,某咖啡,咖啡
            2026-01-05,10.00,某咖啡,咖啡
            2026-01-06,20.00,某云,云服务
            """;
        var account = await CreateBankAccountAsync();

        // 只导入第二笔相同流水（第 3 行 = 同键 occurrence 2）
        var first = await Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            ContentBase64 = ToBase64(csv),
            AccountId = account.Id,
            SelectedLineNumbers = [3]
        });
        Assert.Equal(1, first.ImportedCount);
        Assert.Equal(10m, first.ExpenseAmount);

        var preview = await Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64(csv),
            AccountId = account.Id
        });
        Assert.Equal(3, preview.Rows.Count);
        Assert.False(preview.Rows[0].IsDuplicate);
        Assert.True(preview.Rows[1].IsDuplicate);
        Assert.False(preview.Rows[2].IsDuplicate);
        Assert.Equal(1, preview.DuplicateCount);

        // 再把 2、3、4 行都勾上：第 2 行补进来，第 3 行判重跳过，第 4 行导入
        var second = await Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            ContentBase64 = ToBase64(csv),
            AccountId = account.Id,
            SelectedLineNumbers = [2, 3, 4]
        });
        Assert.Equal(2, second.ImportedCount);
        Assert.Equal(1, second.SkippedDuplicateCount);
        Assert.Equal(30m, second.ExpenseAmount);

        var transactions = await Svc.GetTransactionsAsync();
        Assert.Equal(3, transactions.Count);
        Assert.Equal(2, transactions.Count(t => t.Counterparty == "某咖啡" && t.Amount == 10m));
        Assert.Equal(1, transactions.Count(t => t.Counterparty == "某云" && t.Amount == 20m));
    }

    [Fact]
    public async Task Commit_ValidatesSelectionAndStaleLines()
    {
        var account = await CreateBankAccountAsync();
        var b64 = ToBase64(SimpleBankCsv);

        var empty = await Assert.ThrowsAsync<ArgumentException>(() => Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            ContentBase64 = b64, AccountId = account.Id, SelectedLineNumbers = []
        }));
        Assert.Contains("至少勾选", empty.Message);

        var noAccount = await Assert.ThrowsAsync<ArgumentException>(() => Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            ContentBase64 = b64, AccountId = Guid.Empty, SelectedLineNumbers = [2]
        }));
        Assert.Contains("请选择导入到的资金账户", noAccount.Message);

        var stale = await Assert.ThrowsAsync<ArgumentException>(() => Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            ContentBase64 = b64, AccountId = account.Id, SelectedLineNumbers = [2, 99]
        }));
        Assert.Contains("第 99 行不在可导入流水中", stale.Message);

        // 解析出错的行也不可选
        var csvWithError = """
            交易日期,交易金额,借贷标志,对方户名
            2026-01-05,100,借,某甲
            2026-01-06,abc,借,某乙
            """;
        var errLine = await Assert.ThrowsAsync<ArgumentException>(() => Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            ContentBase64 = ToBase64(csvWithError), AccountId = account.Id, SelectedLineNumbers = [3]
        }));
        Assert.Contains("第 3 行不在可导入流水中", errLine.Message);

        Assert.Empty(await Svc.GetTransactionsAsync());
    }

    [Fact]
    public async Task EditedImportedTransaction_KeepsHash_AndManualRowsDoNotBlockImport()
    {
        var account = await CreateBankAccountAsync();
        var csv = """
            交易日期,收入,支出,对方户名,摘要
            2026-01-05,"1,000.00",,某客户,货款
            """;

        // 先手工记一笔同日期 / 金额 / 对方 / 备注：没有 ImportHash，不影响导入判重
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 1000m,
            Date = new DateTime(2026, 1, 5),
            Category = "主营业务收入",
            Counterparty = "某客户",
            Note = "货款",
            AccountId = account.Id
        });
        var preview = await Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64(csv), AccountId = account.Id
        });
        Assert.False(preview.Rows[0].IsDuplicate);

        var committed = await Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            ContentBase64 = ToBase64(csv), AccountId = account.Id, SelectedLineNumbers = [2]
        });
        Assert.Equal(1, committed.ImportedCount);

        // 导入后编辑分类 / 备注：指纹不变，再次预览仍是重复
        Guid importedId;
        using (var db = _host.CreateDb())
        {
            importedId = db.CompanyTransactions.AsNoTracking().Single(t => t.ImportHash != null).Id;
        }
        await Svc.UpdateTransactionAsync(importedId, new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 1000m,
            Date = new DateTime(2026, 1, 5),
            Category = "其他业务收入",
            Counterparty = "某客户",
            Note = "已核对",
            RequiresInvoice = false,
            AccountId = account.Id
        });

        var after = await Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64(csv), AccountId = account.Id
        });
        Assert.True(after.Rows[0].IsDuplicate);

        using var checkDb = _host.CreateDb();
        var stillImported = checkDb.CompanyTransactions.AsNoTracking().Single(t => t.ImportHash != null);
        Assert.Equal("其他业务收入", stillImported.Category);
        Assert.Equal("已核对", stillImported.Note);
        Assert.NotNull(stillImported.ImportHash);
    }

    [Fact]
    public async Task BookIsolation_PreviewUsesActiveBookAndAccount()
    {
        var accountA = await CreateBankAccountAsync("对公银行A");
        var committed = await Svc.CommitBankImportAsync(new CompanyBankImportCommitRequest
        {
            ContentBase64 = ToBase64(SimpleBankCsv), AccountId = accountA.Id, SelectedLineNumbers = [2, 3, 4]
        });
        Assert.Equal(3, committed.ImportedCount);

        var bookB = await Svc.CreateBookAsync(new CompanyBookCreateRequest { Name = "副业账套" });
        await Svc.ActivateBookAsync(bookB.Id);
        var accountB = await CreateBankAccountAsync("对公银行B");

        // 当前账套是 B，A 账套的账户不可用
        var wrongAccount = await Assert.ThrowsAsync<ArgumentException>(() => Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64(SimpleBankCsv), AccountId = accountA.Id
        }));
        Assert.Contains("指定的资金账户不存在", wrongAccount.Message);

        // B 账套自己的账户：同一份文件不算重复
        var previewB = await Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64(SimpleBankCsv), AccountId = accountB.Id
        });
        Assert.Equal(0, previewB.DuplicateCount);
        Assert.All(previewB.Rows, r => Assert.False(r.IsDuplicate));

        // 切回 A：仍是已导入（B 账套的导入不影响 A）
        await Svc.ActivateBookAsync(accountA.BookId);
        var previewA = await Svc.PreviewBankImportAsync(new CompanyBankImportPreviewRequest
        {
            ContentBase64 = ToBase64(SimpleBankCsv), AccountId = accountA.Id
        });
        Assert.Equal(3, previewA.DuplicateCount);
    }

    // ---------------- 辅助 ----------------

    private static string ToBase64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private async Task<CompanyAccountDto> CreateBankAccountAsync(string name = "对公银行", decimal opening = 0m)
        => await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = name,
            Kind = CompanyAccountKinds.Bank,
            OpeningBalance = opening
        });
}
