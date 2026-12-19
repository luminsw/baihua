using System.Text.Json;
using Baihua.Contracts;
using Baihua.Contracts.LocalModels;
using Microsoft.Extensions.Logging;

namespace Baihua.Core.Services;

/// <summary>
/// 本地推理服务用户偏好（目前只有「按需自动启动」开关）。
/// 存 $BAIHUA_HOME/local-runtime-settings.json；缺省/文件损坏一律按关闭处理。
/// 默认关闭是有意的：MLX 模型加载可能占用数 GB 统一内存，应该由用户显式承担这个风险。
/// </summary>
public sealed class LocalRuntimeSettingsService
{
    private readonly ILogger<LocalRuntimeSettingsService> _logger;
    private readonly object _lock = new();
    private static readonly JsonSerializerOptions JsonOptions = JsonSerializerOptions.Web;

    public LocalRuntimeSettingsService(ILogger<LocalRuntimeSettingsService> logger)
    {
        _logger = logger;
    }

    private static string SettingsPath => Path.Combine(BaihuaPaths.Home, "local-runtime-settings.json");

    public bool GetAutoStart()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return false;
            var settings = JsonSerializer.Deserialize<LocalRuntimeSettingsDto>(
                File.ReadAllText(SettingsPath), JsonOptions);
            return settings?.AutoStart == true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取本地推理按需启动设置失败，按关闭处理");
            return false;
        }
    }

    public void SetAutoStart(bool enabled)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(BaihuaPaths.Home);
            var json = JsonSerializer.Serialize(
                new LocalRuntimeSettingsDto { AutoStart = enabled }, JsonOptions);
            var tempPath = SettingsPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsPath, overwrite: true);
        }
    }
}
