using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Baihua.Core.Services;

/// <summary> studio 使用的 ComfyUI 客户端：支持双端点、图片上传、结果轮询与取文件。
/// 与 <see cref="ComfyUiClient"/> 并存——后者服务于既有 /api/draw，本类服务于六模态工作台。
/// </summary>
public sealed class ComfyStudioComfyClient
{
    private readonly IHttpClientFactory _factory;
    private readonly ILogger<ComfyStudioComfyClient> _logger;
    private readonly ComfyStudioOptions _options;

    public ComfyStudioComfyClient(
        IHttpClientFactory factory,
        ILogger<ComfyStudioComfyClient> logger,
        IOptions<ComfyStudioOptions> options)
    {
        _factory = factory;
        _logger = logger;
        _options = options.Value;
    }

    /// <summary>解析实际可用地址：127.0.0.1 不通时回退到 WSL 网卡地址。</summary>
    public async Task<string> ResolveAsync(string baseUrl, CancellationToken ct = default)
    {
        if (await ProbeAsync(baseUrl, ct)) return baseUrl;
        if (baseUrl.Contains("127.0.0.1"))
        {
            var alt = baseUrl.Replace("127.0.0.1", _options.FallbackHost);
            if (await ProbeAsync(alt, ct)) return alt;
        }
        return baseUrl;
    }

    public async Task<bool> ProbeAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            using var client = CreateClient(baseUrl, TimeSpan.FromSeconds(3));
            using var resp = await client.GetAsync("/system_stats", ct);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("ComfyUI 探测失败 {Url}: {Message}", baseUrl, ex.Message);
            return false;
        }
    }

    public async Task<string> UploadImageAsync(string baseUrl, byte[] bytes, string fileName, CancellationToken ct = default)
    {
        using var client = CreateClient(baseUrl, TimeSpan.FromMinutes(3));
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(bytes), "image", fileName);
        content.Add(new StringContent("true"), "overwrite");
        content.Add(new StringContent("input"), "type");
        using var resp = await client.PostAsync("/upload/image", content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"ComfyUI 上传图片失败 ({(int)resp.StatusCode}): {Truncate(body, 300)}");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? fileName : fileName;
        if (root.TryGetProperty("subfolder", out var s) && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } sub)
            name = $"{sub}/{name}";
        return name;
    }

    public async Task<string> SubmitAsync(string baseUrl, Dictionary<string, object> workflow, CancellationToken ct = default)
    {
        using var client = CreateClient(baseUrl, TimeSpan.FromSeconds(60));
        using var resp = await client.PostAsJsonAsync("/prompt", new { prompt = workflow }, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"ComfyUI 拒绝任务 ({(int)resp.StatusCode}): {Truncate(body, 400)}");
        using var doc = JsonDocument.Parse(body);
        // TryGetProperty 而不是 GetProperty：缺字段时前者给可读错误，后者抛 KeyNotFoundException
        return doc.RootElement.TryGetProperty("prompt_id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString() ?? throw new InvalidOperationException("ComfyUI 未返回 prompt_id")
            : throw new InvalidOperationException($"ComfyUI 未返回 prompt_id: {Truncate(body, 300)}");
    }

    /// <summary>
    /// 轮询 history；返回 null 表示尚未完成或本轮探测暂时失败。
    /// ComfyUI 为单线程服务，GPU 推理期间 /history 请求可能阻塞数十秒，
    /// 因此这里放宽超时并把暂时性失败当作“未完成”，由调用方继续轮询。
    /// </summary>
    public async Task<StudioComfyResult?> PollAsync(string baseUrl, string promptId, CancellationToken ct = default)
    {
        try
        {
            using var client = CreateClient(baseUrl, TimeSpan.FromMinutes(2));
            using var resp = await client.GetAsync($"/history/{Uri.EscapeDataString(promptId)}", ct);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty(promptId, out var entry)) return null;

        var status = entry.TryGetProperty("status", out var st) ? st : default;
        if (status.ValueKind == JsonValueKind.Object &&
            status.TryGetProperty("status_str", out var ss) && ss.GetString() == "error")
        {
            var messages = status.TryGetProperty("messages", out var ms)
                ? string.Join(" | ", ms.EnumerateArray().Select(m => Truncate(m.ToString(), 300)))
                : "unknown error";
            return new StudioComfyResult(true, new List<StudioComfyFile>(), Truncate(messages, 800));
        }

        var files = new List<StudioComfyFile>();
        if (entry.TryGetProperty("outputs", out var outputs))
        {
            foreach (var node in outputs.EnumerateObject())
            {
                foreach (var key in new[] { "images", "videos", "gifs" })
                {
                    if (!node.Value.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
                    foreach (var item in arr.EnumerateArray())
                    {
                        var filename = GetString(item, "filename");
                        if (filename.Length == 0) continue;
                        files.Add(new StudioComfyFile(
                            filename,
                            GetString(item, "subfolder"),
                            string.IsNullOrEmpty(GetString(item, "type")) ? "output" : GetString(item, "type")));
                    }
                }
            }
        }

        var completed = status.ValueKind == JsonValueKind.Object &&
                        status.TryGetProperty("completed", out var c) &&
                        c.ValueKind == JsonValueKind.True;
            return completed || files.Count > 0
                ? new StudioComfyResult(false, files, null)
                : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // 任务被外部取消，正常传播
        }
        catch (Exception ex)
        {
            // HttpClient 超时或连接重置：ComfyUI 推理忙时的暂时性失败，当作“未完成”继续轮询
            _logger.LogDebug("ComfyUI history 轮询暂时失败，稍后重试: {Message}", ex.Message);
            return null;
        }
    }

    public async Task<byte[]> GetFileAsync(string baseUrl, StudioComfyFile file, CancellationToken ct = default)
    {
        using var client = CreateClient(baseUrl, TimeSpan.FromMinutes(3));
        var query = Uri.EscapeDataString(file.Filename);
        var sub = Uri.EscapeDataString(file.Subfolder);
        var type = Uri.EscapeDataString(file.Type);
        return await client.GetByteArrayAsync($"/view?filename={query}&subfolder={sub}&type={type}", ct);
    }

    private HttpClient CreateClient(string baseUrl, TimeSpan timeout)
    {
        var client = _factory.CreateClient();
        client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        client.Timeout = timeout;
        return client;
    }

    private static string GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}

