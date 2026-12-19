extern alias webui;

using Xunit;

namespace Baihua.Family.Tests.Web;

/// <summary>AI 对话入口页：启停按钮只给管理员，文案不再展示旧的 docker 手工命令。</summary>
public class OpenWebUiLandingPageTests
{
    private const string BaseUrl = "http://192.168.3.9:8080";
    private const string GatewayUrl = "http://192.168.3.9/mg/ai/v1";

    [Fact]
    public void AdminRender_ShowsServiceToggleAndStatusApi()
    {
        var html = webui::Baihua.Web.Services.OpenWebUiLandingPage.Render(
            BaseUrl, GatewayUrl, canManageService: true);

        Assert.Contains("id=\"ow-service-toggle\"", html);
        Assert.Contains("id=\"ow-service-state\"", html);
        Assert.Contains("/api/open-webui/status", html);
        Assert.Contains("'/api/open-webui/' + action", html);
        Assert.DoesNotContain("__SERVICE_CONTROL__", html);
        Assert.DoesNotContain("open-webui-service-admin-only", html);
    }

    [Fact]
    public void NonAdminRender_HidesServiceToggle_ButKeepsLandingPage()
    {
        var html = webui::Baihua.Web.Services.OpenWebUiLandingPage.Render(BaseUrl, GatewayUrl);

        Assert.DoesNotContain("id=\"ow-service-toggle\"", html);
        Assert.DoesNotContain("data-testid=\"open-webui-service-toggle\"", html);
        Assert.Contains("open-webui-service-admin-only", html);
        Assert.Contains("href=\"http://192.168.3.9:8080/\"", html);
    }

    [Fact]
    public void DeploymentCopy_UsesBhAndPlatformRuntimes_NotDockerCommands()
    {
        var html = webui::Baihua.Web.Services.OpenWebUiLandingPage.Render(
            BaseUrl, GatewayUrl, canManageService: true);

        Assert.Contains("bh open-webui install", html);
        Assert.Contains("wslc.exe", html);
        Assert.Contains("podman", html);
        Assert.Contains("bh-openwebui-data", html);
        Assert.False(html.Contains("docker pull", StringComparison.OrdinalIgnoreCase));
        Assert.False(html.Contains("docker run", StringComparison.OrdinalIgnoreCase));
        Assert.False(html.Contains("docker volume rm", StringComparison.OrdinalIgnoreCase));
    }
}
