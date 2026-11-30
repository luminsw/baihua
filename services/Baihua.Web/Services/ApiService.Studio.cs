using System.Net.Http.Json;
using System.Text.Json;
using Baihua.Contracts.Draw;

namespace Baihua.Web.Services;

/// <summary>六模态生成工作台 API 客户端。契约类型来自 Baihua.Contracts.Draw，前后端共用。</summary>
public partial class ApiService
{
    private static readonly JsonSerializerOptions StudioJsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<StudioStatusDto?> GetStudioStatusAsync(CancellationToken ct = default)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await _httpClient.GetAsync("/api/studio/status", linked.Token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<StudioStatusDto>(StudioJsonOptions, linked.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取工作台状态失败");
            return null;
        }
    }

    public async Task<StudioSubmitDto?> SubmitStudioJobAsync(StudioGenerateRequest request, CancellationToken ct = default)
    {
        using var response = await _httpClient.PostAsJsonAsync("/api/studio/generate", request, StudioJsonOptions, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(ExtractError(body, response.StatusCode));
        return await response.Content.ReadFromJsonAsync<StudioSubmitDto>(StudioJsonOptions, ct);
    }

    public async Task<StudioTaskDto?> GetStudioTaskAsync(string id, CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.GetAsync($"/api/studio/task/{Uri.EscapeDataString(id)}", ct);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<StudioTaskDto>(StudioJsonOptions, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "查询工作台任务失败: {TaskId}", id);
            return null;
        }
    }

    public async Task<StudioUploadDto?> UploadStudioImageAsync(byte[] bytes, string name, CancellationToken ct = default)
    {
        var dataUrl = $"data:image/png;base64,{Convert.ToBase64String(bytes)}";
        using var response = await _httpClient.PostAsJsonAsync(
            "/api/studio/upload", new StudioUploadRequest { Name = name, Data = dataUrl }, StudioJsonOptions, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(ExtractError(body, response.StatusCode));
        return await response.Content.ReadFromJsonAsync<StudioUploadDto>(StudioJsonOptions, ct);
    }

    public async Task<List<StudioGalleryItemDto>> GetStudioGalleryAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.GetAsync("/api/studio/gallery", ct);
            if (!response.IsSuccessStatusCode) return new List<StudioGalleryItemDto>();
            var result = await response.Content.ReadFromJsonAsync<Dictionary<string, List<StudioGalleryItemDto>>>(StudioJsonOptions, ct);
            return result?.GetValueOrDefault("items") ?? new List<StudioGalleryItemDto>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取工作台历史失败");
            return new List<StudioGalleryItemDto>();
        }
    }

    public async Task<Dictionary<string, StudioPresetCapabilityDto>> GetStudioPresetsAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.GetAsync("/api/studio/presets", ct);
            if (!response.IsSuccessStatusCode) return new Dictionary<string, StudioPresetCapabilityDto>();
            return await response.Content.ReadFromJsonAsync<Dictionary<string, StudioPresetCapabilityDto>>(StudioJsonOptions, ct)
                   ?? new Dictionary<string, StudioPresetCapabilityDto>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "获取灵感库失败");
            return new Dictionary<string, StudioPresetCapabilityDto>();
        }
    }

    public async Task<StudioServiceActionDto?> StudioServiceActionAsync(string name, string action, CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.PostAsync($"/api/studio/service/{Uri.EscapeDataString(name)}/{Uri.EscapeDataString(action)}", null, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(ExtractError(body, response.StatusCode));
            return await response.Content.ReadFromJsonAsync<StudioServiceActionDto>(StudioJsonOptions, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "工作台服务操作失败: {Name}/{Action}", name, action);
            throw;
        }
    }

    private static string ExtractError(string body, System.Net.HttpStatusCode status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                return err.GetString() ?? $"HTTP {(int)status}";
        }
        catch { }
        return $"HTTP {(int)status}";
    }
}
