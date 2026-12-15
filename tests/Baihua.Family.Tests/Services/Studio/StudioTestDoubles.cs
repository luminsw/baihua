using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Baihua.Contracts.Ai;
using Baihua.Core.Modules;
using Baihua.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Baihua.Family.Tests.Services.Studio;

/// <summary>
/// 生成工作室（Studio）测试用替身：
/// - <see cref="FakeComfyServer"/> / <see cref="FakeOvmsServer"/>：进程内真 HTTP 假后端，
///   让 ComfyStudioService 走真实 HttpClient 全链路（提交→轮询→取文件→落盘），
///   避免只测 mock 之间的互相调用。
/// - <see cref="RecordingArtworkStore"/>：记录写入 ComfyArtworks 的请求。
/// - <see cref="StudioHost"/>：一次性装配 Service/Clients/Options（临时数据目录，绝不拉起真进程）。
/// </summary>
internal sealed class FakeComfyServer : IAsyncDisposable
{
    private const string DefaultHistory = "{}";
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _sync = new();
    private int _ready = 1;
    private bool _disposed;

    public FakeComfyServer()
    {
        var port = StudioHost.GetFreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public string BaseUrl { get; }

    /// <summary>/system_stats 是否成功（模拟 ComfyUI 就绪）。推理中可置 false 模拟探测超时。</summary>
    public bool ProbeReady
    {
        get => Volatile.Read(ref _ready) == 1;
        set => Volatile.Write(ref _ready, value ? 1 : 0);
    }

    public volatile string HistoryBody = "{}";
    public volatile string PromptId = "pid-1";
    public volatile string UploadedName = "uploaded.png";
    public byte[] FileBytes = StudioHost.TinyPng();
    public string FileContentType = "image/png";

    /// <summary>/prompt 处理时人为挂起的毫秒数（用于检测队列是否真的串行）。</summary>
    public int SubmitDelayMs;

    public int ProbeCount;
    public int SubmitCount;
    public int ViewCount;
    public int UploadCount;
    public int MaxConcurrentSubmits;
    private int _inFlightSubmits;

    public List<string> SubmittedWorkflows { get; } = new();
    public List<string> UploadBodies { get; } = new();
    public List<string> ViewQueries { get; } = new();

    public string? LastSubmittedWorkflow { get { lock (_sync) return SubmittedWorkflows.LastOrDefault(); } }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            switch (path)
            {
                case "/system_stats":
                    Interlocked.Increment(ref ProbeCount);
                    await WriteTextAsync(ctx, ProbeReady ? 200 : 503, "{\"system\":{\"os\":\"test\"}}");
                    break;

                case "/prompt" when ctx.Request.HttpMethod == "POST":
                {
                    var body = await ReadBodyAsync(ctx);
                    lock (_sync) SubmittedWorkflows.Add(body);
                    Interlocked.Increment(ref SubmitCount);
                    var inFlight = Interlocked.Increment(ref _inFlightSubmits);
                    StudioHost.InterlockedMax(ref MaxConcurrentSubmits, inFlight);
                    try
                    {
                        if (SubmitDelayMs > 0) await Task.Delay(SubmitDelayMs);
                        await WriteTextAsync(ctx, 200, JsonSerializer.Serialize(new { prompt_id = PromptId }));
                    }
                    finally { Interlocked.Decrement(ref _inFlightSubmits); }
                    break;
                }

                case var _ when path.StartsWith("/history/"):
                    await WriteTextAsync(ctx, 200, HistoryBody ?? DefaultHistory);
                    break;

                case "/view":
                    Interlocked.Increment(ref ViewCount);
                    lock (_sync) ViewQueries.Add(ctx.Request.Url?.Query ?? "");
                    await WriteBytesAsync(ctx, 200, FileBytes, FileContentType);
                    break;

                case "/upload/image":
                {
                    var body = await ReadBodyAsync(ctx);
                    lock (_sync) UploadBodies.Add(body);
                    Interlocked.Increment(ref UploadCount);
                    await WriteTextAsync(ctx, 200,
                        JsonSerializer.Serialize(new { name = UploadedName, subfolder = "", type = "input" }));
                    break;
                }

                default:
                    await WriteTextAsync(ctx, 404, "not found");
                    break;
            }
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { }
        }
    }

    /// <summary>构造一条"生成成功、含 images 输出"的 history 响应。</summary>
    public static string CompletedHistory(string promptId, params string[] filenames)
    {
        var images = string.Join(",", filenames.Select(f =>
            JsonSerializer.Serialize(new { filename = f, subfolder = "", type = "output" })));
        return $"{{\"{promptId}\":{{\"status\":{{\"completed\":true,\"status_str\":\"success\"}},\"outputs\":{{\"6\":{{\"images\":[{images}]}}}}}}}}";
    }

    /// <summary>构造一条"输出为空"的 history 响应。</summary>
    public static string CompletedWithoutOutput(string promptId)
        => $"{{\"{promptId}\":{{\"status\":{{\"completed\":true,\"status_str\":\"success\"}},\"outputs\":{{}}}}}}";

    /// <summary>构造一条 ComfyUI 执行报错的 history 响应。</summary>
    public static string ErrorHistory(string promptId, string message = "OOM")
        => $"{{\"{promptId}\":{{\"status\":{{\"status_str\":\"error\",\"completed\":false,\"messages\":[[\"execution_error\",{{\"exception_message\":\"{message}\"}}]]}},\"outputs\":{{}}}}}}";

    private static async Task<string> ReadBodyAsync(HttpListenerContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static Task WriteTextAsync(HttpListenerContext ctx, int status, string body)
        => WriteBytesAsync(ctx, status, Encoding.UTF8.GetBytes(body), "application/json");

    private static async Task WriteBytesAsync(HttpListenerContext ctx, int status, byte[] bytes, string contentType)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        await Task.WhenAny(_loop, Task.Delay(2000));
        _cts.Dispose();
    }
}

