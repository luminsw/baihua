using System.Net.Http.Json;
using Baihua.Contracts.Devices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Baihua.Core.Services;

/// <summary>
/// 设备授权/角色变化时通知 WebUI 撤销该设备已有的 WebUI 会话。
/// WebUI 会话带设备身份；设备被撤销、解绑或降级后，旧会话不能再继续操作。
/// 通知失败只记日志，不阻断设备管理操作本身。
/// </summary>
public sealed class WebUiSessionSyncService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<WebUiSessionSyncService> _logger;

    public WebUiSessionSyncService(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<WebUiSessionSyncService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    private string ResolveWebUiBaseUrl()
    {
        var url = _configuration["WebUI:Url"];
        return string.IsNullOrWhiteSpace(url) ? "http://127.0.0.1:5177" : url.Trim().TrimEnd('/');
    }

    public async Task RevokeDeviceSessionsAsync(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        try
        {
            using var client = _httpClientFactory.CreateClient("WebUI");
            using var response = await client.PostAsJsonAsync(
                $"{ResolveWebUiBaseUrl()}/api/auth/device-sessions/revoke",
                new WebUiDeviceSessionsRevokeRequest { DeviceId = deviceId });
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("[WebUI-Session] 撤销设备 {DeviceId} 的 WebUI 会话失败: HTTP {StatusCode}",
                    deviceId, (int)response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[WebUI-Session] 撤销设备 {DeviceId} 的 WebUI 会话异常", deviceId);
        }
    }
}
