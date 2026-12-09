using System.Collections.Concurrent;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 日 K 的进程内缓存（按代码），把「展开一次面板 = 打几十次行情接口」压成「每个代码一次」。
///
/// 为什么不用固定 TTL：日 K 的「新鲜」不是时间问题，是交易日问题。
/// 收盘后（≥15:05）抓到的那根已经定稿，次日开盘前再拉也是同一份；
/// 盘中抓到的，当日 K 线还在动，几分钟后最高/最低就变了。
/// 固定 30 分钟会在收盘后重复拉几十次；固定 24 小时会在次日开盘后继续拿旧数据
/// 去算「今天」的 ATR，止损位跟着漂。所以按「抓取时刻是否已收盘」分两档。
///
/// 刻意**不做**「接口挂了就回旧值」的降级：过期 K 线算出的止损位、前瞻收益、命中率
/// 都会错，但错得看不出来。宁可返回空，让上层把「没行情」显形——
/// 这和账本侧「缺数据不能默认 0」是同一条底线。
/// </summary>
public sealed class StockKlineCache
{
    /// <summary>盘中短 TTL：当日那根 K 线还在变（高低点会改写 ATR）</summary>
    public static readonly TimeSpan IntradayTtl = TimeSpan.FromMinutes(5);

    /// <summary>收盘判定时刻。A 股 15:00 收盘，留 5 分钟等数据源把当日那根定稿</summary>
    public static readonly TimeSpan CloseTime = new(15, 5, 0);

    /// <summary>开盘判定时刻：集合竞价开始，此后当日 K 线开始变动</summary>
    public static readonly TimeSpan OpenTime = new(9, 15, 0);

    /// <summary>条目上限。候选池 81 只 + 持仓若干，正常远用不到，纯粹防意外灌爆内存</summary>
    private const int DefaultCapacity = 512;

    private readonly ConcurrentDictionary<string, Entry> _map = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _clock;
    private readonly int _capacity;

    /// <param name="clock">取当前时间，默认本机时间；单测注入固定时钟</param>
    /// <param name="capacity">条目上限</param>
    public StockKlineCache(Func<DateTime>? clock = null, int capacity = DefaultCapacity)
    {
        _clock = clock ?? (() => DateTime.Now);
        _capacity = capacity > 0 ? capacity : DefaultCapacity;
    }

    /// <summary>缓存内的一批 K 线。RequestedDays 记的是请求天数：请求 150 日的不能拿去满足 300 日的调用</summary>
    private sealed record Entry(List<string> Rows, int RequestedDays, DateTime FetchedAt);

    /// <summary>
    /// 取缓存。命中要求：未过期，且当初要到的天数不少于这次要的。
    /// 返回的是缓存内的同一个列表引用，调用方**只读**、不得原地修改。
    /// </summary>
    public bool TryGet(string code, int days, out List<string> rows)
    {
        rows = null!;
        if (!_map.TryGetValue(code, out var entry)) return false;

        if (!IsFresh(entry.FetchedAt, _clock()))
        {
            _map.TryRemove(code, out _);
            return false;
        }
        // 之前只要了 30 日，这次要 150 日：行数不够，得重拉
        if (entry.RequestedDays < days) return false;

        rows = entry.Rows;
        return true;
    }

    /// <summary>写入缓存。空结果不写——把「拉不到」缓存成「没有」，会让失败在 5 分钟内一直显形为「无数据」</summary>
    public void Set(string code, int days, List<string> rows)
    {
        if (string.IsNullOrWhiteSpace(code) || rows is not { Count: > 0 }) return;

        _map[code] = new Entry(rows, days, _clock());
        if (_map.Count <= _capacity) return;

        // 超容量：先清过期；还超就丢最早抓的。
        // 不用 LFU/LRU——这里的访问分布是「一批代码一起用」，命中频率区分不出冷热。
        var now = _clock();
        foreach (var (key, entry) in _map)
        {
            if (!IsFresh(entry.FetchedAt, now)) _map.TryRemove(key, out _);
        }
        if (_map.Count <= _capacity) return;

        foreach (var (key, _) in _map.OrderBy(x => x.Value.FetchedAt).Take(_map.Count - _capacity))
        {
            _map.TryRemove(key, out _);
        }
    }

    /// <summary>当前条目数（诊断/测试用）</summary>
    public int Count => _map.Count;

    /// <summary>
    /// 新鲜度判定。
    /// - 短 TTL 内一律算新鲜（盘中反复点面板不必重拉）；
    /// - 超过短 TTL 后，只有「抓取时刻已收盘、且此后没再开盘」才继续有效。
    /// </summary>
    public static bool IsFresh(DateTime fetchedAt, DateTime now)
    {
        // 时钟回拨（或跨时区误用）：保守当失效，宁可多拉一次
        if (fetchedAt > now.AddMinutes(1)) return false;
        if (now - fetchedAt < IntradayTtl) return true;

        // 盘中/盘前抓的：当日 K 线还在变，短 TTL 一过就不能再用
        if (fetchedAt.TimeOfDay < CloseTime) return false;

        return !HasOpenedSince(fetchedAt, now);
    }

    /// <summary>区间 (fetchedAt, now] 内是否出现过开盘时刻——出现即说明又开了一个交易日</summary>
    private static bool HasOpenedSince(DateTime fetchedAt, DateTime now)
    {
        var end = now.Date;
        var day = fetchedAt.Date;

        // 最多看 61 天：缓存条目不会留这么久，超出直接认定「早开过盘」
        for (var i = 0; i <= 60 && day <= end; i++, day = day.AddDays(1))
        {
            // 只看工作日。法定节假日照样算「开过盘」，代价是节后多拉一次；
            // 认错方向安全——多拉一次只是慢，少拉一次就是拿旧数据算新价位。
            if (!IsTradingDay(day)) continue;
            var open = day + OpenTime;
            if (open > fetchedAt && open <= now) return true;
        }
        return day <= end;
    }

    /// <summary>工作日判定（不含法定节假日调整，节假日只会让缓存更早失效，不会更晚）</summary>
    private static bool IsTradingDay(DateTime day)
        => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
}
