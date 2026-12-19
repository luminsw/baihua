using Baihua.Contracts.OpenWebUi;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Baihua.Core.Services;

/// <summary>
/// Open WebUI（AI 对话页，可选组件）的按需启停。
/// 实际生命周期由 <c>bh open-webui start|stop</c> 管理（macOS/Linux 容器运行时、Windows wslc）；
/// 页面只负责点按钮，首次启动会拉镜像，因此启动放在后台任务里并轮询状态。
/// </summary>
public class OpenWebUiRuntimeService
{
    public const int ServicePort = 8080;

    private readonly ILogger<OpenWebUiRuntimeService> _logger;
    private readonly IOptions<ComfyStudioOptions> _options;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly object _stateLock = new();
    private bool _busy;
    private string? _message;

    public OpenWebUiRuntimeService(ILogger<OpenWebUiRuntimeService> logger, IOptions<ComfyStudioOptions> options)
    {
        _logger = logger;
        _options = options;
    }

    private async Task<bool> ProbeAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var response = await _http.GetAsync(
                $"http://127.0.0.1:{ServicePort}/", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<OpenWebUiRuntimeStatusDto> GetStatusAsync(CancellationToken ct = default)
    {
        var running = await ProbeAsync(ct);
        bool busy;
        string? message;
        lock (_stateLock)
        {
            busy = _busy;
            message = _message;
        }
        return new OpenWebUiRuntimeStatusDto
        {
            Running = running,
            Busy = busy,
            Available = !string.IsNullOrWhiteSpace(BhCli.Resolve(_options.Value.BhScript)),
            Port = ServicePort,
            Message = string.IsNullOrWhiteSpace(message) ? null : message
        };
    }

    /// <summary>后台执行 bh open-webui start；最多等 2.5 秒抓早退后让页面轮询。</summary>
    public async Task<OpenWebUiRuntimeActionDto> StartAsync(CancellationToken ct = default)
    {
        if (await ProbeAsync(ct))
        {
            lock (_stateLock) _message = "已在运行（:8080）";
            return new OpenWebUiRuntimeActionDto { Ok = true, Message = "已在运行（:8080）" };
        }

        var bh = BhCli.Resolve(_options.Value.BhScript);
        if (string.IsNullOrWhiteSpace(bh))
        {
            const string noBh = "未找到 bh CLI，无法在此启停 Open WebUI";
            lock (_stateLock) _message = noBh;
            return new OpenWebUiRuntimeActionDto { Ok = false, Message = noBh };
        }

        lock (_stateLock)
        {
            if (_busy) return new OpenWebUiRuntimeActionDto { Ok = false, Message = "正在启停 Open WebUI，请稍候…" };
            _busy = true;
            _message = "正在启动 Open WebUI（首次会拉取镜像，可能需要几分钟）…";
        }

        _ = Task.Run(() => RunStartJobAsync(bh));
        try { await Task.Delay(2500, ct); }
        catch (OperationCanceledException) { /* 请求断开不影响后台启动 */ }

        string message;
        bool finished;
        lock (_stateLock)
        {
            message = _message ?? "正在启动 Open WebUI…";
            finished = !_busy;
        }
        // 首次安装缺运行时/镜像时 bh 可能在 2.5 秒内就结束：此时直接把失败交回页面，
        // 不要用一个 ok=true 包装一句“启动失败”。仍在后台跑时返回 ok=true 让页面继续轮询。
        if (finished && !await ProbeAsync(CancellationToken.None))
            return new OpenWebUiRuntimeActionDto { Ok = false, Message = message };
        return new OpenWebUiRuntimeActionDto { Ok = true, Message = message };
    }

    private async Task RunStartJobAsync(string bh)
    {
        try
        {
            var (code, output) = await BhCli.RunAsync(bh, new[] { "open-webui", "start" },
                TimeSpan.FromMinutes(20), CancellationToken.None);
            var tail = BhCli.LastLine(output, 400);
            var running = await ProbeAsync(CancellationToken.None);
            // bh 判就绪是看端口已监听；Open WebUI 还要几秒才稳定响应，首次 HTTP 探测可能被连接重置。
            // 输出明确是「就绪」时再等最多 60s，避免刚启动就被误判失败（实测停止再启动必现）。
            if (!running && code == 0 && output.Contains("就绪 http", StringComparison.Ordinal))
                running = await WaitForRunningAsync(TimeSpan.FromSeconds(60));
            lock (_stateLock)
            {
                _message = running
                    ? "Open WebUI 已就绪（:8080）"
                    : $"Open WebUI 启动失败：{(string.IsNullOrWhiteSpace(tail) ? $"bh open-webui start 退出码 {code}" : tail)}";
            }
            if (!running) _logger.LogWarning("Open WebUI 启动失败（退出码 {Code}）：{Tail}", code, tail);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Open WebUI 启动任务异常");
            lock (_stateLock) _message = $"Open WebUI 启动失败：{ex.Message}";
        }
        finally
        {
            lock (_stateLock) _busy = false;
        }
    }

    private async Task<bool> WaitForRunningAsync(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            if (await ProbeAsync(CancellationToken.None)) return true;
            if (DateTimeOffset.UtcNow >= deadline) return false;
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>同步执行 bh open-webui stop（通常很快），随后等端口真正关闭。</summary>
    public async Task<OpenWebUiRuntimeActionDto> StopAsync(CancellationToken ct = default)
    {
        lock (_stateLock)
        {
            if (_busy) return new OpenWebUiRuntimeActionDto { Ok = false, Message = "正在启停 Open WebUI，请稍候…" };
            _busy = true;
            _message = "正在停止 Open WebUI…";
        }

        try
        {
            if (!await ProbeAsync(ct))
            {
                lock (_stateLock) _message = "未在运行";
                return new OpenWebUiRuntimeActionDto { Ok = true, Message = "未在运行" };
            }

            var bh = BhCli.Resolve(_options.Value.BhScript);
            if (string.IsNullOrWhiteSpace(bh))
            {
                const string noBh = "未找到 bh CLI，无法停止 Open WebUI";
                lock (_stateLock) _message = noBh;
                return new OpenWebUiRuntimeActionDto { Ok = false, Message = noBh };
            }

            var (code, output) = await BhCli.RunAsync(bh, new[] { "open-webui", "stop" },
                TimeSpan.FromSeconds(60), ct);
            var stopped = false;
            for (var i = 0; i < 20; i++)
            {
                if (!await ProbeAsync(ct)) { stopped = true; break; }
                await Task.Delay(500, ct);
            }
            var tail = BhCli.LastLine(output, 400);
            var message = stopped
                ? "Open WebUI 已停止（:8080 已释放，聊天数据卷保留）"
                : $"Open WebUI 停止失败：{(string.IsNullOrWhiteSpace(tail) ? $"bh open-webui stop 退出码 {code}" : tail)}";
            lock (_stateLock) _message = message;
            return new OpenWebUiRuntimeActionDto { Ok = stopped, Message = message };
        }
        catch (OperationCanceledException)
        {
            const string message = "停止 Open WebUI 超时或被取消";
            lock (_stateLock) _message = message;
            return new OpenWebUiRuntimeActionDto { Ok = false, Message = message };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Open WebUI 停止失败");
            var message = $"Open WebUI 停止失败：{ex.Message}";
            lock (_stateLock) _message = message;
            return new OpenWebUiRuntimeActionDto { Ok = false, Message = message };
        }
        finally
        {
            lock (_stateLock) _busy = false;
        }
    }
}
