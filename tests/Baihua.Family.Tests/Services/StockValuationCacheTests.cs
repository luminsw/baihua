using Baihua.Contracts.Stock;
using Baihua.Modules.Family.Services.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 估值缓存的「什么时候可以复用」。断言的是时间语义，不是字典能存几个键：
/// 拿过期分位给用户看不会报错，只会让「便宜」多挂一天。
/// </summary>
public class StockValuationCacheTests
{
    private static StockValuationDto Dto(string code = "600036")
        => new() { Code = code, TradeDate = new DateTime(2026, 12, 10), PeTtm = 7.01m, PePct5y = 18.4m };

    [Fact]
    public void 盘内十五分钟内命中()
    {
        var now = new DateTime(2026, 12, 10, 10, 0, 0);
        var cache = new StockValuationCache(() => now);
        cache.Set("600036", Dto());

        now = now.AddMinutes(14);
        Assert.True(cache.TryGet("600036", out var dto));
        Assert.Equal(18.4m, dto.PePct5y);

        now = now.AddMinutes(2);   // 累计 16 分钟，超过盘中 TTL
        Assert.False(cache.TryGet("600036", out _));
    }

    /// <summary>收盘后抓到的那一份，到次日开盘前都算新鲜——同一天反复展开面板不该重拉 1400 行。</summary>
    [Fact]
    public void 收盘后抓到的有效到次日开盘()
    {
        var fetched = new DateTime(2026, 12, 10, 15, 30, 0);
        var now = fetched;
        var cache = new StockValuationCache(() => now);
        cache.Set("600036", Dto());

        now = new DateTime(2026, 12, 10, 22, 0, 0);
        Assert.True(cache.TryGet("600036", out _));

        // 次日 09:15 集合竞价开始：当日估值开始变，缓存作废
        now = new DateTime(2026, 12, 11, 9, 16, 0);
        Assert.False(cache.TryGet("600036", out _));
    }

    /// <summary>
    /// 失败不缓存：把「拉不到」缓存成「没有」，一次网络抖动会在 15 分钟里都显示成「无估值数据」，
    /// 而用户无法分辨是自己代码写错还是网络问题。
    /// </summary>
    [Fact]
    public void 失败结果不进缓存()
    {
        var cache = new StockValuationCache(() => new DateTime(2026, 12, 10, 10, 0, 0));
        cache.Set("600036", new StockValuationDto { Code = "600036", Error = "返回数据为空" });

        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet("600036", out _));
    }

    [Fact]
    public void 条目上限生效()
    {
        var cache = new StockValuationCache(() => new DateTime(2026, 12, 10, 10, 0, 0), capacity: 2);
        cache.Set("600036", Dto("600036"));
        cache.Set("600519", Dto("600519"));
        cache.Set("000001", Dto("000001"));

        Assert.True(cache.Count <= 2);
    }
}
