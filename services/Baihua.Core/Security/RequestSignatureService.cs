using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Baihua.Core.Services;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Baihua.Core.Security;

public class RequestSignatureService
{
    private readonly string _sharedSecret;
    private readonly ILogger<RequestSignatureService> _logger;

    private static readonly TimeSpan TimestampTolerance = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 防重放开关（MobileAuth:ReplayProtection，默认 true）。
    /// 签名已绑定 timestamp/method/path/body，同一签名再次出现只可能是重放。
    /// </summary>
    private readonly bool _replayProtectionEnabled;

    /// <summary>已放行签名 → 过期时间戳（Unix 秒）。窗口内重复出现即拒绝。</summary>
    private readonly ConcurrentDictionary<string, long> _seenSignatures = new();
    private const int SeenSignatureSweepThreshold = 8192;

    public RequestSignatureService(ServerAddressService serverAddressService, IConfiguration configuration, ILogger<RequestSignatureService> logger)
    {
        _logger = logger;
        _replayProtectionEnabled = configuration.GetValue<bool?>("MobileAuth:ReplayProtection") ?? true;
        _sharedSecret = ResolveSharedSecret(serverAddressService, configuration);
        if (!string.IsNullOrEmpty(_sharedSecret))
        {
            _logger.LogInformation("[Signature] SharedSecret loaded (length={Len}, source={Source})",
                _sharedSecret.Length, string.IsNullOrEmpty(configuration.GetValue<string>("MobileAuth:SharedSecret")) ? "auto-generated" : "config");
        }
        else
        {
            _logger.LogWarning("[Signature] SharedSecret is empty — mobile auth will not work");
        }
    }

    private static string ResolveSharedSecret(ServerAddressService serverAddressService, IConfiguration configuration)
    {
        var configSecret = configuration.GetValue<string>("MobileAuth:SharedSecret");
        if (!string.IsNullOrWhiteSpace(configSecret))
            return configSecret;

        try
        {
            var dbSecret = serverAddressService.GetSharedSecret();
            if (!string.IsNullOrWhiteSpace(dbSecret))
                return dbSecret;
        }
        catch
        {
        }

        // Family 版：自动生成共享密钥（避免 IP 白名单回退的安全漏洞）
        // DB 中的密钥会在 GetSettings() 首次调用时自动生成并持久化，
        // 此回退仅在 DB 尚未初始化时生效（临时内存密钥）
        return GenerateRandomSecret();
    }

