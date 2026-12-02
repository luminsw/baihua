using System.Security.Cryptography;
using System.Text;

namespace Baihua.Core.Security;

/// <summary>
/// 设备令牌（X-Device-Token）校验。
///
/// 背景：/mg/auth/config 原先只检查 deviceId 是否在授权表里，而 deviceId 是随请求头明文传输的，
/// 同网段嗅探即可冒领服务器的全局共享密钥。设备令牌在配对/自动授权时随注册响应下发，
/// 客户端持久化后随请求携带，服务端据此确认"请求方就是那台设备"。
/// </summary>
public static class DeviceTokenVerifier
{
    public const string HeaderName = "X-Device-Token";

    /// <summary>常量时间比较，避免通过响应时间逐字节猜解令牌。</summary>
    public static bool IsAcceptable(string? providedToken, string? expectedToken)
    {
        if (string.IsNullOrWhiteSpace(expectedToken))
            return false;
        if (string.IsNullOrWhiteSpace(providedToken))
            return false;

        var providedBytes = Encoding.UTF8.GetBytes(providedToken);
        var expectedBytes = Encoding.UTF8.GetBytes(expectedToken);

        return providedBytes.Length == expectedBytes.Length
               && CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}
