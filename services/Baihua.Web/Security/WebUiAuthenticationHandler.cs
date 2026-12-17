using System.Security.Claims;
using System.Text.Encodings.Web;
using Baihua.Contracts.Devices;
using Baihua.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Baihua.Web.Security;

/// <summary>WebUI Claims 常量，供页面与服务读取当前会话身份。</summary>
public static class WebUiClaims
{
    public const string SessionToken = "webui:session_token";
    public const string DeviceId = "webui:device_id";
    public const string DeviceName = "webui:device_name";
    public const string IsLocalAdmin = "webui:local_admin";
}

/// <summary>
/// 基于 AuthService 会话的 Cookie 认证处理器。
/// 会话在服务端绑定角色与来源设备，客户端无法通过改 Cookie/本地字段伪造角色。
/// </summary>
public sealed class WebUiAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "WebUiCookie";
    private readonly AuthService _auth;

    public WebUiAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        AuthService auth)
        : base(options, logger, encoder)
    {
        _auth = auth;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Cookies.TryGetValue(AuthService.AuthCookieName, out var token)
            || string.IsNullOrEmpty(token))
        {
            return AuthenticateResult.NoResult();
        }

        var session = await _auth.GetSessionAsync(token);
        if (session == null)
        {
            return AuthenticateResult.Fail("WebUI session expired or revoked");
        }

        var role = DeviceRoles.IsValid(session.Role) ? DeviceRoles.Normalize(session.Role) : DeviceRoles.Guest;
        var displayName = session.IsLocalAdmin
            ? "本机管理员"
            : (session.DeviceName ?? session.DeviceId ?? DeviceRoles.GetDisplayName(role));

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, displayName),
            new(ClaimTypes.Role, role),
            new(WebUiClaims.SessionToken, token),
            new(WebUiClaims.DeviceId, session.DeviceId ?? ""),
            new(WebUiClaims.DeviceName, session.DeviceName ?? ""),
            new(WebUiClaims.IsLocalAdmin, session.IsLocalAdmin ? "true" : "false")
        };

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    /// <summary>未登录：页面跳登录页，API 返回 401。</summary>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var path = Request.Path.Value ?? "/";
        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        var returnUrl = Uri.EscapeDataString(Request.PathBase + Request.Path + Request.QueryString);
        Response.Redirect($"{Request.PathBase}/login?returnUrl={returnUrl}");
        return Task.CompletedTask;
    }

    /// <summary>已登录但角色不足：页面跳友好无权限页，API 返回 403。</summary>
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        var path = Request.Path.Value ?? "/";
        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        Response.Redirect($"{Request.PathBase}/access-denied");
        return Task.CompletedTask;
    }
}
