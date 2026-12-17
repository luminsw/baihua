using Baihua.Core;
using Baihua.Core.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Localization;
using Baihua.Core.Localization;
using Baihua.Contracts.Devices;
using MobileContract.Pairing;

namespace Baihua.Modules.Family.Controllers;

/// <summary>
/// 移动端认证配置端点。
/// 为已授权设备提供轻量级密钥查询，无副作用（不创建设备记录、不修改数据库）。
/// </summary>
[ApiController]
[Route("mg/auth")]
public class AuthController : ControllerBase
{
    private readonly DeviceService _deviceService;
    private readonly RequestSignatureService _signatureService;
    private readonly IStringLocalizer<SharedResources> _loc;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        DeviceService deviceService,
        RequestSignatureService signatureService,
        IStringLocalizer<SharedResources> loc,
        ILogger<AuthController> logger)
    {
        _deviceService = deviceService;
        _signatureService = signatureService;
        _loc = loc;
        _logger = logger;
    }

    /// <summary>
    /// 获取认证配置（共享密钥）。
    /// 仅已授权设备可获取，未授权设备返回 401。
    /// </summary>
    [HttpPost("config")]
    [Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("auth-config")]
    public ActionResult<AuthConfigResponse> GetAuthConfig([FromBody] AuthConfigRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.DeviceId))
        {
            return BadRequest(new AuthConfigResponse
            {
                Success = false,
                Message = _loc["AuthConfig_DeviceIdRequired"]
            });
        }

        _logger.LogInformation("[AUTH-DIAG] AuthConfig request: DeviceId={DeviceId}", request.DeviceId);

        var authorizedDevice = _deviceService.GetAuthorizedDeviceById(request.DeviceId);
        if (authorizedDevice == null)
        {
            _logger.LogWarning("[AUTH-DIAG] AuthConfig REJECTED: device {DeviceId} not authorized", request.DeviceId);
            return Unauthorized(new AuthConfigResponse
            {
                Success = false,
                Message = _loc["AuthConfig_DeviceNotAuthorized"]
            });
        }

        // 设备令牌校验：堵住"仅凭 deviceId 领取密钥"的路径。
        //
        // 这里刻意用 403 而不是 401：401 会被客户端解读为「设备授权已被撤销」并清空
        // 本地 sharedSecret + deviceToken；而实际上设备仍在授权表里，只是本机令牌缺失
        // 或过期（重装、换机恢复、旧版本没保存过令牌）。用 401 会造成"一次令牌不匹配
        // 就永久把设备打成未授权"的死循环，客户端拿到 403 只需重新注册换取新令牌即可自愈。
        if (!HasValidDeviceToken(authorizedDevice))
        {
            _logger.LogWarning("[AUTH-DIAG] AuthConfig REJECTED: missing/invalid device token for {DeviceId} (403, device still authorized)", request.DeviceId);
            return StatusCode(StatusCodes.Status403Forbidden, new AuthConfigResponse
            {
                Success = false,
                Message = _loc["AuthConfig_DeviceTokenInvalid"]
            });
        }

        _logger.LogInformation("[AUTH-DIAG] AuthConfig OK: device={DeviceId}", request.DeviceId);

        // 设备心跳：刷真实 IP（nginx 已透传 X-Forwarded-For；直连时退回 socket 地址）。
        // 之前只在注册时写一次，历史记录（native 时代经 portproxy）会一直停留在 127.0.0.1。
        var xff = Request.Headers["X-Forwarded-For"].FirstOrDefault();
        var clientIp = string.IsNullOrWhiteSpace(xff)
            ? HttpContext.Connection.RemoteIpAddress?.ToString()
            : xff.Split(',')[0].Trim();
        _deviceService.TouchDevice(request.DeviceId, clientIp);

        return Ok(new AuthConfigResponse
        {
            Success = true,
            // 下发该设备的派生密钥，而不是全服务器共用的根密钥
            SharedSecret = _signatureService.DeriveDeviceSecret(request.DeviceId),
            Role = DeviceRoles.Normalize(authorizedDevice.Role),
            Message = _loc["AuthConfig_Success"]
        });
    }

    /// <summary>
    /// 校验 X-Device-Token 是否与该设备登记的 AccessToken 一致（常量时间比较）。
    /// </summary>
    private bool HasValidDeviceToken(DeviceInfo device)
    {
        var provided = Request.Headers[DeviceTokenVerifier.HeaderName].FirstOrDefault();
        return DeviceTokenVerifier.IsAcceptable(provided, device.AccessToken);
    }
}
