using Baihua.Contracts.Devices;
using Baihua.Web.Localization;
using Microsoft.Extensions.Localization;

namespace Baihua.Web.Services;

/// <summary>
/// 设备管理服务
/// </summary>
public class DevicesService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DevicesService> _logger;
    private readonly IStringLocalizer<SharedResources> _loc;
    private readonly WebUiUserService _userService;

    public DevicesService(IHttpClientFactory httpClientFactory, ILogger<DevicesService> logger, IStringLocalizer<SharedResources> loc, WebUiUserService userService)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _loc = loc;
        _userService = userService;
    }

    /// <summary>
    /// 设备管理（授权/拒绝/撤销/改角色/查看待授权）仅管理员可用。
    /// WebUI 菜单与页面已经隐藏，这里再做服务端校验，防止家庭成员绕过界面调用。
    /// </summary>
    private async Task<bool> IsAdminAsync()
    {
        try
        {
            var user = await _userService.GetAsync();
            return user.IsAdmin;
        }
        catch
        {
            return false;
        }
    }

    private string AdminOnlyMessage => _loc["Devices_AdminOnly"].Value;

    /// <summary>
    /// 获取待授权设备列表
    /// </summary>
    public async Task<List<PendingDeviceDto>> GetPendingDevicesAsync()
    {
        if (!await IsAdminAsync())
        {
            _logger.LogWarning("[DevicesService] 非管理员请求待授权设备列表，已拒绝");
            return new List<PendingDeviceDto>();
        }
        try
        {
            _logger.LogInformation("[DevicesService] 获取待授权设备列表...");
            var client = _httpClientFactory.CreateClient("FamilyApi");
            var response = await client.GetAsync("api/devices/pending");
            
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("[DevicesService] 获取待授权设备失败，状态码: {StatusCode}", response.StatusCode);
                return new List<PendingDeviceDto>();
            }
            
            var content = await response.Content.ReadAsStringAsync();
            _logger.LogInformation("[DevicesService] 待授权设备API响应: {Content}", content);
            
            var devices = await response.Content.ReadFromJsonAsync<List<PendingDeviceDto>>();
            _logger.LogInformation("[DevicesService] 获取到 {Count} 个待授权设备", devices?.Count ?? 0);
            return devices ?? new List<PendingDeviceDto>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[DevicesService] 获取待授权设备失败");
            return new List<PendingDeviceDto>();
        }
    }

    /// <summary>
    /// 获取已授权设备列表
    /// </summary>
    public async Task<List<AuthorizedDeviceDto>> GetAuthorizedDevicesAsync()
    {
        try
        {
            _logger.LogInformation("[DevicesService] 获取已授权设备列表...");
            var client = _httpClientFactory.CreateClient("FamilyApi");
            var response = await client.GetAsync("api/devices/authorized");
            
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("[DevicesService] 获取已授权设备失败，状态码: {StatusCode}", response.StatusCode);
                return new List<AuthorizedDeviceDto>();
            }
            
            var content = await response.Content.ReadAsStringAsync();
            _logger.LogInformation("[DevicesService] 已授权设备API响应: {Content}", content);
            
            var devices = await response.Content.ReadFromJsonAsync<List<AuthorizedDeviceDto>>();
            _logger.LogInformation("[DevicesService] 获取到 {Count} 个已授权设备", devices?.Count ?? 0);
            return devices ?? new List<AuthorizedDeviceDto>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[DevicesService] 获取已授权设备失败");
            return new List<AuthorizedDeviceDto>();
        }
    }

    /// <summary>
    /// 授权设备
    /// </summary>
    public async Task<(bool success, string? message)> AuthorizeDeviceAsync(string requestId)
    {
        if (!await IsAdminAsync()) return (false, AdminOnlyMessage);
        try
        {
            var client = _httpClientFactory.CreateClient("FamilyApi");
            var response = await client.PostAsJsonAsync("api/devices/authorize", new { requestId });
            
            if (response.IsSuccessStatusCode)
            {
                return (true, _loc["Devices_DeviceAuthorized"].Value);
            }
            
            var error = await response.Content.ReadAsStringAsync();
            return (false, _loc["Devices_AuthorizeFailed", error].Value);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "授权设备失败，RequestId: {RequestId}", requestId);
            return (false, _loc["Devices_AuthorizeFailed", ex.Message].Value);
        }
    }

    /// <summary>
    /// 拒绝设备配对请求
    /// </summary>
    public async Task<(bool success, string? message)> RejectDeviceAsync(string requestId)
    {
        if (!await IsAdminAsync()) return (false, AdminOnlyMessage);
        try
        {
            var client = _httpClientFactory.CreateClient("FamilyApi");
            var response = await client.PostAsJsonAsync("api/devices/reject", new { requestId });
            
            if (response.IsSuccessStatusCode)
            {
                return (true, _loc["Devices_RequestRejected"].Value);
            }
            
            var error = await response.Content.ReadAsStringAsync();
            return (false, _loc["Devices_RejectFailed", error].Value);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "拒绝设备失败，RequestId: {RequestId}", requestId);
            return (false, _loc["Devices_RejectFailed", ex.Message].Value);
        }
    }

    /// <summary>
    /// 撤销设备授权
    /// </summary>
    public async Task<(bool success, string? message)> RevokeDeviceAsync(string deviceId)
    {
        if (!await IsAdminAsync()) return (false, AdminOnlyMessage);
        try
        {
            var client = _httpClientFactory.CreateClient("FamilyApi");
            var response = await client.PostAsJsonAsync("api/devices/revoke", new { deviceId });

            if (response.IsSuccessStatusCode)
            {
                return (true, _loc["Devices_DeviceRevoked"].Value);
            }

            var error = await response.Content.ReadAsStringAsync();
            return (false, _loc["Devices_RevokeFailed", error].Value);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "撤销设备授权失败，DeviceId: {DeviceId}", deviceId);
            return (false, _loc["Devices_RevokeFailed", ex.Message].Value);
        }
    }

    /// <summary>
    /// 修改已授权设备的角色（admin / family / guest）
    /// </summary>
    public async Task<(bool success, string? message)> UpdateDeviceRoleAsync(string deviceId, string role)
    {
        if (!await IsAdminAsync()) return (false, AdminOnlyMessage);
        try
        {
            var client = _httpClientFactory.CreateClient("FamilyApi");
            var response = await client.PostAsJsonAsync("api/devices/role",
                new UpdateDeviceRoleRequest { DeviceId = deviceId, Role = role });

            if (response.IsSuccessStatusCode)
            {
                return (true, _loc["Devices_RoleUpdated"].Value);
            }

            var error = await response.Content.ReadAsStringAsync();
            return (false, _loc["Devices_RoleUpdateFailed", error].Value);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "修改设备角色失败，DeviceId: {DeviceId}", deviceId);
            return (false, _loc["Devices_RoleUpdateFailed", ex.Message].Value);
        }
    }

    /// <summary>
    /// 把选中的知识库发送到移动端（定向推送 fetch_vaults 指令，仅在线设备可送达）
    /// </summary>
    public async Task<(bool success, FetchVaultsResponse? result, string? message)> SendVaultsToDevicesAsync(
        List<string> deviceIds, List<string> vaultIds)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("FamilyApi");
            var response = await client.PostAsJsonAsync("api/devices/fetch-vaults",
                new FetchVaultsRequest { DeviceIds = deviceIds, VaultIds = vaultIds });

            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<FetchVaultsResponse>();
                return (true, result, null);
            }

            var error = await response.Content.ReadAsStringAsync();
            return (false, null, _loc["BrowseVault_SendFailed", error].Value);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发送知识库到设备失败");
            return (false, null, _loc["BrowseVault_SendFailed", ex.Message].Value);
        }
    }

}