/// <summary>进程内假 OVMS（OpenAI 兼容视觉接口）。</summary>
internal sealed class FakeOvmsServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly object _sync = new();
    private bool _disposed;

    public FakeOvmsServer()
    {
        var port = StudioHost.GetFreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    public string BaseUrl { get; }

    /// <summary>视觉模型回复内容。</summary>
    public volatile string Reply = "这是一张纯红色背景图。";

    /// <summary>非 0 时返回该 HTTP 状态码（模拟下游失败）。</summary>
    public int FailStatus;

    /// <summary>非空时原样返回该响应体（模拟畸形响应）。</summary>
    public volatile string? RawResponse = null;

    public int ProbeCount => Volatile.Read(ref _probeCount);
    private int _probeCount;
    public int ChatCount => Volatile.Read(ref _chatCount);
    private int _chatCount;

    public List<string> ChatRequestBodies { get; } = new();

    public string? LastChatRequest { get { lock (_sync) return ChatRequestBodies.LastOrDefault(); } }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception) { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == "/v1/models")
            {
                Interlocked.Increment(ref _probeCount);
                await WriteTextAsync(ctx, 200, "{\"object\":\"list\",\"data\":[{\"id\":\"qwen3-vl-4b\"}]}");
                return;
            }

            if (path == "/v1/chat/completions")
            {
                Interlocked.Increment(ref _chatCount);
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                lock (_sync) ChatRequestBodies.Add(body);

                if (FailStatus != 0)
                {
                    await WriteTextAsync(ctx, FailStatus, "{\"error\":\"boom\"}");
                    return;
                }

                var raw = RawResponse;
                var response = raw ?? JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { role = "assistant", content = Reply } } }
                });
                await WriteTextAsync(ctx, 200, response);
                return;
            }

            await WriteTextAsync(ctx, 404, "not found");
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { }
        }
    }

    private static async Task WriteTextAsync(HttpListenerContext ctx, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        await Task.WhenAny(_loop, Task.Delay(2000));
        _cts.Dispose();
    }
}

/// <summary>记录写入 ComfyArtworks 的请求（共享历史）。</summary>
internal sealed class RecordingArtworkStore : IComfyArtworkStore
{
    private readonly object _sync = new();

    public List<SaveAiComfyArtworkRequest> Saved { get; } = new();

    public Task<List<AiComfyArtworkDto>> ListAsync(int limit = 50, string? kind = null, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            var query = Saved.AsEnumerable();
            if (!string.IsNullOrEmpty(kind)) query = query.Where(s => s.Kind == kind);
            return Task.FromResult(query.Take(Math.Clamp(limit, 1, 500)).Select(ToDto).ToList());
        }
    }

    public Task<AiComfyArtworkDto> CreateAsync(SaveAiComfyArtworkRequest request, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            Saved.Add(request);
            return Task.FromResult(ToDto(request));
        }
    }

    public Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    private AiComfyArtworkDto ToDto(SaveAiComfyArtworkRequest r) => new()
    {
        Kind = r.Kind,
        Prompt = r.Prompt,
        Model = r.Model,
        ParamsJson = r.ParamsJson,
        FileName = r.FileName,
        Subfolder = r.Subfolder,
        FileType = r.FileType,
        PromptId = r.PromptId,
        IsSuccess = r.IsSuccess,
        ErrorMessage = r.ErrorMessage,
        DurationSeconds = r.DurationSeconds
    };
}

