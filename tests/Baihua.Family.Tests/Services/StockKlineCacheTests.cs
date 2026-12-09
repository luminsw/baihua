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
/// 日 K 缓存的「新鲜度」判定。
/// 这里断言的是「什么时候可以复用、什么时候必须重拉」，不是「缓存能不能存」：
/// 拿过期日 K 算 ATR 会让止损位偏移，算前瞻收益会让命中率出错，而这两种错都看不出来。
/// </summary>
public class StockKlineCacheTests
{
    private static List<string> Rows(int n = 3)
    {
        var rows = new List<string>(n);
        var d = new DateTime(2026, 12, 1);
        for (var i = 0; i < n; i++) rows.Add($"{d.AddDays(i):yyyy-MM-dd},10.00,10.50,10.80,9.90");
        return rows;
    }

    [Fact]
    public void Intraday_HitsWithinFiveMinutes()
    {
        var now = new DateTime(2026, 12, 9, 10, 0, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, Rows());

        now = now.AddMinutes(4);

        Assert.True(cache.TryGet("600036", 150, out var rows));
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public void Intraday_ExpiresAfterFiveMinutes()
    {
        var now = new DateTime(2026, 12, 9, 10, 0, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, Rows());

        now = now.AddMinutes(6);

        Assert.False(cache.TryGet("600036", 150, out _));
        // 失效即移除，不留「看着有、其实过期」的条目
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void AfterClose_StillFreshSameEvening()
    {
        // 15:30 抓的当日 K 线已经定稿，晚上再看不必重拉
        var now = new DateTime(2026, 12, 9, 15, 30, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, Rows());

        now = new DateTime(2026, 12, 9, 22, 0, 0);

        Assert.True(cache.TryGet("600036", 150, out _));
    }

    [Fact]
    public void AfterClose_StillFreshBeforeNextOpen()
    {
        var now = new DateTime(2026, 12, 9, 15, 30, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, Rows());

        now = new DateTime(2026, 12, 10, 8, 30, 0);

        Assert.True(cache.TryGet("600036", 150, out _));
    }

    [Fact]
    public void AfterClose_ExpiresOnceNextSessionOpens()
    {
        // 次日 09:15 之后当日 K 线开始变动，昨天的缓存不能再用
        var now = new DateTime(2026, 12, 9, 15, 30, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, Rows());

        now = new DateTime(2026, 12, 10, 9, 30, 0);

        Assert.False(cache.TryGet("600036", 150, out _));
    }

    [Fact]
    public void FridayAfterClose_StaysFreshAcrossWeekend()
    {
        // 2026-12-11 是周五。周末不开盘，日 K 不会变，缓存不该在周六失效
        var now = new DateTime(2026, 12, 11, 15, 30, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, Rows());

        now = new DateTime(2026, 12, 13, 20, 0, 0);

        Assert.True(cache.TryGet("600036", 150, out _));
    }

    [Fact]
    public void FridayAfterClose_ExpiresMondayOpen()
    {
        var now = new DateTime(2026, 12, 11, 15, 30, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, Rows());

        now = new DateTime(2026, 12, 14, 9, 20, 0);

        Assert.False(cache.TryGet("600036", 150, out _));
    }

    [Fact]
    public void LargerRequest_Refetches()
    {
        // 之前只要 30 日，现在要 150 日：行数不够，必须重拉
        var now = new DateTime(2026, 12, 9, 15, 30, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 30, Rows());

        Assert.False(cache.TryGet("600036", 150, out _));
        Assert.True(cache.TryGet("600036", 30, out _));
    }

    [Fact]
    public void SmallerRequest_HitsEntryWithMoreDays()
    {
        var now = new DateTime(2026, 12, 9, 15, 30, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, Rows());

        Assert.True(cache.TryGet("600036", 30, out _));
    }

    [Fact]
    public void EmptyRows_NotStored()
    {
        // 把「拉不到」缓存成「没有」，会让失败在 TTL 内一直显形为「无数据」
        var now = new DateTime(2026, 12, 9, 15, 30, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, new List<string>());

        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet("600036", 150, out _));
    }

    [Fact]
    public void Capacity_EvictsOldest()
    {
        var now = new DateTime(2026, 12, 9, 15, 30, 0);
        var cache = new StockKlineCache(() => now, capacity: 2);

        cache.Set("A", 30, Rows());
        now = now.AddSeconds(10);
        cache.Set("B", 30, Rows());
        now = now.AddSeconds(10);
        cache.Set("C", 30, Rows());

        Assert.Equal(2, cache.Count);
        Assert.False(cache.TryGet("A", 30, out _));
        Assert.True(cache.TryGet("B", 30, out _));
        Assert.True(cache.TryGet("C", 30, out _));
    }

    [Fact]
    public void ClockRollback_TreatedAsStale()
    {
        // 系统时间被调回、或多机时钟不同步：宁多重拉一次，也不能把「未来抓的」当新鲜
        var now = new DateTime(2026, 12, 9, 10, 0, 0);
        var cache = new StockKlineCache(() => now);
        cache.Set("600036", 150, Rows());

        now = new DateTime(2026, 12, 9, 9, 0, 0);

        Assert.False(cache.TryGet("600036", 150, out _));
    }

    [Fact]
    public void IsFresh_MatchesIntradayBoundary()
    {
        var fetched = new DateTime(2026, 12, 9, 10, 0, 0);

        Assert.True(StockKlineCache.IsFresh(fetched, fetched.AddMinutes(4)));
        Assert.False(StockKlineCache.IsFresh(fetched, fetched.AddMinutes(5)));
        Assert.False(StockKlineCache.IsFresh(fetched, fetched.AddMinutes(20)));
    }
}
