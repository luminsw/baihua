using System.Net.Http.Json;
using System.Text.Json;
using Baihua.Contracts.OpenWebUi;

namespace Baihua.Web.Services;

/// <summary>AI 对话入口页的 Open WebUI 状态 / 启停 API 客户端。</summary>
public partial class ApiService
{
    private static readonly JsonSerializerOptions OpenWebUiJsonOptions = JsonSerializerOptions.Web;

    public async Task<OpenWebUiRuntimeStatusDto?> GetOpenWebUiRuntimeStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
            using var response = await _httpClient.GetAsync("/api/open-webui/status", linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(linked.Token);
                _logger.LogWarning("读取 Open WebUI 服务状态失败: HTTP {Status} {Body}", (int)response.StatusCode, body);
                return null;
            }
            return await response.Content.ReadFromJsonAsync<OpenWebUiRuntimeStatusDto>(OpenWebUiJsonOptions, linked.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取 Open WebUI 服务状态失败");
            return null;
        }
    }

    public async Task<OpenWebUiRuntimeActionDto> OpenWebUiRuntimeActionAsync(string action, CancellationToken cancellationToken = default)
    {
        if (action is not ("start" or "stop"))
            throw new ArgumentException($"未知 Open WebUI 操作: {action}", nameof(action));

        // stop 会在后端等容器停止（最长约 80s）；启动接口最多 2.5 秒即返回、后台继续拉镜像。
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        using var response = await _httpClient.PostAsync($"/api/open-webui/{action}", null, linked.Token);
        var body = await response.Content.ReadAsStringAsync(linked.Token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(ExtractError(body, response.StatusCode));
        return await response.Content.ReadFromJsonAsync<OpenWebUiRuntimeActionDto>(OpenWebUiJsonOptions, linked.Token)
               ?? new OpenWebUiRuntimeActionDto { Ok = false, Message = "接口返回为空" };
    }
}