/// <summary>每个请求都新建裸 HttpClient（生产代码自行设置 BaseAddress/Timeout）。</summary>
internal sealed class PlainHttpClientFactory : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new();
}

/// <summary>可编程 HttpMessageHandler：记录请求与请求体，按委托返回响应。</summary>
internal sealed class StubHttpHandler : HttpMessageHandler
{
    /// <summary>响应工厂；为 null 时返回 200 "{}"。</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Handler { get; set; }

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> RequestBodies { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        RequestBodies.Add(request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken));

        if (Handler == null)
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };

        return await Handler(request, cancellationToken);
    }
}

internal sealed class StubHttpClientFactory : IHttpClientFactory
{
    private readonly HttpMessageHandler _handler;
    public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

    public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
}

/// <summary>生成工作室测试宿主：临时数据目录 + 可选假后端 + 真实 Core 服务装配。</summary>
internal sealed class StudioHost : IDisposable
{
    private readonly List<IDisposable> _disposables = new();
    private bool _disposed;

    public StudioHost(Action<ComfyStudioOptions>? configure = null, string? dataDir = null)
    {
        DataDir = dataDir ?? Path.Combine(Path.GetTempPath(), "StudioTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DataDir);

        Options = new ComfyStudioOptions
        {
            Enabled = true,
            DataDirectory = DataDir,
            ResourceDirectory = Path.Combine(RepoRoot(), "services", "Baihua.Core", "ComfyStudio"),
            AutoStartServices = false,
            // 指向不存在的脚本：测试里绝不允许真的拉起 ComfyUI / bh
            StartOvScript = Path.Combine(DataDir, "no-such-ov.ps1"),
            StartMainScript = Path.Combine(DataDir, "no-such-main.ps1"),
            BhScript = Path.Combine(DataDir, "no-such-bh.ps1"),
            ComfyOvUrl = "http://127.0.0.1:1",
            ComfyMainUrl = "http://127.0.0.1:1",
            OvmsUrl = "http://127.0.0.1:1",
            // 测试默认只测 OVMS 单端点；需要多平台的用例自行配置 VisionEndpoints / MlxVisionUrl
            MlxVisionUrl = "",
            TaskTimeoutMinutes = 30,
            VisionTimeoutMinutes = 10,
            RetentionDays = 30,
            MaxResults = 60
        };
        configure?.Invoke(Options);
        OptionsRef = Microsoft.Extensions.Options.Options.Create(Options);
    }

    public string DataDir { get; }
    public ComfyStudioOptions Options { get; }
    public IOptions<ComfyStudioOptions> OptionsRef { get; }
    public RecordingArtworkStore Artworks { get; } = new();
    public string UploadsDir => Path.Combine(DataDir, "uploads");
    public string ResultsDir => Path.Combine(DataDir, "results");

    /// <summary>用当前 Options 装配一个 ComfyStudioService（未启动 worker；需要跑任务时自行 StartAsync）。</summary>
    public ComfyStudioService CreateService()
    {
        var factory = new PlainHttpClientFactory();
        var comfy = new ComfyStudioComfyClient(factory, NullLogger<ComfyStudioComfyClient>.Instance, OptionsRef);
        var vision = new ComfyStudioVisionClient(factory, NullLogger<ComfyStudioVisionClient>.Instance, OptionsRef);
        var workflows = new ComfyStudioWorkflows(NullLogger<ComfyStudioWorkflows>.Instance, OptionsRef);
        var translator = new ComfyStudioPromptTranslator(factory,
            NullLogger<ComfyStudioPromptTranslator>.Instance, OptionsRef, aiConfig: null);
        var service = new ComfyStudioService(OptionsRef, NullLogger<ComfyStudioService>.Instance, comfy, vision, workflows, Artworks, translator);
        _disposables.Add(service);
        return service;
    }

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "services", "Baihua.Core")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }

    public static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value &&
               Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    /// <summary>1×1 透明 PNG。</summary>
    public static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    /// <summary>合法的 1×1 JPEG（仅文件头需要通过嗅探/落盘）。</summary>
    public static byte[] TinyJpeg() => [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9];

    /// <summary>GIF89a 文件头。</summary>
    public static byte[] TinyGif() => Encoding.ASCII.GetBytes("GIF89a").Concat(new byte[10]).ToArray();

    public static string TodayDir() => DateTime.Now.ToString("yyyy-MM-dd");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var d in _disposables)
        {
            try { d.Dispose(); } catch { }
        }
        try { Directory.Delete(DataDir, recursive: true); } catch { }
    }
}