public sealed record StudioComfyFile(string Filename, string Subfolder, string Type);
public sealed record StudioComfyResult(bool IsError, List<StudioComfyFile> Files, string? Error);

/// <summary> OVMS OpenAI 兼容视觉客户端：图生文 / 视频生文（多帧图片）。</summary>
public sealed class ComfyStudioVisionClient
{
    private readonly IHttpClientFactory _factory;
    private readonly ILogger<ComfyStudioVisionClient> _logger;
    private readonly ComfyStudioOptions _options;

    public ComfyStudioVisionClient(
        IHttpClientFactory factory,
        ILogger<ComfyStudioVisionClient> logger,
        IOptions<ComfyStudioOptions> options)
    {
        _factory = factory;
        _logger = logger;
        _options = options.Value;
    }

    public async Task<bool> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            using var client = _factory.CreateClient();
            client.BaseAddress = new Uri(_options.OvmsUrl.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(3);
            using var resp = await client.GetAsync("/v1/models", ct);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("OVMS 探测失败: {Message}", ex.Message);
            return false;
        }
    }

    public async Task<string> DescribeAsync(string question, IReadOnlyList<byte[]> images, CancellationToken ct = default)
    {
        if (images.Count == 0) throw new ArgumentException("视觉理解需要至少一张图片", nameof(images));

        var content = new List<object>();
        if (images.Count > 1)
            content.Add(new { type = "text", text = "以下图片按时间顺序来自同一段视频，请把它们理解为连续画面，而不是无关场景。" });
        content.Add(new { type = "text", text = string.IsNullOrWhiteSpace(question) ? "请描述这张图片的内容。" : question });
        foreach (var bytes in images)
        {
            var mime = DetectMime(bytes);
            var dataUrl = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            content.Add(new { type = "image_url", image_url = new { url = dataUrl } });
        }

        using var client = _factory.CreateClient();
        client.BaseAddress = new Uri(_options.OvmsUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromMinutes(_options.VisionTimeoutMinutes);
        using var resp = await client.PostAsJsonAsync("/v1/chat/completions", new
        {
            model = _options.VisionModel,
            messages = new[] { new { role = "user", content } },
            max_tokens = 1024
        }, JsonOptions, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"OVMS 返回 {(int)resp.StatusCode}: {Truncate(body, 400)}");
        return ParseContent(body);
    }

    /// <summary>
    /// 解析 OpenAI 兼容响应。用 GetProperty 链会抛 KeyNotFoundException（用户只看到
    /// "The given key was not present"），这里改成带响应体摘要的可读错误。
    /// </summary>
    internal static string ParseContent(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                choices[0].ValueKind == JsonValueKind.Object &&
                choices[0].TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.Object &&
                message.TryGetProperty("content", out var content))
            {
                // content: null 是合法返回（例如模型只回了工具调用），按空文本处理
                if (content.ValueKind == JsonValueKind.Null) return "";
                if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? "";
            }
        }
        catch (JsonException) { }

        throw new InvalidOperationException($"OVMS 响应缺少 choices[0].message.content: {Truncate(body, 400)}");
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>按文件头嗅探 MIME：OVMS 的 data URL 必须与实际字节一致，否则可能被拒。</summary>
    internal static string DetectMime(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8) return "image/jpeg";
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "image/png";
        if (bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return "image/webp";
        // GIF87a / GIF89a：之前漏判会当成 PNG 发出去（工作台允许上传 .gif）
        if (bytes.Length >= 6 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8')
            return "image/gif";
        return "image/png";
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
