using System.Security.Claims;
using Baihua.Contracts.Devices;
using Baihua.Web.Security;
using Microsoft.AspNetCore.Components.Authorization;

namespace Baihua.Web.Services;

public sealed record WebUiUserInfo(
    bool IsAuthenticated,
    string Role,
    string? DeviceId,
    string? DeviceName,
    bool IsLocalAdmin)
{
    public bool IsAdmin => IsAuthenticated && Role == DeviceRoles.Admin;
    public bool IsFamily => IsAuthenticated && Role == DeviceRoles.Family;
    public bool IsGuest => IsAuthenticated && Role == DeviceRoles.Guest;
    public string RoleDisplayName => DeviceRoles.GetDisplayName(Role);
    public string IdentityLabel => Role == DeviceRoles.Guest ? "访客" : DeviceRoles.GetDisplayName(Role);
}

/// <summary>
/// 当前 Blazor 电路用户的角色/身份访问器。
/// 从 Cookie 认证状态（服务端会话）读取，不信任浏览器端可修改的数据。
/// 订阅 AuthenticationStateChanged，会话被撤销/角色变化后会取到最新状态。
/// </summary>
public sealed class WebUiUserService : IDisposable
{
    private readonly AuthenticationStateProvider _authenticationStateProvider;
    private Task<AuthenticationState>? _authenticationStateTask;

    public WebUiUserService(AuthenticationStateProvider authenticationStateProvider)
    {
        _authenticationStateProvider = authenticationStateProvider;
        _authenticationStateTask = _authenticationStateProvider.GetAuthenticationStateAsync();
        _authenticationStateProvider.AuthenticationStateChanged += OnAuthenticationStateChanged;
    }

    private void OnAuthenticationStateChanged(Task<AuthenticationState> task)
    {
        _authenticationStateTask = task;
    }

    public async Task<WebUiUserInfo> GetAsync()
    {
        var task = _authenticationStateTask ??= _authenticationStateProvider.GetAuthenticationStateAsync();
        var state = await task;
        var user = state.User;
        var roleClaim = user.FindFirst(ClaimTypes.Role)?.Value;
        var role = DeviceRoles.IsValid(roleClaim) ? DeviceRoles.Normalize(roleClaim) : DeviceRoles.Guest;
        return new WebUiUserInfo(
            user.Identity?.IsAuthenticated == true,
            role,
            user.FindFirst(WebUiClaims.DeviceId)?.Value,
            user.FindFirst(WebUiClaims.DeviceName)?.Value,
            string.Equals(user.FindFirst(WebUiClaims.IsLocalAdmin)?.Value, "true", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        _authenticationStateProvider.AuthenticationStateChanged -= OnAuthenticationStateChanged;
    }
}
