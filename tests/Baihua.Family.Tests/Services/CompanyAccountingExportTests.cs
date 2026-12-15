using System.Text;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Data.Entities;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I8：流水 / 发票 CSV 导出（BOM、RFC4180 转义、季度与日期区间、账套隔离）。</summary>
public class CompanyAccountingExportTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    // ---------------- 流水导出 ----------------

    [Fact]
    public async Task TransactionsExport_HasBomRfc4180EscapingAndExpectedColumns()
    {
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户", Kind = CompanyAccountKinds.Bank });
        var cash = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "备用金", Kind = CompanyAccountKinds.Cash });

        var linkedIncome = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 113m,
            Date = new DateTime(2026, 4, 3),
            Category = "主营业务收入",
            Counterparty = "客户, \"甲\"",
            AccountId = bank.Id,
            Note = "含逗号,引号和\n换行"
        });
        await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            Kind = CompanyInvoiceKinds.Special,
            Number = "EX-LINK-1",
            IssueDate = new DateTime(2026, 4, 3),
            CounterpartyName = "客户, \"甲\"",
            TaxRate = 0.13m,
            AmountExclTax = 100m,
            TransactionId = linkedIncome.Id
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 50m,
            Date = new DateTime(2026, 4, 10),
            Category = "其他业务收入",
            RequiresInvoice = false
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 30m,
            Date = new DateTime(2026, 4, 15),
            Category = "云服务与软件",
            AccountId = bank.Id,
            RequiresInvoice = true
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Transfer,
            Amount = 20m,
            Date = new DateTime(2026, 4, 20),
            AccountId = bank.Id,
            ToAccountId = cash.Id
        });

        var file = await Svc.ExportTransactionsCsvAsync(2026, 2);
        Assert.Equal("company-transactions-2026Q2.csv", file.FileName);
        Assert.True(file.Bytes.Length > 3);
        Assert.Equal(0xEF, file.Bytes[0]);
        Assert.Equal(0xBB, file.Bytes[1]);
        Assert.Equal(0xBF, file.Bytes[2]);

        var text = Encoding.UTF8.GetString(file.Bytes, 3, file.Bytes.Length - 3);
        Assert.EndsWith("\r\n", text);
        var rows = ParseCsv(text);
        Assert.Equal(5, rows.Count);
        Assert.Equal(["日期", "类型", "分类", "金额", "对方", "账户", "需票", "已关联发票", "备注"], rows[0]);

        // 含逗号 / 引号 / 换行的字段被引号包裹且引号翻倍（解析后原样还原）
        Assert.Equal(
            ["2026-04-03", "收入", "主营业务收入", "113.00", "客户, \"甲\"", "对公账户", "是", "是", "含逗号,引号和\n换行"],
            rows[1]);
        Assert.Contains("\"客户, \"\"甲\"\"\"", text);
        Assert.Contains("\"含逗号,引号和\n换行\"", text);

        // 空值导出为空字段；需票/关联标记为 否
        Assert.Equal(
            ["2026-04-10", "收入", "其他业务收入", "50.00", "", "", "否", "否", ""],
            rows[2]);
        Assert.Equal(
            ["2026-04-15", "支出", "云服务与软件", "30.00", "", "对公账户", "是", "否", ""],
            rows[3]);
        // 内部转账显示「转出→转入」，需票恒为否
        Assert.Equal(
            ["2026-04-20", "内部转账", "内部转账", "20.00", "", "对公账户→备用金", "否", "否", ""],
            rows[4]);
    }

    [Fact]
    public async Task TransactionsExport_SupportsQuarterDayRangeAndValidatesArguments()
    {
        foreach (var (date, amount) in new[]
                 {
                     (new DateTime(2026, 2, 10), 10m),
                     (new DateTime(2026, 3, 1), 20m),
                     (new DateTime(2026, 4, 1), 30m)
                 })
        {
            await Svc.CreateTransactionAsync(new CompanyTransactionRequest
            {
                Type = CompanyTransactionTypes.Income,
                Amount = amount,
                Date = date,
                Category = "主营业务收入"
            });
        }

        // 另一账套的数据不得出现在导出里
        using (var db = _host.CreateDb())
        {
            var other = new CompanyBook { Name = "其他账套", IsDefault = false, CompanyName = "" };
            db.CompanyBooks.Add(other);
            db.CompanyTransactions.Add(new CompanyTransaction
            {
                BookId = other.Id,
                Type = CompanyTransactionTypes.Income,
                Amount = 999m,
                Date = new DateTime(2026, 3, 5),
                Category = "主营业务收入",
                RequiresInvoice = true
            });
            db.SaveChanges();
        }

        static string[] Amounts(CompanyCsvExport file)
        {
            var text = Encoding.UTF8.GetString(file.Bytes, 3, file.Bytes.Length - 3);
            return ParseCsv(text).Skip(1).Select(r => r[3]).ToArray();
        }

        // from/to 日期区间（含首尾）
        var march = await Svc.ExportTransactionsCsvAsync(
            from: new DateTime(2026, 3, 1), to: new DateTime(2026, 3, 31));
        Assert.Equal("company-transactions-20260301-20260331.csv", march.FileName);
        Assert.Equal(["20.00"], Amounts(march));

        var sinceApril = await Svc.ExportTransactionsCsvAsync(from: new DateTime(2026, 4, 1));
        Assert.Equal("company-transactions-20260401-end.csv", sinceApril.FileName);
        Assert.Equal(["30.00"], Amounts(sinceApril));

        var untilFeb = await Svc.ExportTransactionsCsvAsync(to: new DateTime(2026, 2, 28));
        Assert.Equal("company-transactions-start-20260228.csv", untilFeb.FileName);
        Assert.Equal(["10.00"], Amounts(untilFeb));

        // 按年（全年）/ 按季度
        var yearOnly = await Svc.ExportTransactionsCsvAsync(year: 2026);
        Assert.Equal("company-transactions-2026.csv", yearOnly.FileName);
        Assert.Equal(["10.00", "20.00", "30.00"], Amounts(yearOnly));

        var q1 = await Svc.ExportTransactionsCsvAsync(2026, 1);
        Assert.Equal("company-transactions-2026Q1.csv", q1.FileName);
        Assert.Equal(["10.00", "20.00"], Amounts(q1));

        // 不带条件导出全部
        var all = await Svc.ExportTransactionsCsvAsync();
        Assert.Equal("company-transactions-all.csv", all.FileName);
        Assert.Equal(["10.00", "20.00", "30.00"], Amounts(all));

        // 参数校验
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.ExportTransactionsCsvAsync(2026, 2, new DateTime(2026, 1, 1), null));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.ExportTransactionsCsvAsync(from: new DateTime(2026, 4, 1), to: new DateTime(2026, 3, 1)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.ExportTransactionsCsvAsync(from: new DateTime(1999, 12, 31)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.ExportTransactionsCsvAsync(to: new DateTime(2101, 1, 1)));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportTransactionsCsvAsync(2026, 0));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportTransactionsCsvAsync(2026, 5));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportTransactionsCsvAsync(quarter: 2));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportTransactionsCsvAsync(1999, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportTransactionsCsvAsync(2101, 1));
    }

    // ---------------- 发票导出 ----------------

    [Fact]
    public async Task InvoicesExport_HasBomEscapingLabelsAndLinkedTransactionInfo()
    {
        var income = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 113m,
            Date = new DateTime(2026, 4, 5),
            Category = "主营业务收入",
            Note = "流水,备注"
        });

        // 正常销项专票（关联流水；字段含逗号/引号/换行）
        await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            Kind = CompanyInvoiceKinds.Special,
            Number = "EX,1",
            InvoiceCode = "CODE\"A",
            IssueDate = new DateTime(2026, 4, 5),
            CounterpartyName = "客户\"乙\"",
            CounterpartyTaxNo = "TAX123",
            ItemName = "服务,一期",
            AmountExclTax = 100m,
            TaxRate = 0.13m,
            Deductible = false,
            TransactionId = income.Id,
            Note = "发票\n备注"
        });

        // 作废进项普票（可抵扣标记保留）
        var voidInv = await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Input,
            Kind = CompanyInvoiceKinds.General,
            Number = "IN-2",
            IssueDate = new DateTime(2026, 5, 10),
            CounterpartyName = "供应商丙",
            AmountExclTax = 10m,
            TaxRate = 0.06m,
            Deductible = true
        });
        await Svc.UpdateInvoiceAsync(voidInv.Id, new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Input,
            Kind = CompanyInvoiceKinds.General,
            Number = "IN-2",
            IssueDate = new DateTime(2026, 5, 10),
            CounterpartyName = "供应商丙",
            AmountExclTax = 10m,
            TaxRate = 0.06m,
            Deductible = true,
            Status = CompanyInvoiceStatuses.Void
        });

        // 红冲发票：负数金额保留
        await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
        {
            Direction = CompanyInvoiceDirections.Output,
            Kind = CompanyInvoiceKinds.Special,
            Number = "RED-1",
            IssueDate = new DateTime(2026, 6, 1),
            CounterpartyName = "测试对方",
            AmountExclTax = -100m,
            TaxRate = 0.13m
        });

        // 其他账套发票不导
        using (var db = _host.CreateDb())
        {
            var other = new CompanyBook { Name = "其他账套", IsDefault = false, CompanyName = "" };
            db.CompanyBooks.Add(other);
            db.CompanyInvoices.Add(new CompanyInvoice
            {
                BookId = other.Id,
                Direction = CompanyInvoiceDirections.Output,
                Kind = CompanyInvoiceKinds.General,
                Number = "OTHER-1",
                IssueDate = new DateTime(2026, 5, 1),
                CounterpartyName = "别人",
                AmountExclTax = 9m,
                TaxRate = 0.01m,
                TaxAmount = 0.09m,
                TotalAmount = 9.09m,
                Status = CompanyInvoiceStatuses.Valid
            });
            db.SaveChanges();
        }

        var file = await Svc.ExportInvoicesCsvAsync(2026, 2);
        Assert.Equal("company-invoices-2026Q2.csv", file.FileName);
        Assert.Equal(0xEF, file.Bytes[0]);
        Assert.Equal(0xBB, file.Bytes[1]);
        Assert.Equal(0xBF, file.Bytes[2]);

        var text = Encoding.UTF8.GetString(file.Bytes, 3, file.Bytes.Length - 3);
        Assert.EndsWith("\r\n", text);
        var rows = ParseCsv(text);
        Assert.Equal(4, rows.Count);
        Assert.Equal(
            ["开票日期", "方向", "票种", "发票号码", "发票代码", "对方名称", "对方税号", "项目名称",
                "不含税金额", "税率", "税额", "价税合计", "可抵扣", "状态", "关联流水日期", "关联流水备注", "备注"],
            rows[0]);

        Assert.Equal(
            ["2026-04-05", "销项", "专票", "EX,1", "CODE\"A", "客户\"乙\"", "TAX123", "服务,一期",
                "100.00", "0.13", "13.00", "113.00", "否", "有效", "2026-04-05", "流水,备注", "发票\n备注"],
            rows[1]);
        Assert.Equal(
            ["2026-05-10", "进项", "普票", "IN-2", "", "供应商丙", "", "",
                "10.00", "0.06", "0.60", "10.60", "是", "作废", "", "", ""],
            rows[2]);
        Assert.Equal(
            ["2026-06-01", "销项", "专票", "RED-1", "", "测试对方", "", "",
                "-100.00", "0.13", "-13.00", "-113.00", "否", "有效", "", "", ""],
            rows[3]);

        var yearOnly = await Svc.ExportInvoicesCsvAsync(year: 2026);
        Assert.Equal("company-invoices-2026.csv", yearOnly.FileName);
        Assert.Equal(4, ParseCsv(Encoding.UTF8.GetString(yearOnly.Bytes, 3, yearOnly.Bytes.Length - 3)).Count);

        var all = await Svc.ExportInvoicesCsvAsync();
        Assert.Equal("company-invoices-all.csv", all.FileName);
        Assert.Equal(4, ParseCsv(Encoding.UTF8.GetString(all.Bytes, 3, all.Bytes.Length - 3)).Count);

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportInvoicesCsvAsync(2026, 0));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportInvoicesCsvAsync(2026, 5));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportInvoicesCsvAsync(quarter: 2));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportInvoicesCsvAsync(1999, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.ExportInvoicesCsvAsync(2101, 1));
    }

    [Fact]
    public async Task InvoicesExport_SupportsFromToDateRangeAndValidatesArguments()
    {
        foreach (var (number, issueDate) in new[]
                 {
                     ("INV-FEB", new DateTime(2026, 2, 10)),
                     ("INV-MAR", new DateTime(2026, 3, 1)),
                     ("INV-APR", new DateTime(2026, 4, 1))
                 })
        {
            await Svc.CreateInvoiceAsync(new CompanyInvoiceRequest
            {
                Direction = CompanyInvoiceDirections.Output,
                Kind = CompanyInvoiceKinds.General,
                Number = number,
                IssueDate = issueDate,
                CounterpartyName = "客户",
                AmountExclTax = 100m,
                TaxRate = 0.01m
            });
        }

        static string[] Numbers(CompanyCsvExport file)
        {
            var text = Encoding.UTF8.GetString(file.Bytes, 3, file.Bytes.Length - 3);
            return ParseCsv(text).Skip(1).Select(r => r[3]).ToArray();
        }

        // from/to 日期区间（含首尾）
        var march = await Svc.ExportInvoicesCsvAsync(
            from: new DateTime(2026, 3, 1), to: new DateTime(2026, 3, 31));
        Assert.Equal("company-invoices-20260301-20260331.csv", march.FileName);
        Assert.Equal(["INV-MAR"], Numbers(march));

        var sinceApril = await Svc.ExportInvoicesCsvAsync(from: new DateTime(2026, 4, 1));
        Assert.Equal("company-invoices-20260401-end.csv", sinceApril.FileName);
        Assert.Equal(["INV-APR"], Numbers(sinceApril));

        var untilFeb = await Svc.ExportInvoicesCsvAsync(to: new DateTime(2026, 2, 28));
        Assert.Equal("company-invoices-start-20260228.csv", untilFeb.FileName);
        Assert.Equal(["INV-FEB"], Numbers(untilFeb));

        // year/quarter 与 from/to 不可混用（显式报错，不再静默忽略）
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.ExportInvoicesCsvAsync(2026, 2, new DateTime(2026, 1, 1), null));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.ExportInvoicesCsvAsync(from: new DateTime(2026, 4, 1), to: new DateTime(2026, 3, 1)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.ExportInvoicesCsvAsync(from: new DateTime(1999, 12, 31)));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Svc.ExportInvoicesCsvAsync(to: new DateTime(2101, 1, 1)));
    }

    // ---------------- 辅助 ----------------

    /// <summary>最小 RFC 4180 解析器：用于验证导出内容能被标准 CSV 读取方还原。</summary>
    private static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row);
                row = new List<string>();
                i++;
            }
            else
            {
                field.Append(c);
            }
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            rows.Add(row);
        }
        return rows;
    }
}
