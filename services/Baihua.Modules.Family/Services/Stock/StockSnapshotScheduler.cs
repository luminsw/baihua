using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 日终快照定时任务：A 股收盘后（默认 15:10）记一次当天快照，供净值曲线与区间收益。
/// 另外在盘中每 20 分钟检查一次「持仓/现金相对最近一次快照是否变化」，有变化就补记一次，
/// 让阈值调参的样本不只落在收盘那一个时点；收盘快照会覆盖当天的盘中快照。
/// 该日收盘快照已记过就跳过；周末不记（没有行情，记了只会给曲线添平线）。
/// </summary>
public class StockSnapshotScheduler : BackgroundService
{
    private readonly StockPortfolioService _portfolio;
    private readonly StockLedgerBackupService _backup;
    private readonly ILogger<StockSnapshotScheduler> _logger;
    private readonly TimeOnly _runAt;

    /// <summary>盘中检查「持仓是否变化」的间隔</summary>
    private static readonly TimeSpan ChangeCheckInterval = TimeSpan.FromMinutes(20);

    /// <summary>A 股连续竞价时段（含尾盘），盘中补记只在这个窗口里做</summary>
    private static readonly TimeOnly MarketOpen = new(9, 30);
    private static readonly TimeOnly MarketClose = new(15, 0);

    public StockSnapshotScheduler(
        StockPortfolioService portfolio,
        IConfiguration configuration,
        ILogger<StockSnapshotScheduler> logger,
        StockLedgerBackupService backup)
    {
        _portfolio = portfolio;
        _backup = backup;
        _logger = logger;
        var hour = Math.Clamp(configuration.GetValue<int?>("Stock:SnapshotHour") ?? 15, 0, 23);
        var minute = Math.Clamp(configuration.GetValue<int?>("Stock:SnapshotMinute") ?? 10, 0, 59);
        _runAt = new TimeOnly(hour, minute);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("股票日终快照任务启动，每日 {Time} 执行（周末跳过，盘中每 {Min} 分钟检查持仓变化）",
            _runAt.ToString("HH:mm"), ChangeCheckInterval.TotalMinutes);

        // 等启动初始化（建表、行情客户端预热）先完成，避免抢资源
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        }
        catch (TaskCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(DateTime.Now, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "股票快照任务失败（下个周期重试）");
            }

            // 盘中按固定间隔轮询；收盘前等到点；两者取更近的那个
            var wait = NextWakeUp(DateTime.Now) - DateTime.Now;
            if (wait < TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
            try
            {
                await Task.Delay(wait, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>每次唤醒做两件事：到点记收盘快照；盘中持仓有变化就补记</summary>
    private async Task TickAsync(DateTime now, CancellationToken ct)
    {
        if (!IsTradingDay(now)) return;

        var time = TimeOnly.FromDateTime(now);
        if (time >= _runAt)
        {
            // 已经有「收盘后写的」快照就跳过；盘中补记写的那条不算，收盘时要用收盘价覆盖
            var createdAtUtc = await _portfolio.GetSnapshotCreatedAtAsync(now.Date, ct);
            var runAtUtc = now.Date.Add(_runAt.ToTimeSpan()).ToUniversalTime();
            if (createdAtUtc is { } t && t >= runAtUtc)
            {
                _logger.LogDebug("今日收盘快照已存在，跳过");
                return;
            }

            var result = await _portfolio.TakeSnapshotAsync(ct);
            if (result.Success) _logger.LogInformation("日终快照完成：{Message}", result.Message);
            else _logger.LogInformation("日终快照跳过：{Message}", result.Message);

            // 收盘快照成功就顺手备份一份整本账本（失败只记警告，不影响快照已落库的事实）
            if (result.Success && _backup.Enabled)
            {
                try
                {
                    var backup = await _backup.CreateAsync("close", ct);
                    if (!backup.Success) _logger.LogWarning("收盘备份未完成：{Message}", backup.Message);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "收盘备份失败（快照本身已落库）");
                }
            }
            return;
        }

        // 盘中：持仓/现金相对最近快照有变化就补记（用当前价，事后会被收盘快照覆盖）
        if (time < MarketOpen || time > MarketClose) return;
        if (!await _portfolio.HasHoldingsChangedAsync(ct)) return;

        var intraday = await _portfolio.TakeSnapshotAsync(ct);
        if (intraday.Success) _logger.LogInformation("盘中持仓变化，已补记快照：{Message}", intraday.Message);
        else _logger.LogDebug("盘中补记快照跳过：{Message}", intraday.Message);
    }

    /// <summary>下一次唤醒时刻：盘中按固定间隔，收盘前等到点</summary>
    private DateTime NextWakeUp(DateTime now)
    {
        var runAtToday = now.Date.Add(_runAt.ToTimeSpan());
        if (now < runAtToday && TimeOnly.FromDateTime(now) >= MarketOpen && TimeOnly.FromDateTime(now) < MarketClose)
            return now + ChangeCheckInterval;
        return NextRunAt(now);
    }

    /// <summary>周一至周五视为交易日（法定节假日不在本地判断，节假日记的快照是平的，无害）</summary>
    private static bool IsTradingDay(DateTime now)
        => now.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    /// <summary>下一个执行时刻：今天还没到点就是今天，否则下一个工作日</summary>
    private DateTime NextRunAt(DateTime now)
    {
        var candidate = now.Date.Add(_runAt.ToTimeSpan());
        if (candidate > now && IsTradingDay(candidate)) return candidate;

        var date = now.Date.AddDays(1);
        while (!IsTradingDay(date)) date = date.AddDays(1);
        return date.Add(_runAt.ToTimeSpan());
    }
}
