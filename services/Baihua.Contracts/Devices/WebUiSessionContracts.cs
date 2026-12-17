using System.Text.Json.Serialization;

namespace Baihua.Contracts.Devices;

/// <summary>
/// WebUI 会话签发请求（仅后端经回环调用 WebUI /api/auth/cli-token 使用）。
/// role 为空时按本机 CLI 管理员处理；移动端必须显式传入设备角色。
/// </summary>
public class WebUiCliTokenRequest
{
    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("deviceId")]
    public string? DeviceId { get; set; }

    [JsonPropertyName("deviceName")]
    public string? DeviceName { get; set; }
}

/// <summary>
/// 让 WebUI 撤销某台设备的全部 WebUI 会话（角色变更/撤销/解绑时由后端回环调用）。
/// </summary>
public class WebUiDeviceSessionsRevokeRequest
{
    [JsonPropertyName("deviceId")]
    public string? DeviceId { get; set; }
}
