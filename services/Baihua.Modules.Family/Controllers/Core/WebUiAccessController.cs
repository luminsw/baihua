using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Baihua.Contracts.Devices;
using Baihua.Core;
using Baihua.Core.Security;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers;

/// <summary>
/// 移动端访问 Baihua WebUI：为管理员/家庭成员设备签发一次性 WebUI 登录令牌。
/// 访客设备无 WebUiAccess 能力，一律 403。
/// </summary>
[ApiController]
public class WebUiAccessController : ControllerBase
{
    private readonly DeviceService _deviceService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<WebUiAccessController> _logger;

    public WebUiAccessController(
        DeviceService deviceService,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<WebUiAccessController> logger)
    {
        _deviceService = deviceService;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    private sealed class CliTokenResponse
    {
        [JsonPropertyName("token")]
        public string? Token { get; set; }
    }

    [HttpPost("/mg/webui/session")]
    public async Task<IActionResult> CreateWebUiSession()
    {
        var deviceId = Request.Headers["X-Device-Id"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(deviceId))
            return Unauthorized(new { error = "缺少设备标识，请重新配对设备" });

        var device = _deviceService.GetAuthorizedDeviceById(deviceId);
        if (device == null)
            return Unauthorized(new { error = "设备未授权，请先在管理后台授权" });

        var providedToken = Request.Headers[DeviceTokenVerifier.HeaderName].FirstOrDefault();
        if (!DeviceTokenVerifier.IsAcceptable(providedToken, device.AccessToken))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "设备令牌无效，请重新注册" });

        var role = DeviceRoles.Normalize(device.Role);
        if (!DeviceRolePolicy.CanAccessWebUi(role))
        {
            _logger.LogWarning("拒绝设备 {DeviceName} ({DeviceId}) 访问 WebUI：角色 {Role} 无 WebUiAccess 能力",
                device.DeviceName, deviceId, role);
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = DeviceCapabilityRules.GetDeniedMessage(DeviceCapability.WebUiAccess, role),
                role
            });
        }

        var webUiInternalUrl = GetWebUiInternalBaseUrl();
        string token;
        try
        {
            using var client = _httpClientFactory.CreateClient("WebUI");
            // 把设备角色与身份一起交给 WebUI：WebUI 会话据此限制菜单与页面，
            // 不再是一张“所有移动端都是本机管理员”的万能会话。
            using var requestContent = JsonContent.Create(new WebUiCliTokenRequest
            {
                Role = role,
                DeviceId = deviceId,
                DeviceName = device.DeviceName
            });
            using var response = await client.PostAsync($"{webUiInternalUrl}/api/auth/cli-token", requestContent);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("向 WebUI 申请一次性登录令牌失败: {StatusCode}", response.StatusCode);
                return StatusCode(StatusCodes.Status502BadGateway, new { error = "WebUI 服务暂不可用，请确认 WebUI 已启动" });
            }
            var payload = await response.Content.ReadFromJsonAsync<CliTokenResponse>();
            token = payload?.Token ?? "";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "向 WebUI 申请一次性登录令牌异常");
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "WebUI 服务暂不可用，请确认 WebUI 已启动" });
        }

        if (string.IsNullOrWhiteSpace(token))
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "WebUI 未返回登录令牌" });

        var publicBase = ResolvePublicWebUiBaseUrl();
        var url = $"{publicBase}/?cli-token={Uri.EscapeDataString(token)}";

        _logger.LogInformation("设备 {DeviceName} ({DeviceId}, {Role}) 获取 WebUI 访问地址: {BaseUrl}",
            device.DeviceName, deviceId, role, publicBase);

        return Ok(new
        {
            success = true,
            url,
            expiresInMinutes = 5,
            role
        });
    }

    private string GetWebUiInternalBaseUrl()
    {
        var url = _configuration["WebUI:Url"];
        return string.IsNullOrWhiteSpace(url) ? "http://127.0.0.1:5177" : url.Trim().TrimEnd('/');
    }

    private int GetWebUiLocalPort()
    {
        if (Uri.TryCreate(GetWebUiInternalBaseUrl(), UriKind.Absolute, out var uri) && uri.Port > 0)
            return uri.Port;
        return 5177;
    }

    private int GetBackendPort()
    {
        var candidates = new[]
        {
            _configuration["Kestrel:Endpoints:Http:Url"],
            _configuration["urls"],
            _configuration["ASPNETCORE_URLS"] ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
        };
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            foreach (var raw in candidate.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Port > 0)
                    return uri.Port;
            }
        }
        return 8788;
    }

    /// <summary>
    /// 推导移动端浏览器可访问的 WebUI 入口：
    /// 1. 显式配置 WebUI:PublicUrl 优先；
    /// 2. Baihua:PublicBaseUrl 是统一入口（https 或默认 80 端口或非后端端口）时直接复用；
    /// 3. 直连后端端口（如 :8788）时把端口换成 WebUI 端口（默认 5177）；
    /// 4. 经反代（非后端端口）访问时与后端同源。
    /// </summary>
    private string ResolvePublicWebUiBaseUrl()
    {
        var explicitPublic = _configuration["WebUI:PublicUrl"];
        if (!string.IsNullOrWhiteSpace(explicitPublic))
            return explicitPublic.Trim().TrimEnd('/');

        var backendPort = GetBackendPort();
        var publicBase = _configuration["Baihua:PublicBaseUrl"];
        if (!string.IsNullOrWhiteSpace(publicBase) && Uri.TryCreate(publicBase.Trim(), UriKind.Absolute, out var pub))
        {
            var isUnifiedEntry = pub.Scheme == Uri.UriSchemeHttps
                || (pub.Scheme == Uri.UriSchemeHttp && pub.IsDefaultPort)
                || pub.Port != backendPort;
            if (isUnifiedEntry)
                return pub.GetLeftPart(UriPartial.Authority);
        }

        var scheme = Request.Scheme;
        var host = Request.Host;
        if (host.HasValue)
        {
            if (host.Port.HasValue && host.Port.Value == backendPort)
            {
                var hostName = host.Host.Contains(':') && !host.Host.StartsWith('[')
                    ? $"[{host.Host}]"
                    : host.Host;
                return $"{scheme}://{hostName}:{GetWebUiLocalPort()}";
            }
            return $"{scheme}://{host.Value}";
        }

        return $"{scheme}://{host.Host}:{GetWebUiLocalPort()}";
    }
}
