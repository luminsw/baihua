using Baihua.Contracts.CompanyAccounting;
using Baihua.Family.Tests.Helpers;
using Baihua.Modules.Family.Services.CompanyAccounting;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>I10b：所得税核定应税所得率征收估算（纯函数口径 + 服务持久化/校验）。</summary>
public class CompanyAccountingDeemedTaxTests : IDisposable
{
    private readonly CompanyAccountingTestHost _host = new();
    private CompanyAccountingService Svc => _host.Service;

    public void Dispose() => _host.Dispose();

    // ---------------- 纯函数：核定口径 ----------------

    [Fact]
    public void Defaults_AuditModeWithDeemedRateTenPercent()
    {
        var dto = new CompanyTaxSettingDto();
        Assert.Equal(CompanyIncomeTaxCollectionModes.Audit, dto.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, dto.DeemedProfitRate);
        Assert.Equal(CompanyIncomeTaxCollectionModes.Audit, CompanyTaxDefaults.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, CompanyTaxDefaults.DeemedProfitRate);
    }

    [Fact]
    public void CorporateDeemed_TaxableIsIncomeTimesProfitRate_IgnoresExpense()
    {
        // 查账：1000000 − 700000 = 300000 → 小微 5% = 15000
        var audit = Calc(Settings(), i =>
        {
            i.YtdIncome = 1_000_000m;
            i.YtdExpense = 700_000m;
        });
        Assert.Equal(300_000m, audit.TaxableIncome);
        Assert.Equal(15_000m, audit.IncomeTaxPayable);

        // 核定 10%：1000000 × 10% = 100000 → 小微 5% = 5000（不再扣成本费用）
        var deemed = Calc(Settings(s =>
        {
            s.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
            s.DeemedProfitRate = 0.10m;
        }), i =>
        {
            i.YtdIncome = 1_000_000m;
            i.YtdExpense = 700_000m;
        });
        Assert.Equal(100_000m, deemed.TaxableIncome);
        Assert.Equal(5_000m, deemed.IncomeTaxPayable);
        Assert.Equal(CompanyIncomeTaxCollectionModes.Deemed, deemed.Parameters.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, deemed.Parameters.DeemedProfitRate);
        Assert.Contains(deemed.Notes, n => n.Contains("核定征收") && n.Contains("不扣除成本费用"));
        Assert.Contains(deemed.Notes, n => n.Contains("核定应税所得率按 10% 估算"));
        Assert.Contains("不构成申报依据", deemed.Notes[0]);

        // 支出多少不影响核定应税所得额
        var higherExpense = Calc(Settings(s =>
        {
            s.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
            s.DeemedProfitRate = 0.08m;
        }), i =>
        {
            i.YtdIncome = 1_000_000m;
            i.YtdExpense = 1_000_000m;
        });
        Assert.Equal(80_000m, higherExpense.TaxableIncome);
        Assert.Equal(4_000m, higherExpense.IncomeTaxPayable);
        Assert.Contains(higherExpense.Notes, n => n.Contains("核定应税所得率按 8% 估算"));
    }

    [Fact]
    public void CorporateDeemed_WholeAmountRateSwitchAtSmallProfitThreshold()
    {
        // 40000000 × 10% = 4000000 > 3000000 → 全额 25% = 1000000
        var over = Calc(Settings(s =>
        {
            s.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
            s.DeemedProfitRate = 0.10m;
        }), i =>
        {
            i.YtdIncome = 40_000_000m;
            i.YtdExpense = 39_000_000m; // 核定下忽略，若误用查账口径则应纳税所得额 1000000
        });
        Assert.Equal(4_000_000m, over.TaxableIncome);
        Assert.Equal(1_000_000m, over.IncomeTaxPayable);

        // 边界：30000000 × 10% = 3000000 恰好等于上限 → 仍按小微 5% = 150000
        var boundary = Calc(Settings(s =>
        {
            s.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
            s.DeemedProfitRate = 0.10m;
        }), i => i.YtdIncome = 30_000_000m);
        Assert.Equal(3_000_000m, boundary.TaxableIncome);
        Assert.Equal(150_000m, boundary.IncomeTaxPayable);
    }

    [Fact]
    public void OperatingDeemed_NoOwnerDeduction_StillUsesFiveBracketProgressive()
    {
        // 2026 Q3（9 个月）：核定 10% → 1000000 × 10% = 100000 → 20% − 10500 = 9500
        var deemed = Calc(OperatingSettings(s =>
        {
            s.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
            s.DeemedProfitRate = 0.10m;
        }), i =>
        {
            i.Quarter = 3;
            i.YtdIncome = 1_000_000m;
            i.YtdExpense = 100_000m;
        });
        Assert.Equal(100_000m, deemed.TaxableIncome);
        Assert.Equal(9_500m, deemed.IncomeTaxPayable);
        Assert.Contains(deemed.Notes, n => n.Contains("个人独资/个体户（核定征收）"));
        Assert.Contains(deemed.Notes, n => n.Contains("不再扣除成本费用与投资者减除费用"));

        // 查账口径同输入：1000000 − 100000 − 5000×9 = 855000 → 35% − 65500 = 233750
        var audit = Calc(OperatingSettings(), i =>
        {
            i.Quarter = 3;
            i.YtdIncome = 1_000_000m;
            i.YtdExpense = 100_000m;
        });
        Assert.Equal(855_000m, audit.TaxableIncome);
        Assert.Equal(233_750m, audit.IncomeTaxPayable);
        Assert.DoesNotContain(audit.Notes, n => n.Contains("核定"));
    }

