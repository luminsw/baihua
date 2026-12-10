using Baihua.Contracts.Stock;
using System.Collections.Concurrent;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 估值序列的进程内缓存（按代码）。一次取值要拉 1400 行、约 200 KB，
/// 面板收起再展开、或页面重渲染都会重问一遍，不缓存的话每次点开都要等好几秒。
///
/// 新鲜度复用 <see cref="StockSessionClock"/>（收盘后有效到下次开盘），只把盘中 TTL 放宽到 15 分钟：
/// 分位是「过去 5 年里的位置」，PE 随价格动一点对第 42.1% 和第 42.3% 没有意义，
/// 5 分钟一拉纯属给外部接口送流量。
///
/// 失败**不缓存**：把「拉不到」缓存成「没有」，会让一次网络抖动在 15 分钟里都显示成「无估值数据」，
/// 和账本侧「缺数据不能默认 0」是同一条底线。
/// </summary>
public sealed class StockValuationCache
{
    /// <summary>盘中短 TTL。分位对盘中价格不敏感，取 15 分钟而不是日 K 的 5 分钟</summary>
    public static readonly TimeSpan IntradayTtl = TimeSpan.FromMinutes(15);

    /// <summary>条目上限。持仓 + 候选池最多几十只，纯粹防意外灌爆</summary>
    private const int DefaultCapacity = 256;

    private readonly ConcurrentDictionary<string, Entry> _map = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _clock;
    private readonly int _capacity;

    /// <param name="clock">取当前时间，默认本机时间；单测注入固定时钟</param>
    /// <param name="capacity">条目上限</param>
    public StockValuationCache(Func<DateTime>? clock = null, int capacity = DefaultCapacity)
    {
        _clock = clock ?? (() => DateTime.Now);
        _capacity = capacity > 0 ? capacity : DefaultCapacity;
    }

    private sealed record Entry(StockValuationDto Dto, DateTime FetchedAt);

    /// <summary>取缓存。命中要求：未过期。返回的是同一个 DTO 引用，调用方只读</summary>
    public bool TryGet(string code, out StockValuationDto dto)
    {
        dto = null!;
        if (!_map.TryGetValue(code, out var entry)) return false;
        if (!StockSessionClock.IsFresh(entry.FetchedAt, _clock(), IntradayTtl))
        {
            _map.TryRemove(code, out _);
            return false;
        }
        dto = entry.Dto;
        return true;
    }

    /// <summary>写入缓存。没有数据的 DTO 不写——见类注释「失败不缓存」</summary>
    public void Set(string code, StockValuationDto dto)
    {
        if (string.IsNullOrWhiteSpace(code) || !dto.HasData) return;

        _map[code] = new Entry(dto, _clock());
        if (_map.Count <= _capacity) return;

        var now = _clock();
        foreach (var (key, entry) in _map)
        {
            if (!StockSessionClock.IsFresh(entry.FetchedAt, now, IntradayTtl)) _map.TryRemove(key, out _);
        }
        if (_map.Count <= _capacity) return;

        foreach (var (key, _) in _map.OrderBy(x => x.Value.FetchedAt).Take(_map.Count - _capacity))
        {
            _map.TryRemove(key, out _);
        }
    }

    /// <summary>当前条目数（诊断/测试用）</summary>
    public int Count => _map.Count;
}
