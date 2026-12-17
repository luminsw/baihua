using Baihua.Contracts.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services;

/// <summary>
/// 日志后端配置服务（OpenObserve）：读写共享配置文件并解析实际生效值。
/// 配置文件位于 $BAIHUA_HOME/config/logsink.config.json（不在发布目录内）。
/// </summary>
public class LogSinkConfigService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<LogSinkConfigService> _logger;
    private OpenObserveConfig _config;

    public LogSinkConfigService(ILogger<LogSinkConfigService> logger, IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
        _config = LogSinkConfigStore.Resolve(configuration, LogSinkConfigStore.Load(logger));
    }

    /// <summary>获取当前生效配置（环境变量 &gt; 配置文件 &gt; appsettings）</summary>
    public OpenObserveConfig GetConfig() => Clone(_config);

    /// <summary>更新配置文件并刷新内存配置；持久化失败抛出异常</summary>
    public void UpdateConfig(OpenObserveConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        LogSinkConfigStore.Save(config);
        _config = LogSinkConfigStore.Resolve(_configuration, config);
        _logger.LogInformation("OpenObserve 配置已保存（重启服务后生效，配置路径：{ConfigPath}）",
            LogSinkConfigStore.ConfigPath);
    }

    /// <summary>获取 Web UI 地址</summary>
    public string GetWebUrl() => _config.WebUrl;

    private static OpenObserveConfig Clone(OpenObserveConfig config) => new()
    {
        WebUrl = config.WebUrl,
        User = config.User,
        Password = config.Password
    };
}
