using System.Net.Http.Json;
using System.Text.Json;
using Baihua.Contracts.Draw;

namespace Baihua.Web.Services;

/// <summary>六模态生成工作台 API 客户端。契约类型来自 Baihua.Contracts.Draw，前后端共用。</summary>
public partial class ApiService
{
    // 统一用 JsonSerializerOptions.Web（camelCase + 大小写不敏感）：之前这里只有
    // PropertyNameCaseInsensitive（只影响反序列化），序列化仍输出 PascalCase，
    // 依赖后端容错大小写才能跑通，属于 AGENTS.md 明令避免的写法。
    private static readonly JsonSerializerOptions StudioJsonOptions = JsonSerializerOptions.Web;

    public async Task<StudioStatusDto?> GetStudioStatusAsync(bool force = false, CancellationToken ct = default)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(15));
            // force=true：用户手动点「刷新」时跳过后端 2 秒缓存，保证看到的是实时状态
            var url = force ? "/api/studio/status?force=true" : "/api/studio/status";
            using var response = await _httpClient.GetAsync(url, linked.Token);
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
        // 按文件名推断 MIME：一律写 image/png 会把 JPEG/GIF 存成 .png（服务端按 MIME 定后缀）
        var dataUrl = StudioMedia.BuildDataUrl(bytes, name);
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

    /// <summary>删除一条工作台历史（结果文件一并删除）。</summary>
    public async Task<bool> DeleteStudioGalleryItemAsync(string id, CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.DeleteAsync($"/api/studio/gallery/{Uri.EscapeDataString(id)}", ct);
            if (response.IsSuccessStatusCode) return true;
            _logger.LogWarning("删除工作台历史失败: {Id} HTTP {Status}", id, (int)response.StatusCode);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除工作台历史失败: {Id}", id);
            return false;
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

    /// <summary>
    /// 读取工作室媒体文件（WebUI 同源代理 /api/studio/{path} 用）。
    ///
    /// 页面的 &lt;img&gt;/&lt;video&gt; 由浏览器直接请求 WebUI(5177)，而媒体实际由后端(8788) 提供；
    /// 之前页面里写相对 URL，浏览器请求 5177 一律 404（上传缩略图/结果图/历史画廊全破图）。
    /// </summary>
    public async Task<(byte[] Bytes, string ContentType)?> GetStudioMediaAsync(string relativePath, CancellationToken ct = default)
    {
        if (!StudioMedia.IsServableMediaPath(relativePath)) return null;

        try
        {
            EnsurePrimaryBaseAddress();
            using var response = await _httpClient.GetAsync($"/api/studio/{relativePath}", ct);
            if (!response.IsSuccessStatusCode) return null;

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            var contentType = response.Content.Headers.ContentType?.MediaType
                              ?? StudioMedia.ContentTypeFromPath(relativePath);
            return (bytes, contentType);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取工作台媒体失败: {Path}", relativePath);
            return null;
        }
    }

    /// <summary>打开结果文件夹（在宿主机文件管理器里）。path 为空 = 根目录，否则为日期子目录。</summary>
    public async Task<(bool Ok, string Message, string Path)> OpenStudioResultsFolderAsync(string? path = null, CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.PostAsJsonAsync("/api/studio/folder/open",
                new StudioOpenFolderRequest { Path = path }, StudioJsonOptions, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                return (false, ExtractError(body, response.StatusCode), "");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            var message = root.TryGetProperty("message", out var msg) ? msg.GetString() ?? "" : "";
            var dir = root.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
            return (ok, message, dir);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "打开结果文件夹失败");
            return (false, ex.Message, "");
        }
    }

    /// <summary>删除一个上传图片（移除缩略图时调用）。被任务引用的后端会拒绝（返回 false）。</summary>
    public async Task<bool> DeleteStudioUploadAsync(string id, CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.DeleteAsync($"/api/studio/uploads/{Uri.EscapeDataString(id)}", ct);
            if (!response.IsSuccessStatusCode) return false;
            var body = await response.Content.ReadAsStringAsync(ct);
            return body.Contains("\"ok\":true", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除工作台上传图片失败: {Id}", id);
            return false;
        }
    }

    /// <summary>把中文提示词翻成英文（图生图只认英文）。</summary>
    public async Task<(bool Ok, string Text, string Error)> TranslateStudioPromptAsync(string prompt, CancellationToken ct = default)
    {
        try
        {
            using var response = await _httpClient.PostAsJsonAsync("/api/studio/translate",
                new StudioTranslateRequest { Prompt = prompt }, StudioJsonOptions, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) return (false, "", ExtractError(body, response.StatusCode));

            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("text", out var text)
                ? (true, text.GetString() ?? "", "")
                : (false, "", "翻译返回为空");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "翻译提示词失败");
            return (false, "", ex.Message);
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
