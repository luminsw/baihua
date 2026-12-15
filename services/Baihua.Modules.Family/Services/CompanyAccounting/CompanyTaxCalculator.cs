using Baihua.Contracts.CompanyAccounting;

namespace Baihua.Modules.Family.Services.CompanyAccounting;

/// <summary>税费估算输入（纯数据，便于表驱动单测）。</summary>
public sealed class CompanyTaxInput
{
    public int Year { get; set; }
    public int Quarter { get; set; }
    public CompanyTaxSettingDto Settings { get; set; } = new();

    /// <summary>本季 valid 销项专票不含税金额合计</summary>
    public decimal OutputSpecialSalesExTax { get; set; }
    /// <summary>本季 valid 销项普票/其他凭证不含税金额合计</summary>
    public decimal OutputOtherSalesExTax { get; set; }
    /// <summary>本季 valid 销项税额合计（一般纳税人用）</summary>
    public decimal OutputTax { get; set; }
    /// <summary>本季 valid 且可抵扣的进项专票税额合计（一般纳税人用）</summary>
    public decimal DeductibleInputTax { get; set; }
    /// <summary>
    /// 本季未开票收入（含税，来自未关联有效销项发票且分类标记为增值税应税的收入流水；
    /// 利息收入、政府补贴、营业外收入等非应税分类不计入）
    /// </summary>
    public decimal UninvoicedIncome { get; set; }
    /// <summary>年初至季末的收入流水合计（含税）</summary>
    public decimal YtdIncome { get; set; }
    /// <summary>年初至季末的支出流水合计（含税）</summary>
    public decimal YtdExpense { get; set; }
}

/// <summary>
/// 一人公司税费估算纯函数（口径见 docs/COMPANY_ACCOUNTING.md §7.5 与附录 B/C）。
/// 仅做内部经营测算，不生成申报表；所有金额四舍五入到分（AwayFromZero）。
/// </summary>
public static class CompanyTaxCalculator
{
    public static CompanyTaxEstimateDto Calculate(CompanyTaxInput input)
    {
        var s = input.Settings;
        var special = RoundMoney(input.OutputSpecialSalesExTax);
        var invoicedOther = RoundMoney(input.OutputOtherSalesExTax);
        var uninvoicedIncome = RoundMoney(input.UninvoicedIncome);
        var vatRate = s.VatRate;
        var uninvoicedExTax = vatRate == 0m
            ? uninvoicedIncome
            : RoundMoney(uninvoicedIncome / (1m + vatRate));
        var isGeneral = s.TaxpayerType == CompanyTaxpayerTypes.General;
        // 一般纳税人销项税额只看发票，未开票收入不并入票面销售额（仅在小规模口径下按征收率换算并入）
        var otherSales = isGeneral ? invoicedOther : RoundMoney(invoicedOther + uninvoicedExTax);
        var totalSales = RoundMoney(special + otherSales);

        decimal outputTax = 0m;
        decimal deductibleInputTax = 0m;
        decimal vatPayable;
        if (isGeneral)
        {
            outputTax = RoundMoney(input.OutputTax);
            deductibleInputTax = RoundMoney(input.DeductibleInputTax);
            vatPayable = Math.Max(0m, RoundMoney(outputTax - deductibleInputTax));
        }
        else if (totalSales <= s.VatQuarterExempt)
        {
            // 总销售额未超过免征额：仅专票部分计税，普票/其他/未开票部分免征
            vatPayable = Math.Max(0m, RoundMoney(special * vatRate));
        }
        else
        {
            vatPayable = Math.Max(0m, RoundMoney(totalSales * vatRate));
        }

        var surtaxPayable = RoundMoney(vatPayable * s.SurtaxRate * (s.SurtaxHalved ? 0.5m : 1m));

        var isOperating = s.IncomeTaxKind == CompanyIncomeTaxKinds.Operating;
        var isDeemed = s.IncomeTaxCollectionMode == CompanyIncomeTaxCollectionModes.Deemed;
        var months = input.Quarter * 3;
        var ytdIncome = RoundMoney(input.YtdIncome);
        var ytdExpense = RoundMoney(input.YtdExpense);
        // 核定征收不扣除成本费用，也不扣投资者减除费用
        var ownerDeduction = isOperating && !isDeemed ? RoundMoney(s.OwnerDeductionMonthly * months) : 0m;
        var taxableIncome = isDeemed
            ? Math.Max(0m, RoundMoney(ytdIncome * s.DeemedProfitRate))
            : Math.Max(0m, RoundMoney(ytdIncome - ytdExpense - ownerDeduction));

        decimal incomeTaxPayable;
        if (isOperating)
        {
            var (rate, quickDeduction) = OperatingBracket(taxableIncome);
            incomeTaxPayable = Math.Max(0m, RoundMoney(taxableIncome * rate - quickDeduction));
        }
        else
        {
            var rate = taxableIncome <= s.CorpSmallProfitThreshold
                ? s.CorpSmallProfitRate
                : s.CorpStandardRate;
            incomeTaxPayable = RoundMoney(taxableIncome * rate);
        }

        var totalPayable = RoundMoney(vatPayable + surtaxPayable + incomeTaxPayable);

        var notes = BuildNotes(s, isGeneral, totalSales, months, ownerDeduction);

        return new CompanyTaxEstimateDto
        {
            Year = input.Year,
            Quarter = input.Quarter,
            Parameters = CloneSettings(s),
            SpecialSales = special,
            OtherSales = otherSales,
            UninvoicedIncome = uninvoicedIncome,
            UninvoicedSalesExTax = uninvoicedExTax,
            OutputTax = outputTax,
            DeductibleInputTax = deductibleInputTax,
            VatPayable = vatPayable,
            SurtaxPayable = surtaxPayable,
            YtdIncome = ytdIncome,
            YtdExpense = ytdExpense,
            TaxableIncome = taxableIncome,
            IncomeTaxPayable = incomeTaxPayable,
            TotalPayable = totalPayable,
            Notes = notes
        };
    }

