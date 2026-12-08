using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 日终快照定时任务：A 股收盘后（默认 15:10）记一次当天快照，供净值曲线与区间收益。
/// 该日已记过就跳过；服务在收盘后才启动、且当天还没记，则启动后补记（用的是当天行情，口径正确）。
/// 周末不记（没有行情，记了只会给曲线添平线）。
/// </summary>
public class StockSnapshotScheduler : BackgroundService
{
    private readonly StockPortfolioService _portfolio;
    private readonly ILogger<StockSnapshotScheduler> _logger;
    private readonly TimeOnly _runAt;

    public StockSnapshotScheduler(
        StockPortfolioService portfolio,
        IConfiguration configuration,
        ILogger<StockSnapshotScheduler> logger)
    {
        _portfolio = portfolio;
        _logger = logger;
        var hour = Math.Clamp(configuration.GetValue<int?>("Stock:SnapshotHour") ?? 15, 0, 23);
        var minute = Math.Clamp(configuration.GetValue<int?>("Stock:SnapshotMinute") ?? 10, 0, 59);
        _runAt = new TimeOnly(hour, minute);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("股票日终快照任务启动，每日 {Time} 执行（周末跳过）", _runAt.ToString("HH:mm"));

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
                await RunIfDueAsync(DateTime.Now, stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "股票日终快照失败（下个周期重试）");
            }

            var wait = NextRunAt(DateTime.Now) - DateTime.Now;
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

    /// <summary>到点且当天未记（或补记）才执行</summary>
    private async Task RunIfDueAsync(DateTime now, CancellationToken ct)
    {
        if (!IsTradingDay(now)) return;
        if (TimeOnly.FromDateTime(now) < _runAt) return;

        // 当天已有快照就不再重复（重复跑会覆盖，但会多打一次行情接口）
        var series = await _portfolio.GetSnapshotsAsync(2, ct);
        if (series.LastDate is { } last && last.Date == now.Date)
        {
            _logger.LogDebug("今日快照已存在，跳过");
            return;
        }

        var result = await _portfolio.TakeSnapshotAsync(ct);
        if (result.Success) _logger.LogInformation("日终快照完成：{Message}", result.Message);
        else _logger.LogInformation("日终快照跳过：{Message}", result.Message);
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
