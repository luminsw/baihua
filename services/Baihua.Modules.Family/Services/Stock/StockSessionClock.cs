namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// A 股交易时段判定：一条「缓存到什么时候算新鲜」的规则，日 K 与估值序列共用。
///
/// 抽出来不是因为两处代码像，而是因为**这条规则里全是边界**：盘中抓到的东西几小时后就变、
/// 收盘后抓到的一直有效到下次开盘、时钟回拨要保守失效、节假日只认工作日会让缓存早一点过期。
/// 两个业务各写一份时，改一边忘一边不会报错，只会让某个面板悄悄用旧数据——
/// 而这种错在界面上看不出来（估值分位差 1 个百分点没人能发现）。
/// </summary>
public static class StockSessionClock
{
    /// <summary>收盘判定时刻。A 股 15:00 收盘，留 5 分钟等数据源把当日定稿</summary>
    public static readonly TimeSpan CloseTime = new(15, 5, 0);

    /// <summary>开盘判定时刻：集合竞价开始，此后当日数据开始变动</summary>
    public static readonly TimeSpan OpenTime = new(9, 15, 0);

    /// <summary>
    /// 新鲜度判定：
    /// - 短 TTL 内一律算新鲜（盘中反复点面板不必重拉）；
    /// - 超过短 TTL 后，只有「抓取时刻已收盘、且此后没再开盘」才继续有效。
    /// </summary>
    /// <param name="fetchedAt">抓取时刻</param>
    /// <param name="now">当前时刻</param>
    /// <param name="intradayTtl">盘中的短 TTL（各业务对实时性的要求不同，由调用方给）</param>
    public static bool IsFresh(DateTime fetchedAt, DateTime now, TimeSpan intradayTtl)
    {
        // 时钟回拨（或跨时区误用）：保守当失效，宁可多拉一次
        if (fetchedAt > now.AddMinutes(1)) return false;
        if (now - fetchedAt < intradayTtl) return true;

        // 盘中/盘前抓的：当日数据还在变，短 TTL 一过就不能再用
        if (fetchedAt.TimeOfDay < CloseTime) return false;

        return !HasOpenedSince(fetchedAt, now);
    }

    /// <summary>区间 (fetchedAt, now] 内是否出现过开盘时刻——出现即说明又开了一个交易日</summary>
    public static bool HasOpenedSince(DateTime fetchedAt, DateTime now)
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
    public static bool IsTradingDay(DateTime day)
        => day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
}