    /// <summary>经营所得个人所得税年度五级超额累进税率表（附录 B）。</summary>
    private static (decimal Rate, decimal QuickDeduction) OperatingBracket(decimal taxableIncome)
    {
        if (taxableIncome <= 30_000m) return (0.05m, 0m);
        if (taxableIncome <= 90_000m) return (0.10m, 1_500m);
        if (taxableIncome <= 300_000m) return (0.20m, 10_500m);
        if (taxableIncome <= 500_000m) return (0.30m, 40_500m);
        return (0.35m, 65_500m);
    }

    private static List<string> BuildNotes(
        CompanyTaxSettingDto s, bool isGeneral, decimal totalSales, int months, decimal ownerDeduction)
    {
        var notes = new List<string>
        {
            "本结果为内部经营测算（估算），不构成申报依据；请以主管税务机关要求和代账会计意见为准。"
        };
        if (isGeneral)
        {
            notes.Add("一般纳税人按本季票面销项税额 − 可抵扣进项税额估算；进项大于销项时本期按 0 计，留抵结转不在本期计算。");
            notes.Add("未开票收入未计入一般纳税人销项税额，请按实际申报口径确认；若已收款未开票，请按适用税率（6%/13% 等）另行申报。");
        }
        else
        {
            if (totalSales <= s.VatQuarterExempt)
            {
                notes.Add("本季不含税销售额未超过免征额：普票及未开票收入部分免征增值税，专票部分按征收率计税。");
            }
            else
            {
                notes.Add("本季不含税销售额超过免征额：全额按征收率计税。");
            }
            notes.Add("未开票收入只统计未关联有效销项发票、且分类标记为「增值税应税」的收入流水（利息收入、政府补贴、营业外收入等默认不计入），按含税金额 ÷ (1 + 征收率) 换算为不含税销售额。");
        }
        var isDeemed = s.IncomeTaxCollectionMode == CompanyIncomeTaxCollectionModes.Deemed;
        if (s.IncomeTaxKind == CompanyIncomeTaxKinds.Operating)
        {
            if (isDeemed)
            {
                notes.Add("所得税主体为个人独资/个体户（核定征收）：应纳税所得额按收入流水累计 × 应税所得率估算，" +
                          "不再扣除成本费用与投资者减除费用，按经营所得五级超额累进税率计税。");
            }
            else
            {
                notes.Add($"所得税主体为个人独资/个体户：经营所得按年度五级超额累进税率估算，投资者减除费用按截至季末 {months} 个月（{ownerDeduction:N2} 元）扣除。");
            }
        }
        else if (isDeemed)
        {
            notes.Add("所得税主体为有限责任公司（核定征收）：应纳税所得额按收入流水累计 × 应税所得率估算，不扣除成本费用；" +
                      "按小型微利上限判断适用小微实际税负或标准税率，未考虑纳税调整、股东分红个税。");
        }
        else
        {
            notes.Add("所得税主体为有限责任公司：应纳税所得额不超过小型微利上限时按小微实际税负估算，超过则全额按标准税率估算；未考虑以前年度亏损弥补、纳税调整、股东分红个税。");
        }
        if (isDeemed)
        {
            notes.Add($"核定应税所得率按 {FormatPercent(s.DeemedProfitRate)} 估算（可在税务参数中修改）；" +
                      "实际征收方式与应税所得率以税务机关核定通知为准，本工具不区分按收入核定 / 按成本费用核定。");
        }
        notes.Add("默认税率与优惠政策有执行期限（如小规模 1%、小微 5%、六税两费减半至 2027-12-31），到期或地方口径不同时请修改税务参数。");
        return notes;
    }

    private static CompanyTaxSettingDto CloneSettings(CompanyTaxSettingDto s) => new()
    {
        TaxpayerType = s.TaxpayerType,
        IncomeTaxKind = s.IncomeTaxKind,
        IncomeTaxCollectionMode = s.IncomeTaxCollectionMode,
        DeemedProfitRate = s.DeemedProfitRate,
        VatRate = s.VatRate,
        VatQuarterExempt = s.VatQuarterExempt,
        SurtaxRate = s.SurtaxRate,
        SurtaxHalved = s.SurtaxHalved,
        CorpSmallProfitThreshold = s.CorpSmallProfitThreshold,
        CorpSmallProfitRate = s.CorpSmallProfitRate,
        CorpStandardRate = s.CorpStandardRate,
        OwnerDeductionMonthly = s.OwnerDeductionMonthly,
        UpdatedAt = s.UpdatedAt
    };

    private static string FormatPercent(decimal rate)
        => (rate * 100m).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "%";

    private static decimal RoundMoney(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
