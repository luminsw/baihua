using Baihua.Contracts.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 投资政策单的纯规则：期限 → 股票上限，回撤 → 实际仓位，两者取小后按 5% 取整。
///
/// 这些数字将来会被用户当成「我的钱该怎么分」的依据，所以每个分档都要钉住：
/// 改一个常数（比如股票极端回撤从 40% 改成 30%）就会让所有人的股票比例变大一档，
/// 没有这些用例就只能靠肉眼发现。
/// </summary>
public class StockAllocationRulesTests
{
    [Fact]
    public void 三年期限与两成回撤给出五成股票()
    {
        var t = StockAllocationRules.Compute(3m, 20m);

        // 期限 3 年 → 上限 60%；回撤 20/40 → 50%；取小 50%
        Assert.Equal(50m, t.StockPct);
        Assert.Equal(40m, t.BondPct);
        Assert.Equal(10m, t.CashPct);
        Assert.Equal(StockAllocationRisk.Steady, t.Risk);
        Assert.False(t.Manual);
    }

    [Fact]
    public void 一年以内要用的钱股票不超过三成()
    {
        // 回撤给到 50% 也不放开：期限是硬上限，钱明年要用就不该拿五成去赌
        var t = StockAllocationRules.Compute(1m, 50m);

        Assert.Equal(30m, t.StockPct);
        Assert.Equal(60m, t.BondPct);
        Assert.Equal(10m, t.CashPct);
    }

    [Fact]
    public void 回撤预算先于期限生效时按回撤定()
    {
        // 8 年期限上限 80%，但只能忍 15% 回撤 → 15/40 = 37.5% → 向下取整 35%
        var t = StockAllocationRules.Compute(8m, 15m);

        Assert.Equal(35m, t.StockPct);
        Assert.Equal(55m, t.BondPct);
        Assert.Equal(StockAllocationRisk.Conservative, t.Risk);
    }

    [Fact]
    public void 长期且能忍四成回撤时给到股票上限()
    {
        var t = StockAllocationRules.Compute(10m, 40m);

        Assert.Equal(StockAllocationRules.MaxStockPct, t.StockPct);
        Assert.Equal(0m, t.BondPct);
        Assert.Equal(10m, t.CashPct);
        Assert.Equal(StockAllocationRisk.Aggressive, t.Risk);
        // 三项合计永远 100
        Assert.Equal(100m, t.StockPct + t.BondPct + t.CashPct);
    }

    [Fact]
    public void 一分不亏时股票为零且债券吃掉剩下的()
    {
        var t = StockAllocationRules.Compute(5m, 0m);

        Assert.Equal(0m, t.StockPct);
        Assert.Equal(90m, t.BondPct);
        Assert.Equal(10m, t.CashPct);
        Assert.Equal(StockAllocationRisk.Conservative, t.Risk);
    }

    [Fact]
    public void 未填期限按三年推导并说明()
    {
        var t = StockAllocationRules.Compute(0m, 20m);

        Assert.Equal(50m, t.StockPct);
        Assert.Contains(t.Notes, n => n.Contains("没填投资年限"));
    }

    [Fact]
    public void 期限上限按区间分档()
    {
        Assert.Equal(30m, StockAllocationRules.TermCapPct(2m));
        Assert.Equal(60m, StockAllocationRules.TermCapPct(3m));
        Assert.Equal(60m, StockAllocationRules.TermCapPct(4.9m));
        Assert.Equal(80m, StockAllocationRules.TermCapPct(5m));
        Assert.Equal(80m, StockAllocationRules.TermCapPct(9.9m));
        Assert.Equal(90m, StockAllocationRules.TermCapPct(10m));
    }

    [Fact]
    public void 手动比例齐全且合计一百时按手动()
    {
        var t = StockAllocationRules.Resolve(3m, 20m, 60m, 30m, 10m);

        Assert.True(t.Manual);
        Assert.Equal(60m, t.StockPct);
        Assert.Equal(30m, t.BondPct);
        Assert.Equal(10m, t.CashPct);
        Assert.Equal(StockAllocationRisk.Balanced, t.Risk);
    }

    [Fact]
    public void 手动比例合计不等于一百时回落推导并说明()
    {
        var t = StockAllocationRules.Resolve(3m, 20m, 50m, 30m, 10m);

        Assert.False(t.Manual);
        Assert.Equal(50m, t.StockPct);   // 回落成规则推导的 50/40/10
        Assert.Contains(t.Notes, n => n.Contains("不等于 100%"));
    }

    [Fact]
    public void 手动比例只填一项时按规则推导()
    {
        var t = StockAllocationRules.Resolve(3m, 20m, 60m, null, null);

        Assert.False(t.Manual);
        Assert.Equal(50m, t.StockPct);
    }

    [Fact]
    public void 股票超配时给出卖出金额()
    {
        var targets = StockAllocationRules.Compute(3m, 20m);   // 50/40/10
        var gaps = StockAllocationRules.Compare(targets, 78000m, 22000m);

        var stock = gaps.Single(g => g.Bucket == "stock");
        Assert.Equal(50m, stock.TargetPct);
        Assert.Equal(78m, stock.ActualPct);
        Assert.Equal("over", stock.Action);
        // (78 - 50)% × 100,000 = 28,000
        Assert.Equal(28000m, stock.Amount);

        var cash = gaps.Single(g => g.Bucket == "cash");
        Assert.Equal("over", cash.Action);
        Assert.Equal(12000m, cash.Amount);
    }

    [Fact]
    public void 偏离在容忍带内时不用动()
    {
        var targets = StockAllocationRules.Compute(3m, 20m);   // 股票目标 50%
        var gaps = StockAllocationRules.Compare(targets, 52000m, 48000m);

        var stock = gaps.Single(g => g.Bucket == "stock");
        Assert.Equal("hold", stock.Action);
        Assert.Equal(0m, stock.Amount);
    }

    [Fact]
    public void 债券只给目标金额因为账本里没有它()
    {
        var targets = StockAllocationRules.Compute(3m, 20m);
        var gaps = StockAllocationRules.Compare(targets, 78000m, 22000m);

        var bond = gaps.Single(g => g.Bucket == "bond");
        Assert.Null(bond.ActualPct);
        Assert.Equal("self", bond.Action);
        Assert.Equal(40000m, bond.TargetAmount);
    }

    [Fact]
    public void 账本为空时不给偏离()
    {
        var targets = StockAllocationRules.Compute(3m, 20m);

        Assert.Empty(StockAllocationRules.Compare(targets, 0m, 0m));
    }

    [Fact]
    public void 风险档位按股票比例分四档()
    {
        Assert.Equal(StockAllocationRisk.Conservative, StockAllocationRules.RiskOf(39m));
        Assert.Equal(StockAllocationRisk.Conservative, StockAllocationRules.RiskOf(0m));
        Assert.Equal(StockAllocationRisk.Steady, StockAllocationRules.RiskOf(40m));
        Assert.Equal(StockAllocationRisk.Balanced, StockAllocationRules.RiskOf(60m));
        Assert.Equal(StockAllocationRisk.Aggressive, StockAllocationRules.RiskOf(80m));
        Assert.Equal(StockAllocationRisk.Aggressive, StockAllocationRules.RiskOf(90m));
    }
}
