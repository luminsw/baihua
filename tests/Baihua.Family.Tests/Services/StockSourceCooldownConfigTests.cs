using Baihua.Modules.Family.Services.Stock;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 冷却时长可配（<c>Stock:CooldownBaseSeconds</c> / <c>Stock:CooldownMaxSeconds</c>）的边界。
///
/// 这类「读配置」最容易出的错是**静默变成 0 或负数**：时间跨度取 0 会让冷却形同虚设，
/// 取负数会让 <c>Until</c> 落在过去、退避彻底失效且没有任何报错。所以非法值必须回退到默认，
/// 且默认值要和改造前完全一致（60s / 10min），不能因为「顺便调优」悄悄改动线上行为。
/// </summary>
public class StockSourceCooldownConfigTests
{
    private static readonly TimeSpan DefaultBase = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultMax = TimeSpan.FromMinutes(10);

    private static IConfiguration Config(params (string Key, string? Value)[] pairs)
    {
        var dict = pairs
            .Where(p => p.Value is not null)
            .ToDictionary(p => p.Key, p => p.Value);
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    /// <summary>第 1 次失败、以及足够多次失败后的冷却时长，用来一次性看清 base 与 max</summary>
    private static (TimeSpan Base, TimeSpan Max) Durations(StockSourceCooldown cooldown)
        => (cooldown.DurationFor(1), cooldown.DurationFor(40));

    [Fact]
    public void NoConfiguration_UsesDefaults()
    {
        var (b, m) = Durations(StockSourceCooldown.FromConfiguration(null));

        Assert.Equal(DefaultBase, b);
        Assert.Equal(DefaultMax, m);
    }

    [Fact]
    public void MissingKeys_UsesDefaults()
    {
        var (b, m) = Durations(StockSourceCooldown.FromConfiguration(Config()));

        Assert.Equal(DefaultBase, b);
        Assert.Equal(DefaultMax, m);
    }

    [Fact]
    public void ValidValues_AreApplied()
    {
        var cooldown = StockSourceCooldown.FromConfiguration(Config(
            (StockSourceCooldown.BaseSecondsKey, "30"),
            (StockSourceCooldown.MaxSecondsKey, "300")));

        var (b, m) = Durations(cooldown);

        Assert.Equal(TimeSpan.FromSeconds(30), b);
        Assert.Equal(TimeSpan.FromMinutes(5), m);
        // 中间档仍按 2^(n-1) 递增：30s → 60s → 120s
        Assert.Equal(TimeSpan.FromSeconds(120), cooldown.DurationFor(3));
    }

    [Theory]
    [InlineData("abc")]      // 非数字
    [InlineData("0")]        // 零：冷却形同虚设
    [InlineData("-30")]      // 负数：Until 落在过去，退避失效
    [InlineData("NaN")]      // 浮点解析成功但不是有效秒数
    [InlineData("Infinity")]
    [InlineData("")]         // 空串视同缺失
    public void InvalidBase_FallsBackToDefault(string raw)
    {
        var cooldown = StockSourceCooldown.FromConfiguration(Config(
            (StockSourceCooldown.BaseSecondsKey, raw),
            (StockSourceCooldown.MaxSecondsKey, "600")));

        var (b, m) = Durations(cooldown);

        Assert.Equal(DefaultBase, b);
        Assert.Equal(TimeSpan.FromMinutes(10), m);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    public void InvalidMax_FallsBackToDefault(string raw)
    {
        var cooldown = StockSourceCooldown.FromConfiguration(Config(
            (StockSourceCooldown.BaseSecondsKey, "30"),
            (StockSourceCooldown.MaxSecondsKey, raw)));

        var (b, m) = Durations(cooldown);

        Assert.Equal(TimeSpan.FromSeconds(30), b);
        Assert.Equal(DefaultMax, m);
    }

    /// <summary>max &lt; base 的配置不该让「退避」退化成「每次更短」</summary>
    [Fact]
    public void MaxBelowBase_IsRaisedToBase()
    {
        var cooldown = StockSourceCooldown.FromConfiguration(Config(
            (StockSourceCooldown.BaseSecondsKey, "600"),
            (StockSourceCooldown.MaxSecondsKey, "60")));

        var (b, m) = Durations(cooldown);

        Assert.Equal(TimeSpan.FromMinutes(10), b);
        Assert.Equal(TimeSpan.FromMinutes(10), m);
    }

    /// <summary>填一个天文数字也不能把源永久冻住</summary>
    [Fact]
    public void AbsurdlyLargeValue_IsClamped()
    {
        var cooldown = StockSourceCooldown.FromConfiguration(Config(
            (StockSourceCooldown.BaseSecondsKey, "1e12"),
            (StockSourceCooldown.MaxSecondsKey, "1e12")));

        var (b, _) = Durations(cooldown);

        Assert.Equal(TimeSpan.FromDays(365), b);
    }
}