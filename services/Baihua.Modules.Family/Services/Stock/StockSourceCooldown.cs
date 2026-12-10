using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 数据源的冷却（主动退避）：某个源连续 <c>failure</c> 后，在一段时间内不再打它，
/// 直接走备源；冷却到期后放一次探测过去，成功就立刻复位。
///
/// <para>
/// 为什么需要它（第十六轮真实行情验收的遗留项）：这台机器上东财 <c>push2</c> 被关闭了 TLS 握手，
/// 于是**每一次**行情请求都要先撞一次东财、超时/被重置之后才落到腾讯兜底。后果有两个：
/// ① 延迟白白翻倍（一次 20s 超时的源 + 一次正常源）；
/// ② 指标里 <c>stock.quote.requests{source=eastmoney,outcome=failure}</c> 每次 +1，
///    「东财今天挂了几成」这个指标被自己制造的重试次数污染——源确实挂着，
///    但挂的次数是「我们问了几次」，不是「它自己坏了几次」。
/// </para>
///
/// <para>
/// 三条不能违反的口径：
/// </para>
/// <list type="number">
/// <item><b>只有 failure 才开冷却</b>。<c>nodata</c>（源正常、这只票没数据）必须立刻复位，
/// 否则填错一个代码就会把好端端的源冻住十分钟。</item>
/// <item><b>冷却只是少打几次，不是放弃</b>：所有源都在冷却时一律全试，
/// 否则一次网络抖动会让行情彻底消失，且再也没机会自愈。</item>
/// <item><b>时钟回拨时保守放行</b>（当不冷却）。多打一次只是慢，把源永久冻住是错。</item>
/// </list>
///
/// <para>
/// 维度是「源 + 端点」而不是「源」：实测行情（<c>push2</c>）与 K 线（<c>push2his</c>）会各自独立地挂，
/// 同一台机器上 <c>ulist</c> 返回 200 而 <c>kline</c> 连接被重置。所以行情的 <c>eastmoney</c>
/// 与 K 线的 <c>东财</c> 是两个互不影响的 key。
/// </para>
///
/// <para>
/// 边界：进程内状态，多实例部署下各算各的（与账本写闸门同一条限制）。
/// </para>
/// </summary>
public sealed class StockSourceCooldown
{
    /// <summary>首次失败后的冷却时长。取 60s：够把一串请求挡在门外，又不至于让源恢复后长期被冷落</summary>
    public static readonly TimeSpan DefaultBaseCooldown = TimeSpan.FromSeconds(60);

    /// <summary>连续失败的退避上限。超过 10 分钟就没有意义了——那说明该配告警，而不是继续躲</summary>
    public static readonly TimeSpan DefaultMaxCooldown = TimeSpan.FromMinutes(10);

    /// <summary>配置键：首次失败冷却秒数（<c>Stock:CooldownBaseSeconds</c>）</summary>
    public const string BaseSecondsKey = "Stock:CooldownBaseSeconds";

    /// <summary>配置键：退避上限秒数（<c>Stock:CooldownMaxSeconds</c>）</summary>
    public const string MaxSecondsKey = "Stock:CooldownMaxSeconds";

    /// <summary>配置值的绝对上限（一年）。填错一个天文数字不该把源永久冻住</summary>
    private const double MaxConfigSeconds = 365 * 24 * 3600;

    /// <summary>
    /// 从配置构造。<c>Stock:CooldownBaseSeconds</c> / <c>Stock:CooldownMaxSeconds</c> 缺失、非数字、
    /// 非正数或 NaN/Infinity 时各自回退到默认值（60s / 10min）；两者顺序颠倒时构造器会把 max 抬到 base。
    /// </summary>
    public static StockSourceCooldown FromConfiguration(IConfiguration? configuration)
    {
        var baseSeconds = ReadSeconds(configuration, BaseSecondsKey, DefaultBaseCooldown.TotalSeconds);
        var maxSeconds = ReadSeconds(configuration, MaxSecondsKey, DefaultMaxCooldown.TotalSeconds);
        return new StockSourceCooldown(
            baseCooldown: TimeSpan.FromSeconds(baseSeconds),
            maxCooldown: TimeSpan.FromSeconds(maxSeconds));
    }

