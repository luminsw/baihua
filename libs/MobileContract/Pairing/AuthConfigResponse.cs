namespace MobileContract.Pairing;

/// <summary>
/// 认证配置响应（包含共享密钥用于请求签名）
/// </summary>
public record AuthConfigResponse
{
    public bool Success { get; init; }
    public string? SharedSecret { get; init; }
    public string? Message { get; init; }

    /// <summary>设备角色：admin / family / guest</summary>
    public string? Role { get; init; }
}
