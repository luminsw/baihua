using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Baihua.Contracts.LocalModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Baihua.Core.Services;

/// <summary>
/// 本地推理服务（bh 托管）启停与状态探测，供 WebUI「本地模型」页使用。
///
/// - macOS Apple Silicon：mlx / mlx-vlm（LaunchAgent 手启，RunAtLoad=false），
///   调用 bh mlx^{start,stop} 与 bh mlx-vlm^{start,stop}；
/// - Windows：OVMS（:8000，bh 自动识别 wslc 容器 / Windows 服务 / 外部进程形态），
///   调用 bh ovms start|stop；
/// - Linux：OVMS（:8000，bh 管理 bh-openvino 容器），同样调用 bh ovms start|stop；
/// - 其它情况没有受管服务，返回空列表。
/// </summary>
public class LocalRuntimeService
{
    private readonly ILogger<LocalRuntimeService> _logger;
    private readonly IOptions<ComfyStudioOptions> _options;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, RuntimeJob> _jobs = new();

    // OVMS 期望模型清单缓存（$BAIHUA_HOME/models/config.container.json，5s TTL）；
    // 只用于就绪判定，读不到时退回「清单非空即为就绪」。
    private string[] _ovmsExpected = Array.Empty<string>();
    private DateTime _ovmsExpectedAt = DateTime.MinValue;

    private sealed class RuntimeJob
    {
        public bool Busy;
        public bool? Success;
        public string Message = "";
    }

    private sealed record RuntimeDef(
        string Id,
        string Label,
        string Description,
        string BhCommand,
        string PortEnv,
        int DefaultPort,
        string ModelFile,
        string VenvPython);

    public LocalRuntimeService(ILogger<LocalRuntimeService> logger, IOptions<ComfyStudioOptions> options)
    {
        _logger = logger;
        _options = options;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    }