    private static double ReadSeconds(IConfiguration? configuration, string key, double fallback)
    {
        var raw = configuration?[key];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return fallback;
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) return fallback;
        return Math.Min(value, MaxConfigSeconds);
    }

    private sealed class State
    {
        /// <summary>连续失败次数（success / nodata 归零）</summary>
        public int ConsecutiveFailures;

        /// <summary>冷却到期时刻</summary>
        public DateTime Until;

        /// <summary>最近一次失败时刻，用于识别时钟回拨</summary>
        public DateTime LastFailureAt;
    }

    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _clock;
    private readonly TimeSpan _base;
    private readonly TimeSpan _max;

    /// <param name="clock">取当前时间，默认本机时间；单测注入固定时钟</param>
    /// <param name="baseCooldown">首次失败冷却时长</param>
    /// <param name="maxCooldown">退避上限</param>
    public StockSourceCooldown(
        Func<DateTime>? clock = null,
        TimeSpan? baseCooldown = null,
        TimeSpan? maxCooldown = null)
    {
        _clock = clock ?? (() => DateTime.Now);
        _base = baseCooldown is { Ticks: > 0 } ? baseCooldown.Value : DefaultBaseCooldown;
        _max = maxCooldown is { Ticks: > 0 } ? maxCooldown.Value : DefaultMaxCooldown;
        if (_max < _base) _max = _base;
    }

    /// <summary>该源当前是否处于冷却中</summary>
    public bool IsCooling(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (!_states.TryGetValue(source, out var state)) return false;

        var now = _clock();
        // 时钟被调回：Until 可能落在「未来」很久，保守当不冷却（多打一次只是慢）
        if (now < state.LastFailureAt) return false;
        return now < state.Until;
    }

    /// <summary>
    /// 是否该跳过这个源。
    /// <paramref name="hasAlternative"/> 必须是「**还有别的源不在冷却**」，
    /// 为 false 时一律不跳过——全部源都在冷却时必须全试，否则行情会彻底消失且无法自愈。
    /// </summary>
    public bool ShouldSkip(string source, bool hasAlternative)
        => hasAlternative && IsCooling(source);

    /// <summary>
    /// 从候选源里挑出本次要试的顺序（保持原顺序）。
    /// 冷却中的源只有在「还有别的源不在冷却」时才被剔除；全部冷却时原样全试。
    /// 调用方拿 <paramref name="skipped"/> 去记「跳过」指标——被跳过的尝试不记 outcome。
    /// </summary>
    public T[] Plan<T>(IReadOnlyList<T> candidates, Func<T, string> sourceOf, out T[] skipped)
    {
        var anyUsable = candidates.Any(c => !IsCooling(sourceOf(c)));
        var plan = candidates.Where(c => !ShouldSkip(sourceOf(c), hasAlternative: anyUsable)).ToArray();
        skipped = candidates.Where(c => !plan.Contains(c)).ToArray();
        return plan;
    }

    /// <summary>冷却剩余时长；不在冷却返回 null（用于日志，不参与决策）</summary>
    public TimeSpan? Remaining(string source)
    {
        if (!IsCooling(source)) return null;
        var state = _states[source];
        var remaining = state.Until - _clock();
        return remaining > TimeSpan.Zero ? remaining : null;
    }

    /// <summary>连续失败次数（诊断/测试用）</summary>
    public int Failures(string source)
        => _states.TryGetValue(source, out var state) ? Volatile.Read(ref state.ConsecutiveFailures) : 0;

    /// <summary>
    /// 上报一次尝试的定性。<paramref name="outcome"/> 用 <see cref="StockSourceOutcome"/> 的三个值：
    /// <c>failure</c> 累加并延长冷却，<c>success</c> / <c>nodata</c> 立刻清零。
    /// </summary>
    public void Report(string source, string outcome)
    {
        if (string.IsNullOrWhiteSpace(source)) return;

        if (outcome != StockSourceOutcome.Failure)
        {
            // 源是活的（哪怕这只票没数据）：立即解冻并清空退避计数
            _states.TryRemove(source, out _);
            return;
        }

        var now = _clock();
        var state = _states.GetOrAdd(source, _ => new State());
        lock (state)
        {
            // 时钟回拨后重新起算，避免用旧计数把冷却拉到离谱的时长
            if (now < state.LastFailureAt) state.ConsecutiveFailures = 0;

            state.ConsecutiveFailures++;
            state.LastFailureAt = now;
            state.Until = now + DurationFor(state.ConsecutiveFailures);
        }
    }

    /// <summary>第 n 次连续失败的冷却时长：base × 2^(n-1)，封顶 max</summary>
    public TimeSpan DurationFor(int consecutiveFailures)
    {
        if (consecutiveFailures <= 1) return _base;

        var shift = consecutiveFailures - 1;
        // 指数增长前先判上限，避免 1 << 31 溢出成负数
        if (shift > 30) return _max;

        var ticks = _base.Ticks * (1L << shift);
        return ticks >= _max.Ticks || ticks < 0 ? _max : TimeSpan.FromTicks(ticks);
    }

    /// <summary>清空所有冷却（诊断/测试用）</summary>
    public void Reset() => _states.Clear();
}
