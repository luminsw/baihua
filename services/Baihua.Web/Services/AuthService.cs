using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Baihua.Contracts.Devices;

namespace Baihua.Web.Services;

/// <summary>WebUI 登录会话：记录来源设备与角色，WebUI 据此展示菜单/功能并做页面级鉴权。</summary>
public sealed class WebUiSessionInfo
{
    public string Token { get; set; } = "";
    public string Role { get; set; } = DeviceRoles.Family;
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public bool IsLocalAdmin { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>CLI 一次性令牌携带的会话意图（由后端按设备角色申请）。</summary>
public sealed class WebUiCliTokenInfo
{
    public DateTime ExpiresAt { get; set; }
    public string Role { get; set; } = DeviceRoles.Admin;
    public string? DeviceId { get; set; }
    public string? DeviceName { get; set; }
    public bool IsLocalAdmin { get; set; }
}

/// <summary>
/// 认证服务 - 管理用户认证状态
/// 使用随机令牌 + 过期时间，替代基于日期的弱令牌
/// 令牌持久化到 JSON 文件，重启后不会丢失登录状态。
/// 每个会话绑定角色（admin / family）与来源设备；旧版本无角色会话在升级后全部失效，
/// 设备重新从 App 进入 WebUI 时按当前设备角色签发。
/// </summary>
public class AuthService
{
    // Cookie 名称
    public const string AuthCookieName = "webui_auth";
    // Cookie 有效期（天）
    public const int CookieExpiryDays = 7;
    // 令牌有效期（小时）
    private const int TokenExpiryHours = 24;

    // 令牌持久化文件，与 Program.cs 的 Data Protection key 同一位置：BaseDirectory/../data。
    private static readonly string TokensFilePath = Path.GetFullPath(
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "data", "auth-tokens.json"));

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // 活跃会话（token -> 会话信息）
    private ConcurrentDictionary<string, WebUiSessionInfo> _activeTokens = new();
    private readonly object _fileLock = new();

    // CLI 一次性令牌（token -> 会话意图）
    private readonly ConcurrentDictionary<string, WebUiCliTokenInfo> _cliTokens = new();
    private const int CliTokenExpiryMinutes = 5;

    public AuthService()
    {
        LoadTokens();
        CleanupExpiredTokens();
    }

    /// <summary>
    /// 生成认证令牌 - 随机令牌 + 过期时间 + 角色/设备绑定
    /// </summary>
    public Task<string> GenerateAuthTokenAsync(
        string role = DeviceRoles.Admin,
        string? deviceId = null,
        string? deviceName = null,
        bool isLocalAdmin = false)
    {
        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(tokenBytes);

        var now = DateTime.UtcNow;
        var session = new WebUiSessionInfo
        {
            Token = token,
            Role = DeviceRoles.Normalize(role),
            DeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim(),
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName.Trim(),
            IsLocalAdmin = isLocalAdmin,
            CreatedAt = now,
            ExpiresAt = now.AddHours(TokenExpiryHours)
        };
        _activeTokens[token] = session;

        SaveTokens();
        CleanupExpiredTokens();

        return Task.FromResult(token);
    }

    /// <summary>获取会话信息；过期/不存在返回 null。</summary>
    public Task<WebUiSessionInfo?> GetSessionAsync(string token)
    {
        if (string.IsNullOrEmpty(token))
            return Task.FromResult<WebUiSessionInfo?>(null);

        if (_activeTokens.TryGetValue(token, out var session))
        {
            if (DateTime.UtcNow < session.ExpiresAt)
                return Task.FromResult<WebUiSessionInfo?>(session);

            _activeTokens.TryRemove(token, out _);
            SaveTokens();
        }
        return Task.FromResult<WebUiSessionInfo?>(null);
    }

    /// <summary>
    /// 验证认证令牌是否有效
    /// </summary>
    public async Task<bool> ValidateAuthTokenAsync(string token)
    {
        return await GetSessionAsync(token) != null;
    }

    /// <summary>
    /// 登出 - 移除指定令牌
    /// </summary>
    public void RevokeToken(string token)
    {
        if (!string.IsNullOrEmpty(token) && _activeTokens.TryRemove(token, out _))
            SaveTokens();
    }

    /// <summary>
    /// 撤销某台设备的所有 WebUI 会话（设备角色变更 / 撤销 / 解绑时由后端调用）。
    /// 本机管理员会话（IsLocalAdmin）不受设备变更影响。
    /// </summary>
    public int RevokeSessionsForDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return 0;
        var removed = 0;
        foreach (var kv in _activeTokens.ToArray())
        {
            var session = kv.Value;
            if (session.IsLocalAdmin) continue;
            if (string.Equals(session.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
                && _activeTokens.TryRemove(kv.Key, out _))
            {
                removed++;
            }
        }
        if (removed > 0) SaveTokens();
        return removed;
    }

    /// <summary>
    /// 从 JSON 文件加载持久化的会话
    /// </summary>
    private void LoadTokens()
    {
        try
        {
            var dir = Path.GetDirectoryName(TokensFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(TokensFilePath))
            {
                RestrictToCurrentUser(TokensFilePath);
                var json = File.ReadAllText(TokensFilePath);
                var sessions = JsonSerializer.Deserialize<Dictionary<string, WebUiSessionInfo>>(json, JsonOptions);
                if (sessions != null)
                {
                    _activeTokens = new ConcurrentDictionary<string, WebUiSessionInfo>(
                        sessions.Where(kv => !string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                                .ToDictionary(kv => kv.Key, kv => kv.Value));
                }
            }
        }
        catch (Exception)
        {
            // 旧格式（无角色）或文件损坏时视为无会话：升级后要求重新从 App 进入 WebUI，
            // 避免把升级前的万能管理员会话继续沿用。
            _activeTokens = new ConcurrentDictionary<string, WebUiSessionInfo>();
        }
    }

    /// <summary>Linux/macOS 上把令牌文件收紧为仅当前用户可读写（0600）。</summary>
    private static void RestrictToCurrentUser(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            if (File.Exists(path))
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // 权限收紧失败不影响登录功能
        }
    }

    /// <summary>
    /// 将令牌持久化到 JSON 文件
    /// </summary>
    private void SaveTokens()
    {
        try
        {
            lock (_fileLock)
            {
                var dir = Path.GetDirectoryName(TokensFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var json = JsonSerializer.Serialize(_activeTokens, JsonOptions);
                File.WriteAllText(TokensFilePath, json);
                RestrictToCurrentUser(TokensFilePath);
            }
        }
        catch (Exception)
        {
            // 持久化失败不影响运行，仅丢失重启后的登录状态
        }
    }

    /// <summary>
    /// 清理过期令牌
    /// </summary>
    private void CleanupExpiredTokens()
    {
        var now = DateTime.UtcNow;
        bool changed = false;
        foreach (var kvp in _activeTokens)
        {
            if (now >= kvp.Value.ExpiresAt && _activeTokens.TryRemove(kvp.Key, out _))
                changed = true;
        }
        if (changed) SaveTokens();
    }

    #region CLI Token

    /// <summary>
    /// 生成 CLI 一次性令牌。
    /// 不传角色时按本机管理员（bh dashboard / 宿主机命令行）处理；
    /// 后端为移动设备申请会话时会传入设备角色与设备身份。
    /// </summary>
    public string GenerateCliToken(
        string? role = null,
        string? deviceId = null,
        string? deviceName = null,
        bool isLocalAdmin = true)
    {
        var tokenBytes = RandomNumberGenerator.GetBytes(24);
        var token = Convert.ToBase64String(tokenBytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .Replace("=", "");

        var resolvedRole = string.IsNullOrWhiteSpace(role)
            ? DeviceRoles.Admin
            : DeviceRoles.Normalize(role);
        _cliTokens[token] = new WebUiCliTokenInfo
        {
            ExpiresAt = DateTime.UtcNow.AddMinutes(CliTokenExpiryMinutes),
            Role = resolvedRole,
            DeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim(),
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName.Trim(),
            IsLocalAdmin = isLocalAdmin && string.IsNullOrWhiteSpace(deviceId)
        };
        CleanupExpiredCliTokens();
        return token;
    }

    /// <summary>
    /// 兑换 CLI 一次性令牌：有效则立即消费（一次性），返回会话意图；否则返回 null。
    /// </summary>
    public WebUiCliTokenInfo? RedeemCliToken(string token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        if (_cliTokens.TryRemove(token, out var info) && DateTime.UtcNow < info.ExpiresAt)
            return info;
        return null;
    }

    public bool ValidateCliToken(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;
        return _cliTokens.TryGetValue(token, out var info) && DateTime.UtcNow < info.ExpiresAt;
    }

    private void CleanupExpiredCliTokens()
    {
        var now = DateTime.UtcNow;
        foreach (var kvp in _cliTokens.ToArray())
        {
            if (now >= kvp.Value.ExpiresAt)
                _cliTokens.TryRemove(kvp.Key, out _);
        }
    }

    #endregion
}
