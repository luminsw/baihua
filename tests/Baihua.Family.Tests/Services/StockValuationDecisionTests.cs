using Baihua.Contracts.Stock;
using Baihua.Modules.Family.Services.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 估值分位进决策的口径：S3 过热提醒（贵 → 复核）+ 事实文本（给 AI/人看的可核对数字）。
///
/// 证据纪律回归：这里只允许「贵 → 提醒」方向的断言，
/// 任何「便宜 → 加分/买入」的断言都不该出现在这个文件里（证据没攒出来之前不进评分）。
/// </summary>
public class StockValuationDecisionTests
{
    private static StockValuationDto V(decimal? pe = null, decimal? pb = null, decimal? ps = null, string? error = null, string code = "600519")
        => new() { Code = code, PePct5y = pe, PbPct5y = pb, PsPct5y = ps, Error = error };

    private static StockHoldingDto H(string action = "hold") => new()
    {
        Code = "600519", Name = "贵州茅台", Action = action, CostPrice = 1000m, Shares = 100
    };

    // ---- FactLine ----

    [Fact]
    public void FactLine_逐项列出可算的分位()
    {
        var line = StockValuationDecision.FactLine(V(pe: 85m, pb: 72m, ps: 40m));
        Assert.NotNull(line);
        Assert.Contains("PE 5 年分位 85%", line);
        Assert.Contains("PB 5 年分位 72%", line);
        Assert.Contains("PS 5 年分位 40%", line);
    }

    [Fact]
    public void FactLine_只有一个分位时只列那一个()
    {
        var line = StockValuationDecision.FactLine(V(pe: 30m));
        Assert.Equal("PE 5 年分位 30%", line);
    }

    [Fact]
    public void FactLine_一个分位都没有时返回null()
    {
        Assert.Null(StockValuationDecision.FactLine(V()));
    }

    [Fact]
    public void FactLine_取数失败返回null()
    {
        Assert.Null(StockValuationDecision.FactLine(V(pe: 85m, error: "网络不通")));
    }

    // ---- OverheatAlert ----

    [Fact]
    public void OverheatAlert_PE分位超过阈值触发()
    {
        var alert = StockValuationDecision.OverheatAlert(V(pe: 85m));
        Assert.NotNull(alert);
        Assert.Contains("估值过热", alert);
        Assert.Contains("85%", alert);
        Assert.Contains("S3", alert);
    }

    [Fact]
    public void OverheatAlert_恰好等于阈值不触发()
    {
        // 档位口径：≤80 仍是「偏高」，>80 才是「贵」（与 StockUiText.ValuationBand 一致）
        Assert.Null(StockValuationDecision.OverheatAlert(V(pe: 80m)));
    }

    [Fact]
    public void OverheatAlert_PE不可算时退回PB()
    {
        var alert = StockValuationDecision.OverheatAlert(V(pb: 85m));
        Assert.NotNull(alert);
        Assert.Contains("PB 5 年分位 85%", alert);
    }

    [Fact]
    public void OverheatAlert_PE可算且不贵时不再看PB()
    {
        // S3 的口径是盈利收益率分位（PE）；PE 正常时 PB 再高也不越权替它下结论
        Assert.Null(StockValuationDecision.OverheatAlert(V(pe: 50m, pb: 90m)));
    }

    [Fact]
    public void OverheatAlert_都取不到时返回null()
    {
        Assert.Null(StockValuationDecision.OverheatAlert(V()));
        Assert.Null(StockValuationDecision.OverheatAlert(V(error: "超时")));
        Assert.Null(StockValuationDecision.OverheatAlert(null));
    }

    // ---- ApplyOverheatAlerts ----

    [Fact]
    public void ApplyOverheatAlerts_触发的hold提升为review并加提示()
    {
        var h = H();
        StockValuationDecision.ApplyOverheatAlerts(new[] { h }, new[] { V(pe: 90m) });

        Assert.Equal("review", h.Action);
        Assert.Contains(h.Alerts, a => a.Contains("估值过热"));
    }

    [Fact]
    public void ApplyOverheatAlerts_review和reduce不降级()
    {
        var review = H("review");
        var reduce = H("reduce");
        StockValuationDecision.ApplyOverheatAlerts(new[] { review, reduce }, new[] { V(pe: 90m) });

        Assert.Equal("review", review.Action);
        Assert.Equal("reduce", reduce.Action);
    }

    [Fact]
    public void ApplyOverheatAlerts_重复应用不产生重复提示()
    {
        var h = H();
        var v = new[] { V(pe: 90m) };
        StockValuationDecision.ApplyOverheatAlerts(new[] { h }, v);
        StockValuationDecision.ApplyOverheatAlerts(new[] { h }, v);

        Assert.Single(h.Alerts.Where(a => a.Contains("估值过热")).ToList());
    }

    [Fact]
    public void ApplyOverheatAlerts_估值缺失或出错的持仓不动()
    {
        var missing = H();
        var errored = H();
        StockValuationDecision.ApplyOverheatAlerts(
            new[] { missing, errored },
            new[] { V(code: "000001", pe: 90m), V(pe: 90m, error: "取数失败") });

        // 000001 那条不是 600519 的估值；600519 的估值带 Error，应被跳过
        Assert.Equal("hold", missing.Action);
        Assert.Empty(missing.Alerts);
        Assert.Equal("hold", errored.Action);
        Assert.Empty(errored.Alerts);
    }

    // ---- 文案格式：字面 %、无空格（CI 的 invariant culture 也必须长这样）----

    [Fact]
    public void 文案百分比是字面百分号无空格()
    {
        var alert = StockValuationDecision.OverheatAlert(V(pe: 85m))!;
        var line = StockValuationDecision.FactLine(V(pe: 31m))!;

        Assert.DoesNotContain(" %", alert);
        Assert.DoesNotContain(" %", line);
        Assert.Contains("31%", line);
    }
}
