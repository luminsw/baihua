using System.Text.Json;
using Baihua.Contracts;
using Baihua.Contracts.Stock;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 股票费率设置：佣金率 / 最低佣金 / 过户费 / 印花税 / 最小单金提醒阈值。
/// 存储：$BAIHUA_HOME/stock-fees.json；没有文件就用默认「万 2.5 + 最低 5 元」口径（与历史算出的盈亏一致）。
/// 免 5 券商、ETF 免印花税、不同佣金档都靠这里改，不需要改代码。
/// </summary>
public class StockFeeSettingsService
{
    private readonly ILogger<StockFeeSettingsService> _logger;
    private readonly object _lock = new();

    public StockFeeSettingsService(ILogger<StockFeeSettingsService> logger)
    {
        _logger = logger;
    }

    private static string SettingsPath => Path.Combine(BaihuaPaths.Home, "stock-fees.json");

    /// <summary>当前费率；文件损坏或字段缺失时整体回落到默认，不让一个坏 JSON 把账本算崩</summary>
    public StockFeeSettings Get()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var parsed = JsonSerializer.Deserialize<StockFeeSettings>(File.ReadAllText(SettingsPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (parsed != null) return Normalize(parsed);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取股票费率设置失败，使用默认口径");
        }
        return new StockFeeSettings();
    }

    /// <summary>保存费率（先夹到合法区间，避免负佣金/负印花税算出反向费用）</summary>
    public StockFeeSettings Save(StockFeeSettings input)
    {
        var normalized = Normalize(input);
        lock (_lock)
        {
            Directory.CreateDirectory(BaihuaPaths.Home);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(normalized,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        return normalized;
    }

    /// <summary>恢复默认口径（删文件）</summary>
    public StockFeeSettings Reset()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(SettingsPath)) File.Delete(SettingsPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "删除股票费率设置失败");
            }
        }
        return new StockFeeSettings();
    }

    private static StockFeeSettings Normalize(StockFeeSettings s)
    {
        var defaults = new StockFeeSettings();
        return new StockFeeSettings
        {
            CommissionRate = Math.Clamp(s.CommissionRate, 0m, 0.01m),
            MinCommission = Math.Clamp(s.MinCommission, 0m, 100m),
            TransferFeeRate = Math.Clamp(s.TransferFeeRate, 0m, 0.001m),
            StampDutyRate = Math.Clamp(s.StampDutyRate, 0m, 0.01m),
            MinTicketValue = Math.Clamp(s.MinTicketValue, 0m, 1_000_000m),
            // 板块费率必须原样带过去：漏掉它们，ETF/可转债/港股通每次读写都回落到属性默认值，
            // 面板里改的板块费率等于没保存（ETF 还会重新被按 A 股收印花税）
            Fund = NormalizeBoard(s.Fund, defaults.Fund),
            Bond = NormalizeBoard(s.Bond, defaults.Bond),
            HkConnect = NormalizeBoard(s.HkConnect, defaults.HkConnect)
        };
    }

    /// <summary>板块费率夹到合法区间；老文件里缺这一段（null）时回落到该板块默认口径，而不是 0</summary>
    private static StockFeeBoardSettings NormalizeBoard(StockFeeBoardSettings? board, StockFeeBoardSettings fallback)
        => board is null
            ? fallback
            : new StockFeeBoardSettings
            {
                CommissionRate = Math.Clamp(board.CommissionRate, 0m, 0.01m),
                MinCommission = Math.Clamp(board.MinCommission, 0m, 100m),
                TransferFeeRate = Math.Clamp(board.TransferFeeRate, 0m, 0.001m),
                StampDutyRate = Math.Clamp(board.StampDutyRate, 0m, 0.01m)
            };
}
