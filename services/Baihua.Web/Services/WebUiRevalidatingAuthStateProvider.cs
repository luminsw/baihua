using Baihua.Web.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace Baihua.Web.Services;

/// <summary>
/// 定期校验 WebUI 会话是否仍有效：设备被撤销、解绑或角色变更后，
/// 后端会撤销该设备的 WebUI 会话，Blazor 电路在下一轮校验时退出（不再保留旧权限菜单/页面）。
/// </summary>
public sealed class WebUiRevalidatingAuthStateProvider : RevalidatingServerAuthenticationStateProvider
{
    private readonly AuthService _auth;

    public WebUiRevalidatingAuthStateProvider(
        ILoggerFactory loggerFactory,
        AuthService auth)
        : base(loggerFactory)
    {
        _auth = auth;
    }

    protected override TimeSpan RevalidationInterval => TimeSpan.FromSeconds(15);

    protected override async Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState,
        CancellationToken cancellationToken)
    {
        var token = authenticationState.User.FindFirst(WebUiClaims.SessionToken)?.Value;
        if (string.IsNullOrEmpty(token)) return false;
        return await _auth.GetSessionAsync(token) != null;
    }
}
