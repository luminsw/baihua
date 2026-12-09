using Baihua.Modules.Family.Services.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 源冷却（主动退避）的口径。
///
/// 断言的是「什么时候该跳过、什么时候必须照打」，不是「有没有记状态」：
/// 把 <c>nodata</c> 当成失败会把好端端的源冻住；把「全部冷却」当成可以跳过会让行情彻底消失且无法自愈；
/// 时钟回拨时继续冷却则会把源永久冻住。这三种错都很隐蔽，所以逐条锁死。
/// </summary>
public class StockSourceCooldownTests
{
    private static readonly TimeSpan Base = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Max = TimeSpan.FromMinutes(10);

    private sealed class Clock
    {
        public DateTime Now = new(2026, 12, 9, 10, 0, 0);
        public DateTime Read() => Now;
    }

    // ── 开冷却 / 复位 ────────────────────────────────────────────────────

    [Fact]
    public void Failure_OpensCooldown()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);

        cooldown.Report("eastmoney", StockSourceOutcome.Failure);

        Assert.True(cooldown.IsCooling("eastmoney"));
        Assert.Equal(1, cooldown.Failures("eastmoney"));
        Assert.Equal(Base, cooldown.Remaining("eastmoney"));
    }

    [Fact]
    public void Success_ResetsImmediately()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        cooldown.Report("eastmoney", StockSourceOutcome.Failure);

        cooldown.Report("eastmoney", StockSourceOutcome.Success);

        Assert.False(cooldown.IsCooling("eastmoney"));
        // 退避计数必须一起清零，否则恢复后再挂一次会直接跳到长冷却
        Assert.Equal(0, cooldown.Failures("eastmoney"));
        Assert.Null(cooldown.Remaining("eastmoney"));
    }

    /// <summary>
    /// 「源正常、这只票没数据」绝不能开冷却：填错一个代码就冻住好端端的源，
    /// 是第十六轮三态改造要避免的那类误判在退避侧的翻版。
    /// </summary>
    [Fact]
    public void NoData_NeitherOpensNorKeepsCooldown()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);

        cooldown.Report("tencent", StockSourceOutcome.NoData);
        Assert.False(cooldown.IsCooling("tencent"));

        cooldown.Report("tencent", StockSourceOutcome.Failure);
        Assert.True(cooldown.IsCooling("tencent"));

        cooldown.Report("tencent", StockSourceOutcome.NoData);
        Assert.False(cooldown.IsCooling("tencent"));
        Assert.Equal(0, cooldown.Failures("tencent"));
    }

    [Fact]
    public void UnknownSourceOrOutcome_IsIgnoredSafely()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);

        cooldown.Report("", StockSourceOutcome.Failure);
        cooldown.Report("   ", StockSourceOutcome.Failure);

        Assert.False(cooldown.IsCooling(""));
        // 未知 outcome 不是 failure：不能因此冻住源
        cooldown.Report("东财", "whatever");
        Assert.False(cooldown.IsCooling("东财"));
    }

    // ── 到期与退避 ──────────────────────────────────────────────────────

    [Fact]
    public void Cooldown_ExpiresAfterBaseWindow()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        cooldown.Report("eastmoney", StockSourceOutcome.Failure);

        clock.Now = clock.Now.AddSeconds(59);
        Assert.True(cooldown.IsCooling("eastmoney"));

        clock.Now = clock.Now.AddSeconds(1);
        Assert.False(cooldown.IsCooling("eastmoney"));
        // 到期只放行探测，不清零计数：还挂着就继续翻倍
        Assert.Equal(1, cooldown.Failures("eastmoney"));
    }

    [Fact]
    public void ConsecutiveFailures_BackOffExponentially()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);

        cooldown.Report("东财", StockSourceOutcome.Failure);
        Assert.Equal(Base, cooldown.Remaining("东财"));

        // 冷却到期后探测又失败 → 第二次，冷却翻倍
        clock.Now = clock.Now.AddMinutes(2);
        cooldown.Report("东财", StockSourceOutcome.Failure);
        Assert.Equal(TimeSpan.FromSeconds(120), cooldown.Remaining("东财"));

        clock.Now = clock.Now.AddMinutes(3);
        cooldown.Report("东财", StockSourceOutcome.Failure);
        Assert.Equal(TimeSpan.FromSeconds(240), cooldown.Remaining("东财"));
    }

    [Fact]
    public void Backoff_IsCappedAtMax()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read, Base, Max);

        for (var i = 0; i < 20; i++)
        {
            cooldown.Report("东财", StockSourceOutcome.Failure);
            clock.Now = clock.Now.AddHours(1);
        }

        cooldown.Report("东财", StockSourceOutcome.Failure);
        Assert.Equal(Max, cooldown.Remaining("东财"));
        // 上限必须真的生效：不能因为移位溢出变成负数或天文数字
        Assert.True(cooldown.DurationFor(20) <= Max);
        Assert.True(cooldown.DurationFor(64) <= Max);
        Assert.True(cooldown.DurationFor(int.MaxValue) <= Max);
    }

    [Fact]
    public void DurationFor_ScalesFromBase()
    {
        var cooldown = new StockSourceCooldown(() => DateTime.Now, Base, Max);

        Assert.Equal(Base, cooldown.DurationFor(1));
        Assert.Equal(TimeSpan.FromSeconds(120), cooldown.DurationFor(2));
        Assert.Equal(TimeSpan.FromSeconds(240), cooldown.DurationFor(3));
    }

    [Fact]
    public void ClockRollback_DoesNotFreezeSource()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        cooldown.Report("eastmoney", StockSourceOutcome.Failure);

        // 系统时间被调回 2 小时：Until 落在「未来」很远，若照常判定会把源冻 2 小时
        clock.Now = clock.Now.AddHours(-2);

        Assert.False(cooldown.IsCooling("eastmoney"));
        Assert.Null(cooldown.Remaining("eastmoney"));
    }

    [Fact]
    public void ClockRollback_ThenFailure_RecountsFromOne()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        cooldown.Report("eastmoney", StockSourceOutcome.Failure);
        cooldown.Report("eastmoney", StockSourceOutcome.Failure);
        Assert.Equal(2, cooldown.Failures("eastmoney"));

        clock.Now = clock.Now.AddHours(-5);
        cooldown.Report("eastmoney", StockSourceOutcome.Failure);

        // 回拨后重新起算，不能沿用旧计数把冷却拉到离谱的时长
        Assert.Equal(1, cooldown.Failures("eastmoney"));
        Assert.Equal(Base, cooldown.Remaining("eastmoney"));
    }

    // ── 维度 ─────────────────────────────────────────────────────────────

    /// <summary>
    /// 行情与 K 线是不同主机（push2 / push2his），实测会各自独立地挂，
    /// 所以 <c>eastmoney</c>（行情）与 <c>东财</c>（K 线）必须是两个互不影响的 key。
    /// </summary>
    [Fact]
    public void QuoteAndKlineKeys_AreIndependent()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);

        cooldown.Report("eastmoney", StockSourceOutcome.Failure);

        Assert.True(cooldown.IsCooling("eastmoney"));
        Assert.False(cooldown.IsCooling("东财"));
        Assert.False(cooldown.IsCooling("腾讯"));
    }

    // ── 跳过策略 ─────────────────────────────────────────────────────────

    [Fact]
    public void ShouldSkip_OnlyWhenAnotherSourceIsUsable()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        cooldown.Report("eastmoney", StockSourceOutcome.Failure);

        // 腾讯不在冷却 → 可以跳
        Assert.True(cooldown.ShouldSkip("eastmoney", hasAlternative: true));
        // 全部源都在冷却 → 一律不跳，否则行情彻底消失且无法自愈
        Assert.False(cooldown.ShouldSkip("eastmoney", hasAlternative: false));
        // 没在冷却的源永远不跳
        Assert.False(cooldown.ShouldSkip("tencent", hasAlternative: true));
    }

    private static readonly string[] KlineSources = ["东财", "腾讯", "腾讯 proxy"];

    [Fact]
    public void Plan_SkipsCoolingSourceWhenOthersUsable()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        cooldown.Report("东财", StockSourceOutcome.Failure);

        var plan = cooldown.Plan(KlineSources, s => s, out var skipped);

        Assert.Equal(new[] { "腾讯", "腾讯 proxy" }, plan);
        Assert.Equal(new[] { "东财" }, skipped);
    }

    [Fact]
    public void Plan_KeepsOrderAndSkipsEveryCoolingSource()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        cooldown.Report("东财", StockSourceOutcome.Failure);
        cooldown.Report("腾讯", StockSourceOutcome.Failure);

        var plan = cooldown.Plan(KlineSources, s => s, out var skipped);

        Assert.Equal(new[] { "腾讯 proxy" }, plan);
        Assert.Equal(new[] { "东财", "腾讯" }, skipped);
    }

    /// <summary>
    /// 全部冷却时必须原样全试：冷却只是少打几次，不是放弃。
    /// 这条是整组测试里最该锁死的一条——它一旦写反，行情会在一次网络抖动后永久消失。
    /// </summary>
    [Fact]
    public void Plan_TriesEverySourceWhenAllAreCooling()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        foreach (var s in KlineSources) cooldown.Report(s, StockSourceOutcome.Failure);

        var plan = cooldown.Plan(KlineSources, s => s, out var skipped);

        Assert.Equal(KlineSources, plan);
        Assert.Empty(skipped);
    }

    [Fact]
    public void Plan_WithoutAnyFailure_TriesEverySource()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);

        var plan = cooldown.Plan(KlineSources, s => s, out var skipped);

        Assert.Equal(KlineSources, plan);
        Assert.Empty(skipped);
    }

    [Fact]
    public void Plan_ExpiredCooldown_IsProbedAgain()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        cooldown.Report("东财", StockSourceOutcome.Failure);

        clock.Now = clock.Now.AddSeconds(61);
        var plan = cooldown.Plan(KlineSources, s => s, out var skipped);

        // 冷却到期后必须放一次探测过去，否则永远不知道源恢复了
        Assert.Equal(KlineSources, plan);
        Assert.Empty(skipped);
    }

    [Fact]
    public void Reset_ClearsEverything()
    {
        var clock = new Clock();
        var cooldown = new StockSourceCooldown(clock.Read);
        cooldown.Report("东财", StockSourceOutcome.Failure);

        cooldown.Reset();

        Assert.False(cooldown.IsCooling("东财"));
        Assert.Equal(0, cooldown.Failures("东财"));
    }
}
