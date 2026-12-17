using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Baihua.Contracts.Logging;

/// <summary>
/// OpenObserve OTLP 日志/指标/链路后端配置。
/// </summary>
public class OpenObserveConfig
{
    /// <summary>Web UI / OTLP 基地址</summary>
    public string WebUrl { get; set; } = "";

    /// <summary>用户名</summary>
    public string User { get; set; } = "";

    /// <summary>密码</summary>
    public string Password { get; set; } = "";
}

/// <summary>
/// OpenObserve 配置的统一读写与解析（Server / WebUI 两个进程共用）。
///
/// 位置：$BAIHUA_HOME/config/logsink.config.json（在发布目录之外，bh build/deploy 不会清掉）。
/// 优先级：环境变量 OpenObserve__* &gt; 配置文件 &gt; appsettings &gt; 空。
/// 环境变量优先是为了兼容 bh 启动时注入 OpenObserve__Password 的既有约定；
/// 配置文件字段留空则回退到下一级（设置页占位“留空则用环境变量”）。
/// </summary>
public static class LogSinkConfigStore
{
    public static string ConfigPath => Path.Combine(BaihuaPaths.Home, "config", "logsink.config.json");

    public static OpenObserveConfig Load(ILogger? logger = null)
    {
        var path = ConfigPath;
        try
        {
            if (!File.Exists(path)) return new OpenObserveConfig();
            var json = File.ReadAllText(path);
            var config = JsonSerializer.Deserialize<OpenObserveConfig>(json, JsonOptions);
            return config ?? new OpenObserveConfig();
        }
        catch (Exception ex)
        {
            if (logger != null)
                logger.LogWarning(ex, "加载 OpenObserve 配置失败（{Path}），使用默认值", path);
            else
            {
                try { Console.Error.WriteLine($"[LogSinkConfigStore] 加载配置失败（{path}）: {ex.GetType().Name}: {ex.Message}"); }
                catch { }
            }
            return new OpenObserveConfig();
        }
    }

    /// <summary>持久化配置（临时文件 + 原子替换，Unix 下权限 600）。失败抛出异常由调用方反馈。</summary>
    public static void Save(OpenObserveConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var path = ConfigPath;
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        var payload = new OpenObserveConfig
        {
            WebUrl = (config.WebUrl ?? "").Trim(),
            User = (config.User ?? "").Trim(),
            Password = config.Password ?? ""
        };
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>按 环境变量 &gt; 配置文件 &gt; appsettings 解析出实际生效配置。</summary>
    public static OpenObserveConfig Resolve(IConfiguration? configuration, OpenObserveConfig? fileConfig = null)
    {
        fileConfig ??= Load();
        return new OpenObserveConfig
        {
            WebUrl = Pick("OpenObserve__WebUrl", fileConfig.WebUrl, configuration?["OpenObserve:WebUrl"]),
            User = Pick("OpenObserve__User", fileConfig.User, configuration?["OpenObserve:User"]),
            Password = Pick("OpenObserve__Password", fileConfig.Password, configuration?["OpenObserve:Password"], trim: false)
        };
    }

    private static string Pick(string envName, string? fileValue, string? configValue, bool trim = true)
    {
        var env = Environment.GetEnvironmentVariable(envName)
                  ?? Environment.GetEnvironmentVariable(envName.Replace("__", ":"));
        if (!string.IsNullOrWhiteSpace(env)) return trim ? env.Trim() : env;
        if (!string.IsNullOrWhiteSpace(fileValue)) return trim ? fileValue.Trim() : fileValue;
        if (!string.IsNullOrWhiteSpace(configValue)) return trim ? configValue.Trim() : configValue;
        return "";
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
}
