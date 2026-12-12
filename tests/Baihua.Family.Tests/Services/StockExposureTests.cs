using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 跨账户同码合并敞口 + S5 减仓目标股数。
/// 行情源传 null（拉取抛异常被降级），市值 = 数量 × 成本价。
/// </summary>
public class StockExposureTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync(Action<FamilyDbContext> seed)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            seed(db);
            await db.SaveChangesAsync();
        }
        return factory;
    }

    private static StockPortfolioService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    private static void AddHolding(FamilyDbContext db, string code, string account, decimal shares, decimal cost)
        => db.StockHoldings.Add(new StockHolding
        {
            Code = code, Name = code, Shares = shares, CostPrice = cost, Account = account,
            OpenDate = DateTime.Today, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });

    [Fact]
    public async Task CrossAccount_CombinedWeightFlagsRowsWhenPerAccountRulesMiss()
    {
        // 招行：股票 3 万 + 现金 5 万 → 账户内 37.5%（不超配）
        // 华泰：股票 5 万、没记现金 → 该账户权重分母只有市值 = 100%，但只有 1 只持仓、未跟踪现金，
        //       按「≥3 只才判集中度」也不判超配
        // 合计：8 万 / 13 万 = 61.5% → 跨账户口径必须判减仓
        var factory = await NewDbAsync(db =>
        {
            AddHolding(db, "600036", "招行", 3000m, 10m);
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 50000m, UpdatedAt = DateTime.UtcNow });
            AddHolding(db, "600036", "华泰", 5000m, 10m);
        });
        var svc = NewService(factory);

        var portfolio = await svc.GetPortfolioAsync();

        var exposure = Assert.Single(portfolio.CodeExposures);
        Assert.Equal(2, exposure.AccountCount);
        Assert.True(exposure.Overweight);
        Assert.Equal(80000m, exposure.MarketValue);
        Assert.Equal(0.615m, Math.Round(exposure.Weight, 3), 3);
        // 目标市值/建议卖出金额按整手取整后可达值给出（见下方逐行分摊断言）

        // 两行都被升级为 reduce，并带上跨账户提示
        foreach (var row in portfolio.Holdings)
        {
            Assert.Equal("reduce", row.Action);
            Assert.Contains(row.Alerts, a => a.Contains("跨账户合计"));
            Assert.Equal(2, row.AccountCount);
        }

        // 合计口径 130000/3 = 43333 → 价 10 元、整手 4300 股为总目标；
        // 按市值占比分：招行 4300×30000/80000=1612.5→1600（余 12.5）、华泰 2687.5→2600（余 87.5），
        // 剩 100 股整手补给小数部分最大者（华泰）→ 招行 1600、华泰 2700
        var cmb = portfolio.Holdings.Single(r => r.Account == "招行");
        var htp = portfolio.Holdings.Single(r => r.Account == "华泰");
        Assert.Equal(1600m, cmb.TargetShares);
        Assert.Equal(1400m, cmb.SuggestSellShares);
        Assert.Equal(2700m, htp.TargetShares);
        Assert.Equal(2300m, htp.SuggestSellShares);
        Assert.Contains(cmb.Alerts, a => a.Contains("按合计口径 33.3%"));
        // 敞口建议金额与逐行建议对齐（整手取整后的实际可减金额）
        Assert.Equal(cmb.SuggestSellValue + htp.SuggestSellValue, exposure.SuggestSellValue);
        Assert.Equal(80000m - exposure.SuggestSellValue, exposure.TargetMarketValue);
    }

    [Fact]
    public async Task CrossAccount_ExposureListsAccountDistribution()
    {
        var factory = await NewDbAsync(db =>
        {
            AddHolding(db, "600036", "招行", 3000m, 10m);
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 50000m, UpdatedAt = DateTime.UtcNow });
            AddHolding(db, "600036", "华泰", 5000m, 10m);
        });
        var svc = NewService(factory);

        var exposure = Assert.Single((await svc.GetPortfolioAsync()).CodeExposures);

        Assert.Equal(2, exposure.Accounts.Count);
        Assert.StartsWith("招行", exposure.Accounts[0]);   // 按录入顺序给出账户分布
        Assert.StartsWith("华泰", exposure.Accounts[1]);
        Assert.Contains("30,000", exposure.Accounts[0]);
        Assert.Contains("50,000", exposure.Accounts[1]);
    }

    [Fact]
    public async Task ReduceTarget_GivesSharesAndAmount()
    {
        var factory = await NewDbAsync(db =>
        {
            AddHolding(db, "600036", "招行", 1000m, 10m);   // 市值 10000，现金 1000 → 90.9%
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 1000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = NewService(factory);

        var row = Assert.Single((await svc.GetPortfolioAsync()).Holdings);

        Assert.Equal("reduce", row.Action);
        // 分母 11000 → 目标市值 3666.67 → 股价 10 元、100 股取整 = 300 股
        Assert.Equal(300m, row.TargetShares);
        Assert.Equal(700m, row.SuggestSellShares);
        Assert.Equal(7000m, row.SuggestSellValue);
        Assert.Contains(row.Alerts, a => a.Contains("建议卖出 700 股"));
        // 单账户不该多出一条跨账户提示
        Assert.DoesNotContain(row.Alerts, a => a.Contains("跨账户"));
        Assert.Equal(1, row.AccountCount);
    }

    [Fact]
    public async Task Sell_WithoutAccount_WhenHeldInMultipleAccounts_HintsAccount()
    {
        var factory = await NewDbAsync(db =>
        {
            AddHolding(db, "600036", "招行", 100m, 10m);
            AddHolding(db, "600036", "华泰", 100m, 10m);
        });
        var svc = NewService(factory);

        var result = await svc.SellAsync(new StockSellRequest { Code = "600036", Shares = 10m, Price = 11m });

        Assert.False(result.Success);
        Assert.Contains("请指定账户", result.Message);
    }

    [Fact]
    public async Task ReduceTarget_ZeroLotHolding_SellsNonRoundShares()
    {
        // 导入来的零股 1037 股：目标 300 股，建议卖 737 股（卖出不要求整手）
        var factory = await NewDbAsync(db =>
        {
            AddHolding(db, "600036", "招行", 1037m, 10m);
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 1000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = NewService(factory);

        var row = Assert.Single((await svc.GetPortfolioAsync()).Holdings);

        Assert.Equal(300m, row.TargetShares);
        Assert.Equal(737m, row.SuggestSellShares);
    }

    [Fact]
    public async Task ReduceTarget_FollowsSavedKnob()
    {
        // 与 ReduceTarget_GivesSharesAndAmount 同一笔持仓：默认目标 1/3 → 300 股，改成 50% → 500 股
        var factory = await NewDbAsync(db =>
        {
            AddHolding(db, "600036", "招行", 1000m, 10m);
            db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = 1000m, UpdatedAt = DateTime.UtcNow });
        });
        var svc = NewService(factory);
        var saved = await svc.SaveRuleThresholdAsync(
            new StockRuleThresholdUpdateRequest { Rule = "reducetarget", Value = 0.50m });
        Assert.True(saved.Success);

        var row = Assert.Single((await svc.GetPortfolioAsync()).Holdings);

        Assert.Equal("reduce", row.Action);
        Assert.Equal(500m, row.TargetShares);
        Assert.Equal(500m, row.SuggestSellShares);
        Assert.Equal(5000m, row.SuggestSellValue);
        Assert.Contains(row.Alerts, a => a.Contains("按规则应减到 50%"));
    }
}
