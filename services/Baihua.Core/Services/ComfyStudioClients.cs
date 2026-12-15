using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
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

    /// <summary>
    /// 提交任务。clientId 非空时随 prompt 一起发给 ComfyUI，让 progress 事件只推给该 WebSocket 会话
    /// （见 server.py post_prompt: extra_data["client_id"]）。必须在提交前连上 /ws?clientId=。
    /// </summary>
    public async Task<string> SubmitAsync(string baseUrl, Dictionary<string, object> workflow, CancellationToken ct = default, string? clientId = null)
    {
        using var client = CreateClient(baseUrl, TimeSpan.FromSeconds(60));
        var payload = string.IsNullOrEmpty(clientId)
            ? (object)new { prompt = workflow }
            : new { prompt = workflow, client_id = clientId };
        using var resp = await client.PostAsJsonAsync("/prompt", payload, ct);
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

/// <summary>
/// ComfyUI WebSocket 进度监听器。必须在 SubmitAsync 之前建立连接并拿到 ClientId，
/// 提交时把同一个 id 带过去，ComfyUI 才会把 progress 事件定向推给这个会话。
///
/// 只保留一个"当前快照"而不是事件历史：任务串行执行、页面每 2 秒轮询一次，
/// 读到的永远是最新一步即可。连接失败不抛给调用方——降级为无进度显示，不影响生成。
/// </summary>
public sealed class ComfyProgressListener : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly CancellationTokenSource _cts;
    private Task? _reader;
    private readonly ILogger _logger;
    private ComfyProgressSnapshot? _current;

    /// <summary>给 SubmitAsync 用的会话标识，也是 /ws?clientId= 的值。</summary>
    public string ClientId { get; }

    /// <summary>最新进度快照；未收到 progress 事件时为 null。</summary>
    public ComfyProgressSnapshot? Current => Volatile.Read(ref _current);

    private ComfyProgressListener(string clientId, ILogger logger, CancellationToken ct)
    {
        ClientId = clientId;
        _logger = logger;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // 注意：读取循环必须等 ConnectAsync 成功后才启动——ClientWebSocket 未连接时 State=None，
        // 过早启动会立刻退出 while，之后再也不会收到任何 progress 事件。
    }

    /// <summary>连接失败返回 null（调用方降级为无进度），不阻断生成任务。</summary>
    public static async Task<ComfyProgressListener?> ConnectAsync(
        string baseUrl, ILogger logger, TimeSpan? connectTimeout = null, CancellationToken ct = default)
    {
        var clientId = Guid.NewGuid().ToString("N");
        var listener = new ComfyProgressListener(clientId, logger, ct);
        try
        {
            var uri = new Uri($"{WebSocketUrl(baseUrl)}?clientId={clientId}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(connectTimeout ?? TimeSpan.FromSeconds(5));
            await listener._ws.ConnectAsync(uri, timeout.Token);
            listener._reader = Task.Run(() => listener.ReadLoopAsync(listener._cts.Token));
            return listener;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug("ComfyUI 进度 WebSocket 连接超时，降级为无进度显示");
            await listener.DisposeAsync();
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "ComfyUI 进度 WebSocket 连接失败，降级为无进度显示");
            await listener.DisposeAsync();
            return null;
        }
    }

    private static string WebSocketUrl(string baseUrl)
    {
        var uri = new Uri(baseUrl.TrimEnd('/'));
        var scheme = uri.Scheme == "https" ? "wss" : "ws";
        return $"{scheme}://{uri.Authority}/ws";
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (result.Count > 0) ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) continue;
                var snapshot = TryParseProgress(Encoding.UTF8.GetString(ms.ToArray()));
                if (snapshot != null) Volatile.Write(ref _current, snapshot);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex)
        {
            _logger.LogDebug(ex, "ComfyUI 进度 WebSocket 断开，停止进度更新");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ComfyUI 进度 WebSocket 读取异常，停止进度更新");
        }
    }

    /// <summary>
    /// 解析 ComfyUI 的 progress 事件：{"type":"progress","data":{"value":3,"max":20,"prompt_id":"...","node":"11"}}。
    /// 其他类型（status / executing / progress_state）返回 null；字段缺失同样忽略，不抛异常。
    /// </summary>
    internal static ComfyProgressSnapshot? TryParseProgress(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "progress") return null;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
            if (!data.TryGetProperty("value", out var v) || !v.TryGetInt32(out var value)) return null;
            if (!data.TryGetProperty("max", out var m) || !m.TryGetInt32(out var max) || max <= 0) return null;
            var promptId = data.TryGetProperty("prompt_id", out var p) ? p.GetString() ?? "" : "";
            var node = data.TryGetProperty("node", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            return new ComfyProgressSnapshot(value, max, promptId, node);
        }
        catch (JsonException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        try
        {
            if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        catch { /* 关闭失败不影响任务 */ }
        try { if (_reader != null) await _reader.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* 读取循环可能已退出 */ }
        _ws.Dispose();
        _cts.Dispose();
    }
}

