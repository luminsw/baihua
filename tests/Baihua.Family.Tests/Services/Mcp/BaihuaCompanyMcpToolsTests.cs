using System.Text.Json;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Core.Services;
using Baihua.Family.Tests.Helpers;
using Baihua.Family.Tests.Services.Studio;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Baihua.Modules.Family.Services.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Xunit;

namespace Baihua.Family.Tests.Services.Mcp;

/// <summary>
/// 百花 MCP 公司记账工具（供 Agent 查一人公司账本）：
/// ① 工具注册名齐全；② baihua_company_summary 汇总/分类/余额/待票计数；
/// ③ baihua_company_list_transactions 筛选/limit/错误入参；④ baihua_company_add_transaction 新增与账户名解析；
/// ⑤ baihua_company_invoices 发票列表 + 待办摘要；⑥ baihua_company_tax_estimate 估算 + 免责提示。
/// 电子发票原件与转记账工具见 BaihuaCompanyInvoiceMcpToolsTests。
/// </summary>
public class BaihuaCompanyMcpToolsTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private readonly CompanyInvoiceOcrService _ocr;
    private CompanyAccountingService Svc => _host.Service;
    private BaihuaCompanyTools Tools => new(_host.Service, _ocr);

    public BaihuaCompanyMcpToolsTests()
    {
        var options = new ComfyStudioOptions { MlxVisionUrl = "" };
        var vision = new ComfyStudioVisionClient(
            new StubHttpClientFactory(new StubHttpHandler()),
            NullLogger<ComfyStudioVisionClient>.Instance,
            Options.Create(options));
        _ocr = new CompanyInvoiceOcrService(
            vision, NullLogger<CompanyInvoiceOcrService>.Instance, Options.Create(options));
    }

    public void Dispose() => _host.Dispose();

    private static async Task<JsonElement> ParseAsync(Task<string> task)
    {
        using var doc = JsonDocument.Parse(await task);
        return doc.RootElement.Clone();
    }

    [Fact]
    public void ToolAttributes_ExposeExpectedTools()
    {
        var names = typeof(BaihuaCompanyTools).GetMethods()
            .SelectMany(m => m.GetCustomAttributes(typeof(McpServerToolAttribute), false))
            .Cast<McpServerToolAttribute>()
            .Select(a => a.Name ?? "")
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                "baihua_company_add_transaction",
                "baihua_company_convert_invoice_to_transaction",
                "baihua_company_delete_invoice_attachment",
                "baihua_company_invoice_attachment",
                "baihua_company_invoice_transaction_suggestions",
                "baihua_company_invoices",
                "baihua_company_list_transactions",
                "baihua_company_recognize_invoice",
                "baihua_company_summary",
                "baihua_company_tax_estimate",
                "baihua_company_upload_invoice_attachment"
            ],
            names);
    }

    [Fact]
    public async Task Summary_ReturnsPeriodTotalsCategoriesAccountsAndPendingCounts()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = "对公账户", Kind = CompanyAccountKinds.Bank, OpeningBalance = 500m
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 1000m, Date = new DateTime(2026, 4, 8),
            Category = "主营业务收入", AccountId = bank.Id, RequiresInvoice = true
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense, Amount = 300m, Date = new DateTime(2026, 4, 12),
            Category = "云服务与软件", AccountId = bank.Id, RequiresInvoice = true
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense, Amount = 999m, Date = new DateTime(2026, 5, 1),
            Category = "差旅费", RequiresInvoice = false
        });

        var root = await ParseAsync(Tools.Summary(year: 2026, month: 4));
        Assert.True(root.GetProperty("ok").GetBoolean());
        var s = root.GetProperty("summary");
        Assert.Equal(2026, s.GetProperty("year").GetInt32());
        Assert.Equal(4, s.GetProperty("month").GetInt32());
        Assert.Equal(1000m, s.GetProperty("periodIncome").GetDecimal());
        Assert.Equal(300m, s.GetProperty("periodExpense").GetDecimal());
        Assert.Equal(700m, s.GetProperty("periodBalance").GetDecimal());
        Assert.Equal(1000m, s.GetProperty("ytdIncome").GetDecimal());
        Assert.Equal(1299m, s.GetProperty("ytdExpense").GetDecimal());
        Assert.Equal(-299m, s.GetProperty("ytdBalance").GetDecimal());

        var expenseStats = s.GetProperty("expenseCategoryStats").EnumerateArray().ToList();
        Assert.Single(expenseStats);
        Assert.Equal("云服务与软件", expenseStats[0].GetProperty("category").GetString());
        Assert.Equal(300m, expenseStats[0].GetProperty("amount").GetDecimal());

        var accounts = s.GetProperty("accountBalances").EnumerateArray().ToList();
        Assert.Single(accounts);
        Assert.Equal("对公账户", accounts[0].GetProperty("name").GetString());
        Assert.Equal(1200m, accounts[0].GetProperty("balance").GetDecimal()); // 期初 500 + 收入 1000 − 支出 300

        var pending = s.GetProperty("pendingInvoices");
        Assert.Equal(1, pending.GetProperty("uninvoicedIncomeCount").GetInt32());
        Assert.Equal(1000m, pending.GetProperty("uninvoicedIncomeAmount").GetDecimal());
        Assert.Equal(1, pending.GetProperty("missingExpenseInvoiceCount").GetInt32());
        Assert.Equal(300m, pending.GetProperty("missingExpenseInvoiceAmount").GetDecimal());
    }

    [Fact]
    public async Task Summary_SupportsQuarterAndReportsValidationErrors()
    {
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 200m, Date = new DateTime(2026, 5, 10),
            Category = "主营业务收入", RequiresInvoice = false
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense, Amount = 50m, Date = new DateTime(2026, 6, 1),
            Category = "办公费", RequiresInvoice = false
        });

        var quarterRoot = await ParseAsync(Tools.Summary(year: 2026, quarter: 2));
        Assert.True(quarterRoot.GetProperty("ok").GetBoolean());
        var s = quarterRoot.GetProperty("summary");
        Assert.Equal(2, s.GetProperty("quarter").GetInt32());
        Assert.Equal(JsonValueKind.Null, s.GetProperty("month").ValueKind);
        Assert.Equal(200m, s.GetProperty("periodIncome").GetDecimal());
        Assert.Equal(50m, s.GetProperty("periodExpense").GetDecimal());

        // 不传参数默认今年/本月
        var current = await ParseAsync(Tools.Summary());
        Assert.True(current.GetProperty("ok").GetBoolean());
        Assert.Equal(DateTime.Today.Year, current.GetProperty("summary").GetProperty("year").GetInt32());
        Assert.Equal(DateTime.Today.Month, current.GetProperty("summary").GetProperty("month").GetInt32());

        var badMonth = await ParseAsync(Tools.Summary(month: 13));
        Assert.False(badMonth.GetProperty("ok").GetBoolean());
        Assert.Contains("月份", badMonth.GetProperty("error").GetString());

        var both = await ParseAsync(Tools.Summary(month: 4, quarter: 2));
        Assert.False(both.GetProperty("ok").GetBoolean());
        Assert.Contains("不能同时", both.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ListTransactions_ReturnsFilteredAndLimitedRows()
    {
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 100m, Date = new DateTime(2026, 4, 3),
            Category = "主营业务收入", Counterparty = "客户甲"
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense, Amount = 30m, Date = new DateTime(2026, 4, 5),
            Category = "云服务与软件", Note = "云服务器续费"
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense, Amount = 20m, Date = new DateTime(2026, 5, 1),
            Category = "办公费"
        });

        // limit 生效：日期倒序取前 2 条，total 保留匹配总数
        var limited = await ParseAsync(Tools.ListTransactions(limit: 2));
        Assert.True(limited.GetProperty("ok").GetBoolean());
        Assert.Equal(3, limited.GetProperty("total").GetInt32());
        Assert.Equal(2, limited.GetProperty("returned").GetInt32());
        Assert.True(limited.GetProperty("truncated").GetBoolean());
        var rows = limited.GetProperty("transactions").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal("办公费", rows[0].GetProperty("category").GetString());

        // year + month + type
        var aprilExpense = await ParseAsync(Tools.ListTransactions(year: 2026, month: 4, type: "expense"));
        Assert.True(aprilExpense.GetProperty("ok").GetBoolean());
        Assert.Equal(1, aprilExpense.GetProperty("total").GetInt32());
        Assert.False(aprilExpense.GetProperty("truncated").GetBoolean());
        Assert.Equal("云服务与软件", aprilExpense.GetProperty("transactions")[0].GetProperty("category").GetString());

        // keyword 命中备注
        var byNote = await ParseAsync(Tools.ListTransactions(keyword: "续费"));
        Assert.Equal(1, byNote.GetProperty("total").GetInt32());
        Assert.Equal(30m, byNote.GetProperty("transactions")[0].GetProperty("amount").GetDecimal());

        // 错误入参：非法 type
        var badType = await ParseAsync(Tools.ListTransactions(type: "refund"));
        Assert.False(badType.GetProperty("ok").GetBoolean());
        Assert.Contains("income / expense / transfer", badType.GetProperty("error").GetString());

        // month 可单独传，默认按当年查询
        var currentMonthTx = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 88m,
            Date = new DateTime(DateTime.Today.Year, 4, 20),
            Category = "其他业务收入", Note = "按月份查询"
        });
        var monthOnly = await ParseAsync(Tools.ListTransactions(month: 4));
        Assert.True(monthOnly.GetProperty("ok").GetBoolean());
        var monthRows = monthOnly.GetProperty("transactions").EnumerateArray().ToList();
        Assert.Contains(monthRows, r => r.GetProperty("id").GetGuid() == currentMonthTx.Id);
    }

    [Fact]
    public async Task AddTransaction_CreatesIncomeAndExpenseWithAccountResolution()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest
        {
            Name = "对公账户", Kind = CompanyAccountKinds.Bank
        });

        var incomeRoot = await ParseAsync(Tools.AddTransaction(
            type: "income", amount: 113m, category: "主营业务收入", date: "2026-04-03",
            counterparty: "客户甲", account: "对公账户", note: "首笔收入"));
        Assert.True(incomeRoot.GetProperty("ok").GetBoolean());
        var tx = incomeRoot.GetProperty("transaction");
        Assert.Equal("income", tx.GetProperty("type").GetString());
        Assert.Equal(113m, tx.GetProperty("amount").GetDecimal());
        Assert.StartsWith("2026-04-03", tx.GetProperty("date").GetString());
        Assert.Equal("主营业务收入", tx.GetProperty("category").GetString());
        Assert.Equal("客户甲", tx.GetProperty("counterparty").GetString());
        Assert.Equal(bank.Id, tx.GetProperty("accountId").GetGuid());
        Assert.Equal("对公账户", tx.GetProperty("accountName").GetString());
        Assert.True(tx.GetProperty("requiresInvoice").GetBoolean());
        Assert.False(tx.GetProperty("hasLinkedInvoice").GetBoolean());
        Assert.Equal("首笔收入", tx.GetProperty("note").GetString());

        // 默认值：日期今天、requires_invoice 默认 true（此处传 false）、不挂账户
        var expenseRoot = await ParseAsync(Tools.AddTransaction(
            type: "expense", amount: 20m, category: "办公费", requires_invoice: false));
        Assert.True(expenseRoot.GetProperty("ok").GetBoolean());
        var exp = expenseRoot.GetProperty("transaction");
        Assert.Equal("expense", exp.GetProperty("type").GetString());
        Assert.StartsWith(DateTime.Today.ToString("yyyy-MM-dd"), exp.GetProperty("date").GetString());
        Assert.False(exp.GetProperty("requiresInvoice").GetBoolean());
        Assert.Equal(JsonValueKind.Null, exp.GetProperty("accountId").ValueKind);

        var stored = await Svc.GetTransactionsAsync();
        Assert.Equal(2, stored.Count);

        // 未知账户：ok=false 且提示当前可用账户
        var unknown = await ParseAsync(Tools.AddTransaction(
            type: "expense", amount: 10m, category: "办公费", account: "不存在的账户"));
        Assert.False(unknown.GetProperty("ok").GetBoolean());
        var unknownError = unknown.GetProperty("error").GetString()!;
        Assert.Contains("账户不存在", unknownError);
        Assert.Contains("对公账户", unknownError);

        // 不支持通过 MCP 记内部转账
        var transfer = await ParseAsync(Tools.AddTransaction(type: "transfer", amount: 10m, category: "内部转账"));
        Assert.False(transfer.GetProperty("ok").GetBoolean());
        Assert.Contains("income", transfer.GetProperty("error").GetString());

        // 金额校验沿用服务层，异常转 ok=false
        var badAmount = await ParseAsync(Tools.AddTransaction(type: "income", amount: 0m, category: "主营业务收入"));
        Assert.False(badAmount.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(badAmount.GetProperty("error").GetString()));

        var badDate = await ParseAsync(Tools.AddTransaction(
            type: "income", amount: 10m, category: "主营业务收入", date: "not-a-date"));
        Assert.False(badDate.GetProperty("ok").GetBoolean());
        Assert.Contains("date", badDate.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Invoices_ReturnsListWithPendingSummary()
    {
        var linkedIncome = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 113m, Date = new DateTime(2026, 4, 5),
            Category = "主营业务收入", RequiresInvoice = true
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 50m, Date = new DateTime(2026, 4, 20),
            Category = "其他业务收入", RequiresInvoice = true
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense, Amount = 30m, Date = new DateTime(2026, 4, 22),
            Category = "云服务与软件", RequiresInvoice = true
        });
        await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Output, Kind = CompanyInvoiceKinds.General,
            Number = "INV-2026-1", IssueDate = new DateTime(2026, 4, 5),
            CounterpartyName = "客户甲", AmountExclTax = 100m, TaxRate = 0.13m,
            TransactionId = linkedIncome.Id
        });

        var root = await ParseAsync(Tools.Invoices(year: 2026, quarter: 2, direction: "output"));
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(1, root.GetProperty("count").GetInt32());
        var invoices = root.GetProperty("invoices").EnumerateArray().ToList();
        Assert.Single(invoices);
        Assert.Equal("INV-2026-1", invoices[0].GetProperty("number").GetString());
        Assert.Equal("output", invoices[0].GetProperty("direction").GetString());
        Assert.Equal(113m, invoices[0].GetProperty("totalAmount").GetDecimal());

        var pendingSummary = root.GetProperty("pendingSummary");
        Assert.Equal(1, pendingSummary.GetProperty("uninvoicedIncomeCount").GetInt32());
        Assert.Equal(50m, pendingSummary.GetProperty("uninvoicedIncomeAmount").GetDecimal());
        Assert.Equal(1, pendingSummary.GetProperty("missingExpenseInvoiceCount").GetInt32());
        Assert.Equal(30m, pendingSummary.GetProperty("missingExpenseInvoiceAmount").GetDecimal());
        var pending = root.GetProperty("pending");
        Assert.Single(pending.GetProperty("uninvoicedIncomes").EnumerateArray());
        Assert.Single(pending.GetProperty("missingExpenseInvoices").EnumerateArray());

        // 进项筛选：本季没有进项票；待办摘要不随筛选/期间变化
        var inputRoot = await ParseAsync(Tools.Invoices(year: 2026, quarter: 2, direction: "input"));
        Assert.True(inputRoot.GetProperty("ok").GetBoolean());
        Assert.Equal(0, inputRoot.GetProperty("count").GetInt32());
        Assert.Equal(1, inputRoot.GetProperty("pendingSummary").GetProperty("uninvoicedIncomeCount").GetInt32());

        var bad = await ParseAsync(Tools.Invoices(direction: "both"));
        Assert.False(bad.GetProperty("ok").GetBoolean());
        Assert.Contains("output / input", bad.GetProperty("error").GetString());
    }

    [Fact]
    public async Task TaxEstimate_ReturnsEstimateWithDisclaimer()
    {
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 1000m, Date = new DateTime(2026, 4, 10),
            Category = "主营业务收入", RequiresInvoice = false
        });

        var root = await ParseAsync(Tools.TaxEstimate(year: 2026, quarter: 2));
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Contains("不构成申报依据", root.GetProperty("disclaimer").GetString());
        var est = root.GetProperty("estimate");
        Assert.Equal(2026, est.GetProperty("year").GetInt32());
        Assert.Equal(2, est.GetProperty("quarter").GetInt32());
        Assert.Equal(1000m, est.GetProperty("uninvoicedIncome").GetDecimal());
        Assert.Equal(50m, est.GetProperty("incomeTaxPayable").GetDecimal());
        Assert.Equal(50m, est.GetProperty("totalPayable").GetDecimal());
        Assert.Equal("small_scale", est.GetProperty("parameters").GetProperty("taxpayerType").GetString());
        var notes = est.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!).ToList();
        Assert.Contains(notes, n => n.Contains("不构成申报依据"));

        var bad = await ParseAsync(Tools.TaxEstimate(quarter: 5));
        Assert.False(bad.GetProperty("ok").GetBoolean());
        Assert.Contains("季度", bad.GetProperty("error").GetString());

        // 不传参数默认当前季度
        var current = await ParseAsync(Tools.TaxEstimate());
        Assert.True(current.GetProperty("ok").GetBoolean());
        Assert.Equal((DateTime.Today.Month - 1) / 3 + 1,
            current.GetProperty("estimate").GetProperty("quarter").GetInt32());
    }
}
