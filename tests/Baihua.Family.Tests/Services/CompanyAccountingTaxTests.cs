using Baihua.Contracts.CompanyAccounting;
using Baihua.Data.Entities;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I7：季度税费估算（纯函数表驱动 + 服务聚合口径）。</summary>
public class CompanyAccountingTaxTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    // ---------------- 纯函数：小规模纳税人增值税 ----------------

    [Fact]
    public void SmallScale_VatExemptThreshold_OnlySpecialInvoiceTaxed()
    {
        // 仅普票 100000（不含税）未超免征额 → 增值税 0
        var onlyGeneral = Calc(Settings(), i => i.OutputOtherSalesExTax = 100000m);
        Assert.Equal(100000m, onlyGeneral.OtherSales);
        Assert.Equal(0m, onlyGeneral.SpecialSales);
        Assert.Equal(0m, onlyGeneral.VatPayable);
        Assert.Equal(0m, onlyGeneral.SurtaxPayable);

        // 专票 100000 + 普票 10100 = 110100 ≤ 300000 → 仅专票部分计税：100000 × 1% = 1000
        var mixed = Calc(Settings(), i =>
        {
            i.OutputSpecialSalesExTax = 100000m;
            i.OutputOtherSalesExTax = 10100m;
        });
        Assert.Equal(100000m, mixed.SpecialSales);
        Assert.Equal(10100m, mixed.OtherSales);
        Assert.Equal(1000m, mixed.VatPayable);
        Assert.Equal(60m, mixed.SurtaxPayable); // 1000 × 12% × 50%
        Assert.Equal(1060m, mixed.TotalPayable);

        // 边界：恰好等于免征额 → 免征
        var exactly = Calc(Settings(), i => i.OutputOtherSalesExTax = 300000m);
        Assert.Equal(0m, exactly.VatPayable);
        Assert.Equal(0m, exactly.SurtaxPayable);

        // 边界 +0.01 → 全额计税：300000.01 × 1% = 3000.00
        var over = Calc(Settings(), i => i.OutputOtherSalesExTax = 300000.01m);
        Assert.Equal(3000m, over.VatPayable);
        Assert.Equal(180m, over.SurtaxPayable);
    }

    [Fact]
    public void SmallScale_UninvoicedIncome_ConvertedToExTaxAndCountsTowardThreshold()
    {
        // 5050 ÷ 1.01 = 5000；未超免征额 → 免税
        var small = Calc(Settings(), i => i.UninvoicedIncome = 5050m);
        Assert.Equal(5050m, small.UninvoicedIncome);
        Assert.Equal(5000m, small.UninvoicedSalesExTax);
        Assert.Equal(5000m, small.OtherSales);
        Assert.Equal(0m, small.VatPayable);

        // 303000 ÷ 1.01 = 300000 恰好免征额 → 免征
        var atBoundary = Calc(Settings(), i => i.UninvoicedIncome = 303000m);
        Assert.Equal(300000m, atBoundary.UninvoicedSalesExTax);
        Assert.Equal(0m, atBoundary.VatPayable);

        // 303000.01 ÷ 1.01 = 300000.0099… → 四舍五入 300000.01 超免征额 → 3000.00
        var justOver = Calc(Settings(), i => i.UninvoicedIncome = 303000.01m);
        Assert.Equal(300000.01m, justOver.UninvoicedSalesExTax);
        Assert.Equal(3000m, justOver.VatPayable);

        // 征收率为 0 → 不做价税分离，未开票收入直接作为不含税销售额
        var zeroRate = Calc(Settings(s => s.VatRate = 0m), i => i.UninvoicedIncome = 400000m);
        Assert.Equal(400000m, zeroRate.UninvoicedSalesExTax);
        Assert.Equal(0m, zeroRate.VatPayable);
        Assert.Equal(400000m, zeroRate.OtherSales);
    }

    // ---------------- 纯函数：一般纳税人增值税 ----------------

    [Fact]
    public void GeneralTaxpayer_VatFromInvoiceTax_IgnoresUninvoicedAndSalesAmounts()
    {
        var s = Settings(x =>
        {
            x.TaxpayerType = CompanyTaxpayerTypes.General;
            x.VatRate = 0.13m;
        });
        var r = Calc(s, i =>
        {
            i.OutputSpecialSalesExTax = 100000m;
            i.OutputOtherSalesExTax = 50000m;
            i.OutputTax = 13000m;
            i.DeductibleInputTax = 3000m;
            i.UninvoicedIncome = 99999m;
        });
        Assert.Equal(10000m, r.VatPayable); // 13000 − 3000
        Assert.Equal(600m, r.SurtaxPayable); // 10000 × 12% × 50%
        Assert.Equal(13000m, r.OutputTax);
        Assert.Equal(3000m, r.DeductibleInputTax);
        Assert.Equal(99999m, r.UninvoicedIncome);
        Assert.Equal(88494.69m, r.UninvoicedSalesExTax); // 99999 ÷ 1.13
        Assert.Equal(100000m, r.SpecialSales);
        Assert.Equal(50000m, r.OtherSales); // 一般纳税人未开票不并入票面其他销售额

        // 进项大于销项 → 本期按 0，留抵不结转
        var carry = Calc(s, i =>
        {
            i.OutputTax = 1000m;
            i.DeductibleInputTax = 1500m;
        });
        Assert.Equal(0m, carry.VatPayable);
        Assert.Equal(0m, carry.SurtaxPayable);

        // 六税两费减半关闭 → 附加税全额
        var fullSurtax = Calc(Settings(x =>
        {
            x.TaxpayerType = CompanyTaxpayerTypes.General;
            x.SurtaxHalved = false;
        }), i =>
        {
            i.OutputTax = 10000m;
            i.DeductibleInputTax = 0m;
        });
        Assert.Equal(10000m, fullSurtax.VatPayable);
        Assert.Equal(1200m, fullSurtax.SurtaxPayable);

        // 一般纳税人：普票 100000 + 未开票 10100（按 1% 换算 10000）→ 未开票只单列，不并入 OtherSales
        var general = Calc(Settings(x => x.TaxpayerType = CompanyTaxpayerTypes.General), i =>
        {
            i.OutputOtherSalesExTax = 100000m;
            i.UninvoicedIncome = 10100m;
            i.OutputTax = 13000m;
            i.DeductibleInputTax = 3000m;
        });
        Assert.Equal(100000m, general.OtherSales);
        Assert.Equal(0m, general.SpecialSales);
        Assert.Equal(10100m, general.UninvoicedIncome);
        Assert.Equal(10000m, general.UninvoicedSalesExTax);
        Assert.Equal(13000m, general.OutputTax);
        Assert.Equal(3000m, general.DeductibleInputTax);
        Assert.Equal(general.OutputTax - general.DeductibleInputTax, general.VatPayable);
        Assert.Contains(general.Notes, n => n.Contains("6%/13%") && n.Contains("另行申报"));
    }

    // ---------------- 纯函数：企业所得税（小微全额切换） ----------------

    [Fact]
    public void CorporateIncomeTax_UsesWholeAmountRateSwitchAtSmallProfitThreshold()
    {
        // 应纳税所得额 80000 → 小微 5% = 4000；有限公司不扣投资者减除费用
        var small = Calc(Settings(), i =>
        {
            i.YtdIncome = 100000m;
            i.YtdExpense = 20000m;
        });
        Assert.Equal(80000m, small.TaxableIncome);
        Assert.Equal(4000m, small.IncomeTaxPayable);
        Assert.Equal(4000m, small.TotalPayable);

        // 恰好 300 万 → 仍按 5% 全额：150000
        var atThreshold = Calc(Settings(), i =>
        {
            i.YtdIncome = 3_000_000m;
            i.YtdExpense = 0m;
        });
        Assert.Equal(3_000_000m, atThreshold.TaxableIncome);
        Assert.Equal(150000m, atThreshold.IncomeTaxPayable);

        // 3000001 → 超过上限，全额按 25%：750000.25（不是分段）
        var over = Calc(Settings(), i =>
        {
            i.YtdIncome = 3_000_001m;
            i.YtdExpense = 0m;
        });
        Assert.Equal(3_000_001m, over.TaxableIncome);
        Assert.Equal(750000.25m, over.IncomeTaxPayable);

        // 亏损（支出大于收入）→ 应纳税所得额与所得税为 0
        var loss = Calc(Settings(), i =>
        {
            i.YtdIncome = 10000m;
            i.YtdExpense = 30000m;
        });
        Assert.Equal(0m, loss.TaxableIncome);
        Assert.Equal(0m, loss.IncomeTaxPayable);

        // 四舍五入到分：100000.33 × 5% = 5000.0165 → 5000.02
        var rounding = Calc(Settings(), i =>
        {
            i.YtdIncome = 100000.33m;
            i.YtdExpense = 0m;
        });
        Assert.Equal(5000.02m, rounding.IncomeTaxPayable);
    }

    // ---------------- 纯函数：经营所得五级超额累进 ----------------

    [Fact]
    public void OperatingIncomeTax_FiveBracketsAndBoundaries()
    {
        // Q1：投资者减除费用 5000 × 3 = 15000；令 ytdIncome = taxable + 15000
        (decimal Taxable, decimal ExpectedTax)[] cases =
        [
            (30000m, 1500m),            // 5%，速算 0
            (30001m, 1500.10m),         // 10% − 1500
            (90000m, 7500m),            // 10% − 1500
            (90001m, 7500.20m),         // 20% − 10500
            (300000m, 49500m),          // 20% − 10500
            (300001m, 49500.30m),       // 30% − 40500
            (500000m, 109500m),         // 30% − 40500
            (500001m, 109500.35m),      // 35% − 65500
            (600000m, 144500m),         // 35% − 65500
        ];
        foreach (var (taxable, expectedTax) in cases)
        {
            var r = Calc(OperatingSettings(), i =>
            {
                i.Quarter = 1;
                i.YtdIncome = taxable + 15000m;
                i.YtdExpense = 0m;
            });
            Assert.Equal(taxable, r.TaxableIncome);
            Assert.Equal(expectedTax, r.IncomeTaxPayable);
        }

        // 减除费用随季度累计月份变化：Q2 = 6 个月 → 30000；Q4 = 12 个月 → 60000
        var s = OperatingSettings();
        var q2 = Calc(s, i =>
        {
            i.Quarter = 2;
            i.YtdIncome = 430000m;
            i.YtdExpense = 0m;
        });
        Assert.Equal(400000m, q2.TaxableIncome);
        Assert.Equal(79500m, q2.IncomeTaxPayable);

        var q4 = Calc(s, i =>
        {
            i.Quarter = 4;
            i.YtdIncome = 460000m;
            i.YtdExpense = 0m;
        });
        Assert.Equal(400000m, q4.TaxableIncome);
        Assert.Equal(79500m, q4.IncomeTaxPayable);

        // 收入不足以覆盖减除费用 → 应纳税所得额为 0
        var floor = Calc(s, i =>
        {
            i.Quarter = 1;
            i.YtdIncome = 10000m;
            i.YtdExpense = 0m;
        });
        Assert.Equal(0m, floor.TaxableIncome);
        Assert.Equal(0m, floor.IncomeTaxPayable);
    }

    // ---------------- 纯函数：参数快照与口径提示 ----------------

    [Fact]
    public void Estimate_ReturnsParameterSnapshotAndExplanatoryNotes()
    {
        var s = Settings(x =>
        {
            x.VatRate = 0.03m;
            x.SurtaxRate = 0.06m;
        });
        var r = Calc(s, i => i.OutputOtherSalesExTax = 1000m);

        Assert.Equal(0.03m, r.Parameters.VatRate);
        Assert.Equal(0.06m, r.Parameters.SurtaxRate);
        Assert.NotSame(s, r.Parameters);
        s.VatRate = 0.99m;
        Assert.Equal(0.03m, r.Parameters.VatRate);

        Assert.Contains("不构成申报依据", r.Notes[0]);
        Assert.Contains(r.Notes, n => n.Contains("未超过免征额"));
        Assert.Contains(r.Notes, n => n.Contains("有限责任公司"));
        Assert.Contains(r.Notes, n => n.Contains("2027-12-31"));

        var over = Calc(Settings(), i => i.OutputOtherSalesExTax = 300001m);
        Assert.Contains(over.Notes, n => n.Contains("超过免征额"));

        var general = Calc(Settings(x => x.TaxpayerType = CompanyTaxpayerTypes.General), i => i.OutputTax = 10m);
        Assert.Contains(general.Notes, n => n.Contains("留抵"));
        Assert.Contains(general.Notes, n => n.Contains("未开票收入未计入一般纳税人"));

        var operating = Calc(OperatingSettings(), i => { i.Quarter = 3; i.YtdIncome = 100000m; });
        Assert.Contains(operating.Notes, n => n.Contains("经营所得"));
        Assert.Contains(operating.Notes, n => n.Contains("减除费用") && n.Contains("9 个月"));
    }

    // ---------------- 服务：默认值、校验与空账套 ----------------

    [Fact]
    public async Task GetTaxEstimate_DefaultsValidationAndEmptyBook()
    {
        var defaults = await Svc.GetTaxEstimateAsync(2025, 1);
        Assert.Equal(2025, defaults.Year);
        Assert.Equal(1, defaults.Quarter);
        Assert.Equal(CompanyTaxDefaults.TaxpayerType, defaults.Parameters.TaxpayerType);
        Assert.Equal(CompanyTaxDefaults.IncomeTaxKind, defaults.Parameters.IncomeTaxKind);
        Assert.Equal(CompanyTaxDefaults.VatRate, defaults.Parameters.VatRate);
        Assert.Equal(CompanyTaxDefaults.VatQuarterExempt, defaults.Parameters.VatQuarterExempt);
        Assert.Equal(CompanyTaxDefaults.SurtaxRate, defaults.Parameters.SurtaxRate);
        Assert.Equal(CompanyTaxDefaults.SurtaxHalved, defaults.Parameters.SurtaxHalved);
        Assert.Equal(CompanyTaxDefaults.CorpSmallProfitThreshold, defaults.Parameters.CorpSmallProfitThreshold);
        Assert.Equal(CompanyTaxDefaults.CorpSmallProfitRate, defaults.Parameters.CorpSmallProfitRate);
        Assert.Equal(CompanyTaxDefaults.CorpStandardRate, defaults.Parameters.CorpStandardRate);
        Assert.Equal(CompanyTaxDefaults.OwnerDeductionMonthly, defaults.Parameters.OwnerDeductionMonthly);

        Assert.Equal(0m, defaults.SpecialSales);
        Assert.Equal(0m, defaults.OtherSales);
        Assert.Equal(0m, defaults.UninvoicedIncome);
        Assert.Equal(0m, defaults.VatPayable);
        Assert.Equal(0m, defaults.SurtaxPayable);
        Assert.Equal(0m, defaults.YtdIncome);
        Assert.Equal(0m, defaults.YtdExpense);
        Assert.Equal(0m, defaults.TaxableIncome);
        Assert.Equal(0m, defaults.IncomeTaxPayable);
        Assert.Equal(0m, defaults.TotalPayable);
        Assert.NotEmpty(defaults.Notes);

        // 缺省 year/quarter 取当前日期所在季度
        var today = DateTime.Today;
        var current = await Svc.GetTaxEstimateAsync();
        Assert.Equal(today.Year, current.Year);
        Assert.Equal((today.Month - 1) / 3 + 1, current.Quarter);

        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetTaxEstimateAsync(2025, 0));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetTaxEstimateAsync(2025, 5));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetTaxEstimateAsync(1999, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.GetTaxEstimateAsync(2101, 1));
    }

    // ---------------- 服务：小规模季度聚合 ----------------

    [Fact]
    public async Task GetTaxEstimate_AggregatesQuarterInvoicesUninvoicedAndYtd()
    {
        // 2025 Q2（4-6 月）
        var bank = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "对公账户", Kind = CompanyAccountKinds.Bank });
        var cash = await Svc.CreateAccountAsync(new CompanyAccountRequest { Name = "备用金", Kind = CompanyAccountKinds.Cash });

        // 收入：4 月已开票 11300、5 月未开票 5050、Q1 1000（进 YTD 不进 Q2）、Q3 700（都不进）
        var linkedIncome = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 11300m,
            Date = new DateTime(2025, 4, 10),
            Category = "主营业务收入",
            AccountId = bank.Id
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 5050m,
            Date = new DateTime(2025, 5, 15),
            Category = "主营业务收入",
            AccountId = bank.Id
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 1000m,
            Date = new DateTime(2025, 3, 31),
            Category = "主营业务收入",
            AccountId = bank.Id
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 700m,
            Date = new DateTime(2025, 7, 1),
            Category = "主营业务收入",
            AccountId = bank.Id
        });

        // 支出：Q2 3000 + 2000、Q3 500（不进 YTD）；内部转账不进 YTD 也不进未开票
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 3000m,
            Date = new DateTime(2025, 4, 20),
            Category = "云服务与软件",
            AccountId = bank.Id
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 2000m,
            Date = new DateTime(2025, 6, 30),
            Category = "办公费",
            AccountId = bank.Id
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 500m,
            Date = new DateTime(2025, 7, 1),
            Category = "办公费",
            AccountId = bank.Id
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Transfer,
            Amount = 5000m,
            Date = new DateTime(2025, 5, 1),
            AccountId = bank.Id,
            ToAccountId = cash.Id
        });

        // 销项专票（关联收入流水）：10000 + 1300 = 11300
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Output, CompanyInvoiceKinds.Special, "TAX-OUT-SP",
            new DateTime(2025, 4, 10), 10000m, 0.13m, r => r.TransactionId = linkedIncome.Id));
        // 销项普票（未关联流水）：5000 + 50 = 5050
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Output, CompanyInvoiceKinds.General, "TAX-OUT-GEN",
            new DateTime(2025, 5, 20), 5000m, 0.01m));
        // 已作废销项专票：不计入
        var voidInv = await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Output, CompanyInvoiceKinds.Special, "TAX-OUT-VOID",
            new DateTime(2025, 5, 25), 7000m, 0.01m));
        await Svc.UpdateInvoiceAsync(voidInv.Id, InvoiceReq(
            CompanyInvoiceDirections.Output, CompanyInvoiceKinds.Special, "TAX-OUT-VOID",
            new DateTime(2025, 5, 25), 7000m, 0.01m, r => r.Status = CompanyInvoiceStatuses.Void));
        // Q1 销项专票：不计入本季
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Output, CompanyInvoiceKinds.Special, "TAX-OUT-Q1",
            new DateTime(2025, 3, 15), 2000m, 0.01m));

        var r = await Svc.GetTaxEstimateAsync(2025, 2);

        Assert.Equal(2025, r.Year);
        Assert.Equal(2, r.Quarter);
        Assert.Equal(10000m, r.SpecialSales);
        Assert.Equal(10000m, r.OtherSales); // 普票 5000 + 未开票不含税 5000
        Assert.Equal(5050m, r.UninvoicedIncome);
        Assert.Equal(5000m, r.UninvoicedSalesExTax);
        Assert.Equal(0m, r.OutputTax); // 小规模不使用票面税额字段
        Assert.Equal(0m, r.DeductibleInputTax);
        Assert.Equal(100m, r.VatPayable); // 未超免征额，仅专票 10000 × 1%
        Assert.Equal(6m, r.SurtaxPayable);
        Assert.Equal(17350m, r.YtdIncome); // 11300 + 5050 + 1000
        Assert.Equal(5000m, r.YtdExpense);
        Assert.Equal(12350m, r.TaxableIncome);
        Assert.Equal(617.50m, r.IncomeTaxPayable);
        Assert.Equal(723.50m, r.TotalPayable);
        Assert.Contains(r.Notes, n => n.Contains("未超过免征额"));
    }

    [Fact]
    public async Task GetTaxEstimate_UninvoicedCountsOnlyVatTaxableIncomeCategories()
    {
        // 2025 Q2，默认小规模 VatRate=0.01
        await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "免税补助", Type = CompanyTransactionTypes.Income, IsVatTaxable = false
        });
        await Svc.CreateCategoryAsync(new CompanyCategoryRequest
        {
            Name = "技术服务费", Type = CompanyTransactionTypes.Income, IsVatTaxable = true
        });

        // 应税收入：需票标记关闭也仍计入（需票只是待办提醒，不等价于增值税应税）
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 5050m,
            Date = new DateTime(2025, 4, 1),
            Category = "主营业务收入",
            RequiresInvoice = false
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 2020m,
            Date = new DateTime(2025, 5, 1),
            Category = "技术服务费"
        });
        // 应税收入但已关联有效销项发票 → 不属于未开票收入
        var linked = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 11300m,
            Date = new DateTime(2025, 5, 10),
            Category = "其他业务收入"
        });
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Output, CompanyInvoiceKinds.General, "UNINV-LINKED",
            new DateTime(2025, 5, 10), 10000m, 0.13m, r => r.TransactionId = linked.Id));

        // 非应税：预置利息 / 政府补贴 / 营业外收入 + 自定义非应税分类
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 1000m, Date = new DateTime(2025, 4, 15),
            Category = "利息收入", RequiresInvoice = false
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 2000m, Date = new DateTime(2025, 4, 16),
            Category = "政府补贴"
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 300m, Date = new DateTime(2025, 4, 17),
            Category = "营业外收入"
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 500m, Date = new DateTime(2025, 4, 18),
            Category = "免税补助"
        });
        // 未知分类（历史数据/已删除自定义分类）默认按应税
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income, Amount = 101m, Date = new DateTime(2025, 6, 1),
            Category = "历史分类"
        });
        // 支出不影响未开票收入
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense, Amount = 999m, Date = new DateTime(2025, 5, 20),
            Category = "办公费"
        });

        var r = await Svc.GetTaxEstimateAsync(2025, 2);
        Assert.Equal(5050m + 2020m + 101m, r.UninvoicedIncome); // 7171
        Assert.Equal(7100m, r.UninvoicedSalesExTax);           // 7171 ÷ 1.01
        Assert.Equal(10000m + 7100m, r.OtherSales);            // 普票 10000 + 未开票换算
        Assert.Equal(0m, r.VatPayable);                        // 未超免征额，无专票
        Assert.Contains(r.Notes, n => n.Contains("增值税应税") && n.Contains("利息收入"));
    }

    // ---------------- 服务：一般纳税人聚合、进项口径、账套隔离、经营所得 ----------------

    [Fact]
    public async Task GetTaxEstimate_GeneralTaxpayer_DeductibleSpecialOnly_IsolatesOtherBooks()
    {
        var baseSettings = new CompanyTaxSettingUpdateRequest
        {
            TaxpayerType = CompanyTaxpayerTypes.General,
            IncomeTaxKind = CompanyIncomeTaxKinds.Corporate,
            VatRate = 0.13m,
            VatQuarterExempt = 300000m,
            SurtaxRate = 0.12m,
            SurtaxHalved = true,
            CorpSmallProfitThreshold = 3_000_000m,
            CorpSmallProfitRate = 0.05m,
            CorpStandardRate = 0.25m,
            OwnerDeductionMonthly = 5000m
        };
        await Svc.UpdateTaxSettingsAsync(baseSettings);

        // 2025 Q3：收入 100000（未开票）、支出 30000
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 100000m,
            Date = new DateTime(2025, 7, 15),
            Category = "主营业务收入"
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 30000m,
            Date = new DateTime(2025, 8, 1),
            Category = "外包服务"
        });

        // 销项：专票 10000@13%（税 1300）、普票 1000@6%（税 60）
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Output, CompanyInvoiceKinds.Special, "G-OUT-SP",
            new DateTime(2025, 7, 20), 10000m, 0.13m));
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Output, CompanyInvoiceKinds.General, "G-OUT-GEN",
            new DateTime(2025, 8, 10), 1000m, 0.06m));
        // 进项：专票可抵扣 4000@13%（税 520）→ 计入
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Input, CompanyInvoiceKinds.Special, "G-IN-SP-OK",
            new DateTime(2025, 8, 12), 4000m, 0.13m, r => r.Deductible = true));
        // 进项：专票不可抵扣 1000@13%（税 130）→ 不计入
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Input, CompanyInvoiceKinds.Special, "G-IN-SP-NO",
            new DateTime(2025, 8, 13), 1000m, 0.13m));
        // 进项：普票可抵扣 1000@6%（税 60）→ 非专票不计入
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Input, CompanyInvoiceKinds.General, "G-IN-GEN",
            new DateTime(2025, 8, 14), 1000m, 0.06m, r => r.Deductible = true));
        // 进项：专票可抵扣但已作废 2000@13%（税 260）→ 不计入
        var voidInput = await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Input, CompanyInvoiceKinds.Special, "G-IN-VOID",
            new DateTime(2025, 8, 15), 2000m, 0.13m, r => r.Deductible = true));
        await Svc.UpdateInvoiceAsync(voidInput.Id, InvoiceReq(
            CompanyInvoiceDirections.Input, CompanyInvoiceKinds.Special, "G-IN-VOID",
            new DateTime(2025, 8, 15), 2000m, 0.13m, r =>
            {
                r.Deductible = true;
                r.Status = CompanyInvoiceStatuses.Void;
            }));

        // 另一账套的收入与发票不得串入默认账套
        using (var db = _host.CreateDb())
        {
            var other = new CompanyBook { Name = "其他账套", IsDefault = false, CompanyName = "" };
            db.CompanyBooks.Add(other);
            db.CompanyTransactions.Add(new CompanyTransaction
            {
                BookId = other.Id,
                Type = CompanyTransactionTypes.Income,
                Amount = 99999m,
                Date = new DateTime(2025, 8, 15),
                Category = "主营业务收入"
            });
            db.CompanyInvoices.Add(new CompanyInvoice
            {
                BookId = other.Id,
                Direction = CompanyInvoiceDirections.Output,
                Kind = CompanyInvoiceKinds.Special,
                Number = "OTHER-OUT",
                IssueDate = new DateTime(2025, 8, 15),
                CounterpartyName = "别人的客户",
                AmountExclTax = 8888m,
                TaxRate = 0.13m,
                TaxAmount = 1155.44m,
                TotalAmount = 10043.44m,
                Status = CompanyInvoiceStatuses.Valid
            });
            db.CompanyInvoices.Add(new CompanyInvoice
            {
                BookId = other.Id,
                Direction = CompanyInvoiceDirections.Input,
                Kind = CompanyInvoiceKinds.Special,
                Number = "OTHER-IN",
                IssueDate = new DateTime(2025, 8, 15),
                CounterpartyName = "别人的供应商",
                AmountExclTax = 5000m,
                TaxRate = 0.13m,
                TaxAmount = 650m,
                TotalAmount = 5650m,
                Deductible = true,
                Status = CompanyInvoiceStatuses.Valid
            });
            db.SaveChanges();
        }

        var corporate = await Svc.GetTaxEstimateAsync(2025, 3);
        Assert.Equal(10000m, corporate.SpecialSales);
        Assert.Equal(1000m, corporate.OtherSales); // 一般纳税人仅票面普票/其他，未开票不并入
        Assert.Equal(100000m, corporate.UninvoicedIncome);
        Assert.Equal(88495.58m, corporate.UninvoicedSalesExTax); // 100000 ÷ 1.13
        Assert.Equal(1360m, corporate.OutputTax);
        Assert.Equal(520m, corporate.DeductibleInputTax);
        Assert.Equal(840m, corporate.VatPayable);
        Assert.Equal(50.40m, corporate.SurtaxPayable);
        Assert.Equal(100000m, corporate.YtdIncome);
        Assert.Equal(30000m, corporate.YtdExpense);
        Assert.Equal(70000m, corporate.TaxableIncome);
        Assert.Equal(3500m, corporate.IncomeTaxPayable);
        Assert.Equal(4390.40m, corporate.TotalPayable);
        Assert.Contains(corporate.Notes, n => n.Contains("留抵"));
        Assert.Contains(corporate.Notes, n => n.Contains("未开票收入未计入一般纳税人"));
        Assert.Contains(corporate.Notes, n => n.Contains("另行申报"));

        // 切到经营所得（个体户/个独）：Q3 累计 9 个月，减除费用 45000
        baseSettings.IncomeTaxKind = CompanyIncomeTaxKinds.Operating;
        await Svc.UpdateTaxSettingsAsync(baseSettings);
        var operating = await Svc.GetTaxEstimateAsync(2025, 3);
        Assert.Equal(CompanyIncomeTaxKinds.Operating, operating.Parameters.IncomeTaxKind);
        Assert.Equal(25000m, operating.TaxableIncome); // 70000 − 45000
        Assert.Equal(1250m, operating.IncomeTaxPayable); // 25000 × 5%
        Assert.Equal(840m, operating.VatPayable);
        Assert.Equal(50.40m, operating.SurtaxPayable);
        Assert.Equal(2140.40m, operating.TotalPayable);
        Assert.Contains(operating.Notes, n => n.Contains("9 个月"));
    }

    // ---------------- 服务：修改后的参数参与计算且回传快照 ----------------

    [Fact]
    public async Task GetTaxEstimate_ReflectsUpdatedSettingsAndLinkedIncomeNotUninvoiced()
    {
        await Svc.UpdateTaxSettingsAsync(new CompanyTaxSettingUpdateRequest
        {
            TaxpayerType = CompanyTaxpayerTypes.SmallScale,
            IncomeTaxKind = CompanyIncomeTaxKinds.Operating,
            VatRate = 0.03m,
            VatQuarterExempt = 100000m,
            SurtaxRate = 0.12m,
            SurtaxHalved = false,
            CorpSmallProfitThreshold = 3_000_000m,
            CorpSmallProfitRate = 0.05m,
            CorpStandardRate = 0.25m,
            OwnerDeductionMonthly = 0m
        });

        // 2025 Q4：收入 104030 关联一张普票（101000 + 3030），支出 40030
        var income = await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 104030m,
            Date = new DateTime(2025, 10, 10),
            Category = "主营业务收入"
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 40030m,
            Date = new DateTime(2025, 11, 1),
            Category = "营业成本"
        });
        await Svc.CreateInvoiceAsync(InvoiceReq(
            CompanyInvoiceDirections.Output, CompanyInvoiceKinds.General, "SET-GEN",
            new DateTime(2025, 10, 10), 101000m, 0.03m, r => r.TransactionId = income.Id));

        var r = await Svc.GetTaxEstimateAsync(2025, 4);
        Assert.Equal(0m, r.SpecialSales);
        Assert.Equal(0m, r.UninvoicedIncome); // 已关联有效销项发票
        Assert.Equal(0m, r.UninvoicedSalesExTax);
        Assert.Equal(101000m, r.OtherSales);
        Assert.Equal(0m, r.OutputTax); // 小规模不使用票面税额字段
        Assert.Equal(3030m, r.VatPayable); // 超过免征额 100000 → 101000 × 3%
        Assert.Equal(363.60m, r.SurtaxPayable); // 不减半：3030 × 12%
        Assert.Equal(104030m, r.YtdIncome);
        Assert.Equal(40030m, r.YtdExpense);
        Assert.Equal(64000m, r.TaxableIncome); // 减除费用月额 0
        Assert.Equal(4900m, r.IncomeTaxPayable); // 64000 × 10% − 1500
        Assert.Equal(8293.60m, r.TotalPayable);

        Assert.Equal(0.03m, r.Parameters.VatRate);
        Assert.Equal(100000m, r.Parameters.VatQuarterExempt);
        Assert.False(r.Parameters.SurtaxHalved);
        Assert.Equal(0m, r.Parameters.OwnerDeductionMonthly);
        Assert.Equal(CompanyIncomeTaxKinds.Operating, r.Parameters.IncomeTaxKind);
        Assert.Contains(r.Notes, n => n.Contains("超过免征额"));
        Assert.Contains(r.Notes, n => n.Contains("经营所得"));
    }

    // ---------------- 辅助 ----------------

    private static CompanyTaxSettingDto Settings(Action<CompanyTaxSettingDto>? mutate = null)
    {
        var s = new CompanyTaxSettingDto();
        mutate?.Invoke(s);
        return s;
    }

    private static CompanyTaxSettingDto OperatingSettings(Action<CompanyTaxSettingDto>? mutate = null)
        => Settings(s =>
        {
            s.IncomeTaxKind = CompanyIncomeTaxKinds.Operating;
            mutate?.Invoke(s);
        });

    private static CompanyTaxEstimateDto Calc(CompanyTaxSettingDto settings, Action<CompanyTaxInput> mutate)
    {
        var input = new CompanyTaxInput
        {
            Year = 2026,
            Quarter = 1,
            Settings = settings
        };
        mutate(input);
        return CompanyTaxCalculator.Calculate(input);
    }

    private static CompanyInvoiceRequest InvoiceReq(
        string direction, string kind, string number, DateTime issueDate,
        decimal amountExclTax, decimal taxRate, Action<CompanyInvoiceRequest>? mutate = null)
    {
        var req = new CompanyInvoiceRequest
        {
            Direction = direction,
            Kind = kind,
            Number = number,
            IssueDate = issueDate,
            CounterpartyName = "测试对方",
            TaxRate = taxRate,
            AmountExclTax = amountExclTax
        };
        mutate?.Invoke(req);
        return req;
    }
}