/// <summary>一次 progress 事件的快照；Percent 是钳制到 0-100 的整数百分比。</summary>
public sealed record ComfyProgressSnapshot(int Step, int Max, string PromptId, string? Node)
{
    public int Percent => Max > 0 ? Math.Clamp(Step * 100 / Max, 0, 100) : 0;
}

public sealed record StudioComfyFile(string Filename, string Subfolder, string Type);
public sealed record StudioComfyResult(bool IsError, List<StudioComfyFile> Files, string? Error);

/// <summary>
/// OpenAI 兼容视觉客户端（多平台路由）：按 <see cref="VisionEndpointResolver"/> 解析出的
/// 端点顺序依次尝试（macOS 默认 MLX-VLM → OVMS，Windows/Linux 默认 OVMS），失败自动回退。
/// </summary>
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
        List<VisionEndpoint> endpoints;
        try
        {
            endpoints = VisionEndpointResolver.Resolve(_options);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "视觉端点配置无效，无法探测");
            return false;
        }

        foreach (var endpoint in endpoints)
        {
            try
            {
                if (await ProbeEndpointAsync(endpoint, ct)) return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
        }
        return false;
    }

    internal async Task<bool> ProbeEndpointAsync(VisionEndpoint endpoint, CancellationToken ct = default)
    {
        try
        {
            using var client = CreateClient(endpoint, TimeSpan.FromSeconds(3));
            using var resp = await client.GetAsync(endpoint.RelativePath("models"), ct);
            return resp.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug("{Endpoint} 探测失败: {Message}", endpoint.DisplayName, ex.Message);
            return false;
        }
    }

    public async Task<string> DescribeAsync(string question, IReadOnlyList<byte[]> images, CancellationToken ct = default)
        => (await DescribeDetailedAsync(question, images, ct)).Text;

    public async Task<VisionDescribeResult> DescribeDetailedAsync(
        string question, IReadOnlyList<byte[]> images, CancellationToken ct = default)
    {
        if (images.Count == 0) throw new ArgumentException("视觉理解需要至少一张图片", nameof(images));

        var endpoints = VisionEndpointResolver.Resolve(_options);
        var content = BuildContent(question, images);
        var failures = new List<(VisionEndpoint Endpoint, Exception Error)>();

        foreach (var endpoint in endpoints)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var client = CreateClient(endpoint, endpoint.Timeout);
                using var resp = await client.PostAsJsonAsync(endpoint.RelativePath("chat/completions"), new
                {
                    model = endpoint.Model,
                    messages = new[] { new { role = "user", content } },
                    max_tokens = 1024
                }, JsonOptions, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    throw new InvalidOperationException($"{endpoint.DisplayName} 返回 {(int)resp.StatusCode}: {Truncate(body, 400)}");
                var text = ParseContent(body, endpoint.DisplayName);
                if (failures.Count > 0)
                    _logger.LogWarning("视觉端点回退成功：{Endpoint}（先前失败 {Count} 个）", endpoint.Target, failures.Count);
                return new VisionDescribeResult(text, endpoint);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 单端点保持旧行为（原异常类型/消息不变）；多端点聚合失败原因，避免只剩最后一个端点掩盖前因
                if (endpoints.Count == 1) throw;
                failures.Add((endpoint, ex));
                _logger.LogWarning(ex, "视觉端点 {Endpoint} 调用失败，尝试下一个", endpoint.Target);
            }
        }

        throw new InvalidOperationException(BuildAllFailedMessage(failures));
    }

    private static List<object> BuildContent(string question, IReadOnlyList<byte[]> images)
    {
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
        return content;
    }

    private HttpClient CreateClient(VisionEndpoint endpoint, TimeSpan timeout)
    {
        var client = _factory.CreateClient();
        client.BaseAddress = new Uri(endpoint.BaseUrl.TrimEnd('/') + "/");
        client.Timeout = timeout;
        if (!string.IsNullOrWhiteSpace(endpoint.ApiKey))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
        return client;
    }

    private static string BuildAllFailedMessage(List<(VisionEndpoint Endpoint, Exception Error)> failures)
    {
        var details = failures.Select(f => $"{f.Endpoint.Target}：{DescribeFailure(f.Error)}");
        return "所有视觉模型端点均调用失败：" + string.Join("；", details);
    }

    private static string DescribeFailure(Exception ex) => ex switch
    {
        TaskCanceledException => "请求超时",
        TimeoutException => "请求超时",
        HttpRequestException hre => $"无法连接（{hre.Message}）",
        _ => ex.Message
    };

    /// <summary>
    /// 解析 OpenAI 兼容响应。用 GetProperty 链会抛 KeyNotFoundException（用户只看到
    /// "The given key was not present"），这里改成带响应体摘要的可读错误。
    /// </summary>
    internal static string ParseContent(string body, string source = "OVMS")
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

        throw new InvalidOperationException($"{source} 响应缺少 choices[0].message.content: {Truncate(body, 400)}");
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