    /// <summary>生成随机 32 字符共享密钥</summary>
    private static string GenerateRandomSecret()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";
        var bytes = RandomNumberGenerator.GetBytes(32);
        return new string(bytes.Select(b => chars[b % chars.Length]).ToArray());
    }

    /// <summary>
    /// 获取根共享密钥。
    /// 只用于：二维码/配对引导、给设备派生专属密钥。日常请求签名使用 <see cref="DeriveDeviceSecret"/>。
    /// </summary>
    public string GetSharedSecret() => _sharedSecret;

    /// <summary>派生上下文前缀（改动会让所有设备密钥失效，需要重新配对）</summary>
    private const string DeviceSecretContext = "baihua-device-v1:";

    /// <summary>
    /// 为单台设备派生专属签名密钥：Base64(HMAC-SHA256(rootSecret, "baihua-device-v1:" + deviceId))。
    /// 好处：单台设备密钥泄露不影响其他设备；删除设备记录即等于吊销该密钥。
    /// </summary>
    public string DeriveDeviceSecret(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            throw new ArgumentException("deviceId 不能为空", nameof(deviceId));

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_sharedSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(DeviceSecretContext + deviceId));
        return Convert.ToBase64String(hash);
    }

    /// <summary>
    /// 验证请求签名。
    /// </summary>
    /// <param name="method">HTTP 方法 (GET/POST/...)</param>
    /// <param name="path">请求路径（含查询字符串）</param>
    /// <param name="body">请求体文本</param>
    /// <param name="signatureHeader">X-Mobile-Signature 头值，格式: timestamp:base64_signature</param>
    /// <param name="deviceId">请求方设备 ID；非空时用该设备的派生密钥校验</param>
    /// <param name="allowRootSecret">
    /// 是否允许用根密钥通过校验。仅配对/二维码引导路径为 true；
    /// 业务接口必须为 false，否则根密钥泄露即可冒充任意设备。
    /// </param>
    public bool VerifySignature(
        string method,
        string path,
        string? body,
        string? signatureHeader,
        string? deviceId = null,
        bool allowRootSecret = true)
    {
        if (string.IsNullOrEmpty(signatureHeader))
        {
            _logger.LogWarning("[Signature] Missing X-Mobile-Signature header for {Method} {Path}", method, path);
            return false;
        }

        // 解析签名头: "timestamp:base64_signature"
        var parts = signatureHeader.Split(':', 2);
        if (parts.Length != 2 || !long.TryParse(parts[0], out var timestamp))
        {
            _logger.LogWarning("[Signature] Invalid signature format for {Method} {Path}: {Header}", method, path, signatureHeader);
            return false;
        }

        // 验证时间戳（防重放攻击）
        var requestTime = DateTimeOffset.FromUnixTimeSeconds(timestamp);
        var now = DateTimeOffset.UtcNow;
        if (Math.Abs((now - requestTime).TotalMinutes) > TimestampTolerance.TotalMinutes)
        {
            _logger.LogWarning("[Signature] Timestamp out of range: request={RequestTime} ({Timestamp}), now={Now}, diff={Diff}min, path={Path}",
                requestTime, timestamp, now, Math.Abs((now - requestTime).TotalMinutes), path);
            return false;
        }

        // 业务路径必须凭设备派生密钥通过；配对引导路径才接受根密钥
        var keys = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(deviceId))
            keys.Add(DeriveDeviceSecret(deviceId));
        if (allowRootSecret)
            keys.Add(_sharedSecret);

        if (keys.Count == 0)
        {
            _logger.LogWarning("[Signature] Missing X-Device-Id for {Method} {Path}; business paths require a device identity", method, path);
            return false;
        }

        foreach (var key in keys)
        {
            var expectedSignature = ComputeSignature(method, path, body, timestamp, key);

            // 使用固定时间比较防止时序攻击
            byte[] providedBytes;
            byte[] expectedBytes;
            try
            {
                providedBytes = Convert.FromBase64String(parts[1]);
                expectedBytes = Convert.FromBase64String(expectedSignature);
            }
            catch (FormatException)
            {
                // 头格式不合法不应升级为 500（避免畸形请求制造噪声/DoS）
                _logger.LogWarning("[Signature] Malformed base64 signature for {Method} {Path}, fingerprint={Fingerprint}",
                    method, path, Fingerprint(parts[1]));
                return false;
            }

            if (providedBytes.Length != expectedBytes.Length)
                continue;

            if (!CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
                continue;

            // 防重放：timestamp 已通过窗口校验，同一 (timestamp, signature) 只允许出现一次。
            // 只对可能产生副作用的请求生效：签名只绑定 ts/method/path/body，时间戳又是秒级，
            // 客户端在同一秒内两次请求同一个 GET（并发刷新知识库列表）必然算出相同签名，
            // 会被误判为重放并返回 401；而客户端普遍把 401 当成「密钥失效」清空凭据，
            // 于是一次列表刷新就能把设备永久打回未授权态。GET/HEAD/OPTIONS 无副作用，跳过登记。
            if (_replayProtectionEnabled && !IsIdempotentMethod(method) && !TryRegisterSignature(timestamp, parts[1]))
            {
                _logger.LogWarning("[Signature] Replay detected for {Method} {Path}. timestamp={Timestamp}, fingerprint={Fingerprint}",
                    method, path, timestamp, Fingerprint(parts[1]));
                return false;
            }

            return true;
        }

        // 不输出 signString / 期望签名：日志外泄时它们等于把"正确答案"交给攻击者。
        // 仅保留可关联的短指纹，便于同一请求多次失败时对照排查。
        _logger.LogWarning("[Signature] Invalid signature for {Method} {Path}. timestamp={Timestamp}, fingerprint={Fingerprint}, deviceId={DeviceId}",
            method, path, timestamp, Fingerprint(parts[1]), deviceId ?? "-");
        return false;
    }

    /// <summary>
    /// 幂等方法（无副作用）：重复执行结果一致，不需要重放拦截。
    /// </summary>
    private static bool IsIdempotentMethod(string method) =>
        method.Equals("GET", StringComparison.OrdinalIgnoreCase)
        || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase)
        || method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 登记已放行签名。返回 false 表示该签名在本窗口内已出现过（重放）。
    /// </summary>
    private bool TryRegisterSignature(long timestamp, string signature)
    {
        if (_seenSignatures.Count >= SeenSignatureSweepThreshold)
        {
            SweepExpiredSignatures(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }

        var expiresAt = timestamp + (long)TimestampTolerance.TotalSeconds;
        // TryAdd 保证并发场景下同一签名只有一个请求能通过
        return _seenSignatures.TryAdd($"{timestamp}:{signature}", expiresAt);
    }

    private void SweepExpiredSignatures(long now)
    {
        foreach (var entry in _seenSignatures)
        {
            if (entry.Value < now)
            {
                _seenSignatures.TryRemove(entry.Key, out _);
            }
        }
    }

    /// <summary>签名的短指纹（sha256 前 8 位），用于日志关联且不泄露签名本体。</summary>
    private static string Fingerprint(string value)
    {
        if (string.IsNullOrEmpty(value)) return "-";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    /// <summary>
    /// 计算 HMAC-SHA256 签名
    /// 签名字符串格式: {timestamp}\n{method}\n{path}\n{sha256(body)}
    /// </summary>
    /// <param name="method">HTTP 方法</param>
    /// <param name="path">请求路径</param>
    /// <param name="body">请求体；为空时签名中不包含请求体摘要</param>
    /// <param name="timestamp">签名时间戳</param>
    /// <param name="key">签名密钥；为空时使用根共享密钥（兼容旧调用/测试）</param>
    public string ComputeSignature(string method, string path, string? body, long timestamp, string? key = null)
    {
        var bodyHash = string.IsNullOrEmpty(body)
            ? string.Empty
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

        var signString = $"{timestamp}\n{method.ToUpperInvariant()}\n{path}\n{bodyHash}";

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key ?? _sharedSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(signString));
        return Convert.ToBase64String(hash);
    }
}