    [Fact]
    public void Deemed_RoundsTaxableIncomeToCents_AndZeroIncomeYieldsZeroTax()
    {
        // 123456.78 × 0.10 = 12345.678 → 四舍五入 12345.68 → 5% = 617.284 → 617.28
        var r = Calc(Settings(s =>
        {
            s.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
            s.DeemedProfitRate = 0.10m;
        }), i =>
        {
            i.YtdIncome = 123_456.78m;
            i.YtdExpense = 50_000m;
        });
        Assert.Equal(12_345.68m, r.TaxableIncome);
        Assert.Equal(617.28m, r.IncomeTaxPayable);

        // 收入为 0 → 应纳税所得额与所得税均为 0，说明仍给出核定比例
        var zero = Calc(Settings(s =>
        {
            s.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
            s.DeemedProfitRate = 0.10m;
        }), i =>
        {
            i.YtdIncome = 0m;
            i.YtdExpense = 5_000m;
        });
        Assert.Equal(0m, zero.TaxableIncome);
        Assert.Equal(0m, zero.IncomeTaxPayable);
        Assert.Contains(zero.Notes, n => n.Contains("核定应税所得率按 10% 估算"));
    }

    // ---------------- 服务：持久化、估算生效、校验 ----------------

    [Fact]
    public async Task UpdateTaxSettings_PersistsDeemedMode_AndEstimateSwitchesBackToAudit()
    {
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Income,
            Amount = 1_000_000m,
            Date = new DateTime(2025, 5, 10),
            Category = "主营业务收入"
        });
        await Svc.CreateTransactionAsync(new CompanyTransactionRequest
        {
            Type = CompanyTransactionTypes.Expense,
            Amount = 700_000m,
            Date = new DateTime(2025, 6, 1),
            Category = "外包服务"
        });

        // 默认查账征收
        var audit = await Svc.GetTaxEstimateAsync(2025, 2);
        Assert.Equal(CompanyIncomeTaxCollectionModes.Audit, audit.Parameters.IncomeTaxCollectionMode);
        Assert.Equal(300_000m, audit.TaxableIncome);
        Assert.Equal(15_000m, audit.IncomeTaxPayable);

        // 改为核定应税所得率 10%
        var req = SettingsUpdate();
        req.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
        req.DeemedProfitRate = 0.10m;
        var saved = await Svc.UpdateTaxSettingsAsync(req);
        Assert.Equal(CompanyIncomeTaxCollectionModes.Deemed, saved.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, saved.DeemedProfitRate);

        var persisted = await Svc.GetTaxSettingsAsync();
        Assert.Equal(CompanyIncomeTaxCollectionModes.Deemed, persisted.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, persisted.DeemedProfitRate);

        var deemed = await Svc.GetTaxEstimateAsync(2025, 2);
        Assert.Equal(CompanyIncomeTaxCollectionModes.Deemed, deemed.Parameters.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, deemed.Parameters.DeemedProfitRate);
        Assert.Equal(100_000m, deemed.TaxableIncome);
        Assert.Equal(5_000m, deemed.IncomeTaxPayable);
        Assert.Equal(audit.VatPayable, deemed.VatPayable);
        Assert.Equal(audit.SurtaxPayable, deemed.SurtaxPayable);
        Assert.Equal(audit.TotalPayable - 10_000m, deemed.TotalPayable);
        Assert.Contains(deemed.Notes, n => n.Contains("核定应税所得率按 10% 估算"));

        // 改回查账征收：恢复按成本费用扣除
        req.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Audit;
        await Svc.UpdateTaxSettingsAsync(req);
        var back = await Svc.GetTaxEstimateAsync(2025, 2);
        Assert.Equal(CompanyIncomeTaxCollectionModes.Audit, back.Parameters.IncomeTaxCollectionMode);
        Assert.Equal(300_000m, back.TaxableIncome);
        Assert.Equal(15_000m, back.IncomeTaxPayable);
        Assert.DoesNotContain(back.Notes, n => n.Contains("核定"));
    }

    [Fact]
    public async Task UpdateTaxSettings_RejectsInvalidCollectionModeAndDeemedRate()
    {
        var badMode = SettingsUpdate();
        badMode.IncomeTaxCollectionMode = "lump_sum";
        var exMode = await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateTaxSettingsAsync(badMode));
        Assert.Contains("征收方式", exMode.Message);

        var badRate = SettingsUpdate();
        badRate.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
        badRate.DeemedProfitRate = 1.5m;
        var exRate = await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateTaxSettingsAsync(badRate));
        Assert.Contains("核定应税所得率", exRate.Message);

        var negativeRate = SettingsUpdate();
        negativeRate.IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Deemed;
        negativeRate.DeemedProfitRate = -0.01m;
        await Assert.ThrowsAsync<ArgumentException>(() => Svc.UpdateTaxSettingsAsync(negativeRate));

        // 校验失败不落库：仍保持默认查账征收
        var persisted = await Svc.GetTaxSettingsAsync();
        Assert.Equal(CompanyIncomeTaxCollectionModes.Audit, persisted.IncomeTaxCollectionMode);
        Assert.Equal(0.10m, persisted.DeemedProfitRate);
    }

    // ---------------- 辅助 ----------------

    private static CompanyTaxSettingUpdateRequest SettingsUpdate() => new()
    {
        TaxpayerType = CompanyTaxpayerTypes.SmallScale,
        IncomeTaxKind = CompanyIncomeTaxKinds.Corporate,
        VatRate = 0.01m,
        VatQuarterExempt = 300_000m,
        SurtaxRate = 0.12m,
        SurtaxHalved = true,
        CorpSmallProfitThreshold = 3_000_000m,
        CorpSmallProfitRate = 0.05m,
        CorpStandardRate = 0.25m,
        OwnerDeductionMonthly = 5_000m
    };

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
}