    private static IEnumerable<RuntimeDef> Definitions()
    {
        if (OperatingSystem.IsMacOS())
        {
            yield return new RuntimeDef(
                "mlx",
                "文本推理 · MLX",
                "本机对话 / 编程模型（Qwen3 等），OpenAI 兼容 :8010；手启命令 bh mlx start",
                "mlx",
                "BAIHUA_MLX_PORT",
                8010,
                Path.Combine("mlx", "model"),
                Path.Combine("mlx", "venv", "bin", "python"));

            yield return new RuntimeDef(
                "mlx-vlm",
                "视觉理解 · MLX-VLM",
                "本机图像 / 视频理解与发票 OCR，OpenAI 兼容 :8011；手启命令 bh mlx-vlm start",
                "mlx-vlm",
                "BAIHUA_MLX_VL_PORT",
                8011,
                Path.Combine("mlx-vl", "model.id"),
                Path.Combine("mlx-vl", "venv", "bin", "python"));
        }
        else if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            yield return new RuntimeDef(
                "ovms",
                "本地推理 · OVMS",
                "本机 OpenVINO 模型服务（Intel GPU / CPU），OpenAI 兼容 :8000；启停命令 bh ovms start / stop",
                "ovms",
                "BAIHUA_OVMS_PORT",
                8000,
                "",
                "");
        }
    }

    private static RuntimeDef? FindDef(string id) =>
        Definitions().FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>把本地 AI provider 的 BaseUrl 对应回受管本地运行时 id（按端口；找不到返回 null）。</summary>
    public static string? ResolveRuntimeIdForBaseUrl(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri)) return null;
        foreach (var def in Definitions())
            if (PortOf(def) == uri.Port) return def.Id;
        return null;
    }

    private static bool Supports(RuntimeDef def) =>
        def.Id == "ovms"
            ? OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
            : OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    private static string HomeDir()
    {
        var home = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        if (!string.IsNullOrWhiteSpace(home)) return home;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".baihua");
    }

    private static int PortOf(RuntimeDef def)
    {
        var raw = Environment.GetEnvironmentVariable(def.PortEnv);
        return int.TryParse(raw, out var p) && p > 0 && p < 65536 ? p : def.DefaultPort;
    }

    private static bool IsInstalled(RuntimeDef def)
    {
        try
        {
            // OVMS 的具体形态（wslc 容器 / Windows 服务 / Linux podman 容器 / 外部进程）交给 bh ovms 识别；
            // 这里不凭目录判断，避免把合法形态误判为「未安装」而禁用启动按钮。
            if (def.Id == "ovms") return true;
            var venv = Path.Combine(HomeDir(), def.VenvPython);
            return File.Exists(venv);
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadModelFile(RuntimeDef def)
    {
        try
        {
            var path = Path.Combine(HomeDir(), def.ModelFile);
            if (!File.Exists(path)) return null;
            var model = File.ReadAllText(path).Trim();
            return string.IsNullOrWhiteSpace(model) ? null : model;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 探测服务是否「真的可用」：mlx-vlm 看 /health 的 model_ready；文本运行时（mlx / OVMS）
    /// 要求 /v1/models 里的模型清单非空，OVMS 还要求覆盖 config.container.json 注册的全部模型。
    /// 只看 HTTP 200 是不够的：OVMS 的 REST 端口先起来，模型再逐个注册（embedding 先、LLM 后），
    /// 那种状态下前端会显示「已就绪」并列出调不通的模型。
    /// </summary>
    private async Task<bool> ProbeAsync(RuntimeDef def)
    {
        var port = PortOf(def);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (def.Id == "mlx-vlm")
            {
                using var resp = await _http.GetAsync($"http://127.0.0.1:{port}/health", cts.Token);
                if (!resp.IsSuccessStatusCode) return false;
                var body = await resp.Content.ReadAsStringAsync(cts.Token);
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    return doc.RootElement.ValueKind == JsonValueKind.Object
                        && doc.RootElement.TryGetProperty("model_ready", out var ready)
                        && ready.ValueKind == JsonValueKind.True;
                }
                catch
                {
                    return false;
                }
            }
            using var models = await _http.GetAsync($"http://127.0.0.1:{port}/v1/models", cts.Token);
            if (!models.IsSuccessStatusCode) return false;
            var served = ParseModelIds(await models.Content.ReadAsStringAsync(cts.Token));
            if (served.Count == 0) return false;   // 端口通了但一个模型都没注册
            if (def.Id != "ovms") return true;     // mlx：有模型即就绪

            var expected = ExpectedOvmsModels();
            if (expected.Length == 0) return true; // 读不到注册清单时不额外加码
            return expected.All(served.Contains);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>从 /v1/models 响应里取模型 id 集合（解析失败返回空集）。</summary>
    private static HashSet<string> ParseModelIds(string body)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
                return ids;
            foreach (var e in data.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.Object
                    && e.TryGetProperty("id", out var id)
                    && id.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(id.GetString()))
                    ids.Add(id.GetString()!);
            }
        }
        catch
        {
            // 非 JSON / 结构不符：当作没有模型
        }
        return ids;
    }

    /// <summary>OVMS 注册的期望模型 id 清单（读 $BAIHUA_HOME/models/config.container.json，5s 缓存）。</summary>
    private string[] ExpectedOvmsModels()
    {
        if (DateTime.UtcNow - _ovmsExpectedAt < TimeSpan.FromSeconds(5)) return _ovmsExpected;
        try
        {
            var path = Path.Combine(HomeDir(), "models", "config.container.json");
            var ids = new List<string>();
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("model_config_list", out var list)
                    && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in list.EnumerateArray())
                    {
                        if (e.TryGetProperty("config", out var cfg)
                            && cfg.TryGetProperty("name", out var name)
                            && name.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(name.GetString()))
                            ids.Add(name.GetString()!);
                    }
                }
            }
            _ovmsExpected = ids.ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取 OVMS 注册清单失败，就绪判定退回「清单非空即就绪」");
            _ovmsExpected = Array.Empty<string>();
        }
        _ovmsExpectedAt = DateTime.UtcNow;
        return _ovmsExpected;
    }

    public async Task<List<LocalRuntimeStatusDto>> GetStatusAsync(CancellationToken ct = default)
    {
        var result = new List<LocalRuntimeStatusDto>();
        foreach (var def in Definitions())
        {
            var running = await ProbeAsync(def);
            _jobs.TryGetValue(def.Id, out var job);
            var busy = false;
            string? message = null;
            if (job != null)
            {
                lock (job)
                {
                    busy = job.Busy;
                    message = string.IsNullOrWhiteSpace(job.Message) ? null : job.Message;
                }
            }
            var port = PortOf(def);
            // 在跑且不在切换过程中：文案一律以实际探测为准，别留下上一次的失败残留
            // （典型：启动任务超时置了「启动失败」，但服务随后其实起来了）。
            if (running && !busy)
                message = $"{def.Label} 已就绪（:{port}）";
            result.Add(new LocalRuntimeStatusDto
            {
                Id = def.Id,
                Label = def.Label,
                Description = def.Description,
                Port = port,
                Supported = Supports(def),
                Installed = IsInstalled(def),
                Running = running,
                Busy = busy,
                Model = ReadModelFile(def),
                Endpoint = $"http://127.0.0.1:{port}/v1",
                Message = message
            });
        }
        return result;
    }

    /// <summary>启动服务：后台跑 bh xxx start（脚本本身会等就绪），这里最多等 2.5 秒抓早退错误后先返回，页面轮询状态。</summary>
    public async Task<LocalRuntimeActionDto> StartAsync(string id, CancellationToken ct = default)
    {
        var def = FindDef(id) ?? throw new ArgumentException($"未知本地推理服务: {id}");
        if (!Supports(def))
            return new LocalRuntimeActionDto { Ok = false, Message = "当前平台不支持该本地推理服务" };
        if (!IsInstalled(def))
            return new LocalRuntimeActionDto { Ok = false, Message = $"尚未安装（bh {def.BhCommand} install）" };
        if (await ProbeAsync(def))
            return new LocalRuntimeActionDto { Ok = true, Message = "已在运行" };

        var bh = BhCli.Resolve(_options.Value.BhScript);
        if (string.IsNullOrWhiteSpace(bh))
            return new LocalRuntimeActionDto { Ok = false, Message = "未找到 bh CLI，请检查百花安装（bh install / ~/.local/bin/bh）" };

        var job = _jobs.GetOrAdd(def.Id, _ => new RuntimeJob());
        lock (job)
        {
            if (job.Busy) return new LocalRuntimeActionDto { Ok = false, Message = "正在启动中，请稍候…" };
            job.Busy = true;
            job.Success = null;
            job.Message = $"正在启动 {def.Label}（:{PortOf(def)}）…";
        }

        _ = Task.Run(() => RunStartJobAsync(def, bh, job));
        try
        {
            await Task.Delay(2500, ct);
        }
        catch (OperationCanceledException)
        {
            // 请求已断开不影响后台启动任务
        }
        // 2.5s 内就失败的后台任务（如容器不存在、bh 命令直接退出）如实返回失败，
        // 不能把「启动失败」包装成 Ok=true 让调用方误以为已受理。
        lock (job)
        {
            if (!job.Busy && job.Success == false)
                return new LocalRuntimeActionDto { Ok = false, Message = job.Message };
            return new LocalRuntimeActionDto { Ok = true, Message = job.Message };
        }
    }

    private async Task RunStartJobAsync(RuntimeDef def, string bhPath, RuntimeJob job)
    {
        try
        {
            var (code, output) = await BhCli.RunAsync(bhPath, new[] { def.BhCommand, "start" }, TimeSpan.FromSeconds(180), CancellationToken.None);
            var running = await ProbeAsync(def);
            var tail = BhCli.LastLine(output, 400);
            lock (job)
            {
                if (code == 0 && running)
                {
                    job.Success = true;
                    job.Message = $"{def.Label} 已就绪（:{PortOf(def)}）";
                }
                else
                {
                    job.Success = false;
                    job.Message = $"{def.Label} 启动失败：{(string.IsNullOrWhiteSpace(tail) ? $"bh {def.BhCommand} start 退出码 {code}" : tail)}";
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "本地推理服务启动失败: {Id}", def.Id);
            lock (job)
            {
                job.Success = false;
                job.Message = $"{def.Label} 启动失败：{ex.Message}";
            }
        }
        finally
        {
            lock (job) job.Busy = false;
        }
    }

    /// <summary>停止服务：同步跑 bh xxx stop（很快），随后等端口真正关闭。</summary>
    public async Task<LocalRuntimeActionDto> StopAsync(string id, CancellationToken ct = default)
    {
        var def = FindDef(id) ?? throw new ArgumentException($"未知本地推理服务: {id}");
        if (!Supports(def))
            return new LocalRuntimeActionDto { Ok = false, Message = "当前平台不支持该本地推理服务" };

        if (_jobs.TryGetValue(def.Id, out var job) && job.Busy)
            return new LocalRuntimeActionDto { Ok = false, Message = "服务正在启动中，请稍候再停止" };

        if (!await ProbeAsync(def))
            return new LocalRuntimeActionDto { Ok = true, Message = "未在运行" };

        var bh = BhCli.Resolve(_options.Value.BhScript);
        if (string.IsNullOrWhiteSpace(bh))
            return new LocalRuntimeActionDto { Ok = false, Message = "未找到 bh CLI，请检查百花安装（bh install / ~/.local/bin/bh）" };

        var (code, output) = await BhCli.RunAsync(bhPath: bh, args: new[] { def.BhCommand, "stop" }, timeout: TimeSpan.FromSeconds(30), ct: ct);
        var stopped = false;
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(500, ct);
            if (!await ProbeAsync(def)) { stopped = true; break; }
        }

        var tail = BhCli.LastLine(output, 400);
        var message = stopped
            ? $"{def.Label} 已停止（:{PortOf(def)} 已释放）"
            : $"{def.Label} 停止失败：{(string.IsNullOrWhiteSpace(tail) ? $"bh {def.BhCommand} stop 退出码 {code}" : tail)}";

        if (_jobs.TryGetValue(def.Id, out var j))
        {
            lock (j)
            {
                j.Busy = false;
                j.Success = stopped;
                j.Message = message;
            }
        }
        return new LocalRuntimeActionDto { Ok = stopped, Message = message };
    }
}
