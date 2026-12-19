using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Baihua.Contracts.Ai;
using Baihua.Contracts.Draw;
using Baihua.Core.Modules;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Baihua.Core.Services;

/// <summary>ComfyUI 上游失联（进程崩溃/端口不通），用于把僵死任务及时判失败。</summary>
public sealed class ComfyUpstreamLostException : Exception
{
    public ComfyUpstreamLostException(string message) : base(message) { }
}

/// <summary>
/// 六模态生成工作台核心服务：任务队列、串行执行、服务探测与启停、结果落盘。
/// 参照 ComfyUI-OpenVINO/studio/server.py 的编排逻辑，用 .NET 原生组件重写。
/// </summary>
public sealed class ComfyStudioService : BackgroundService
{
    private readonly ComfyStudioOptions _options;
    private readonly ILogger<ComfyStudioService> _logger;
    private readonly ComfyStudioComfyClient _comfy;
    private readonly ComfyStudioVisionClient _vision;
    private readonly ComfyStudioPromptTranslator _translator;
    private readonly ComfyStudioWorkflows _workflows;
    private readonly IComfyArtworkStore _artworks;
    private readonly Channel<StudioTask> _queue = Channel.CreateUnbounded<StudioTask>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });

    // 无界 Channel 的 Reader.Count 不受支持（会抛 NotSupportedException），自行维护队列深度。
    private int _queueDepth;
    private readonly ConcurrentDictionary<string, StudioTask> _tasks = new();
    /// <summary>运行中任务的取消令牌（手工停止服务时用来中断对应任务）。</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _taskCancellations = new();
    private readonly List<StudioGalleryItemDto> _gallery = new();
    private readonly object _galleryLock = new();
    private readonly Dictionary<string, StudioPresetCapabilityDto> _presets = new();
    private readonly SemaphoreSlim _serviceLock = new(1, 1);
    private readonly string _dataDir;
    private readonly string _uploadsDir;
    private readonly string _resultsDir;
    private readonly string _manifestPath;
    private DateTimeOffset _statusCacheAt;
    private StudioStatusDto? _statusCache;

    public ComfyStudioService(
        IOptions<ComfyStudioOptions> options,
        ILogger<ComfyStudioService> logger,
        ComfyStudioComfyClient comfy,
        ComfyStudioVisionClient vision,
        ComfyStudioWorkflows workflows,
        IComfyArtworkStore artworks,
        ComfyStudioPromptTranslator translator)
    {
        _options = options.Value;
        _logger = logger;
        _comfy = comfy;
        _vision = vision;
        _translator = translator;
        _workflows = workflows;
        _artworks = artworks;

        _dataDir = ResolveDataDir(_options);
        _uploadsDir = Path.Combine(_dataDir, "uploads");
        _resultsDir = Path.Combine(_dataDir, "results");
        _manifestPath = Path.Combine(_dataDir, "manifest.json");
        Directory.CreateDirectory(_uploadsDir);
        Directory.CreateDirectory(_resultsDir);
        LoadPresets(Path.Combine(workflows.ResourceDirectory, "presets.json"));
        LoadManifest();
        // 启动时清理一次过期文件（RetentionDays=0 时不清理）
        CleanExpiredFiles();
    }

    public bool Enabled => _options.Enabled;

    /// <summary>画廊保留条数（配置项 MaxResults，收口在这里，避免历史清单与内存列表各写一个魔数）。</summary>
    private int GalleryLimit => Math.Clamp(_options.MaxResults, 1, 200);

    public IReadOnlyList<StudioCapabilityDto> Capabilities { get; } = new[]
    {
        new StudioCapabilityDto { Kind = "text2image", Label = "文生图", Service = "text2image", Hint = "用一句话描述画面。Qwen-Image 2.1 Turbo · OpenVINO，512–768 像素。", Result = "image", Icon = "image" },
        new StudioCapabilityDto { Kind = "edit", Label = "图生图", Service = "edit", Hint = "上传 1-3 张参考图并描述要改成什么。可选模型：qwen（原生中文、质量高，20GB 占内存大、约 16 分钟/张）或 flux（只认英文且自动英译，12GB 省资源、约 3 分钟/张）。", NeedsImage = true, MaxImages = 3, Result = "image", Icon = "pencil" },
        new StudioCapabilityDto { Kind = "t2v", Label = "文生视频", Service = "video", Hint = "描述主体与动作。固定 480×320、3 秒、16 fps。", Result = "video", Icon = "film" },
        new StudioCapabilityDto { Kind = "i2v", Label = "图生视频", Service = "video", Hint = "上传起始画面并描述运动。固定 480×320、3 秒。", NeedsImage = true, Result = "video", Icon = "camera" },
        new StudioCapabilityDto { Kind = "vision", Label = "图生文", Service = "vision", Hint = "上传图片后提问，Qwen3-VL 会描述画面内容。", NeedsImage = true, Result = "text", Icon = "eye" },
        new StudioCapabilityDto { Kind = "video2text", Label = "视频生文", Service = "vision", Hint = "按时间顺序上传 6 帧图片，让模型概括视频内容。", NeedsImage = true, MultiImage = 6, Result = "text", Icon = "play" }
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("ComfyStudio 工作台已在配置中禁用");
            return;
        }

        var reader = _queue.Reader;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var task = await reader.ReadAsync(stoppingToken);
                Interlocked.Decrement(ref _queueDepth);
                await RunTaskAsync(task, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ComfyStudio 任务队列异常退出");
        }
    }

    private async Task RunTaskAsync(StudioTask task, CancellationToken stoppingToken)
    {
        // 每个任务一个可单独取消的令牌：用户手工「停止」某个服务时，要能把正在用它的任务一起中断，
        // 否则任务会继续轮询/等待，状态面板还会因为"有任务在跑"而一直显示就绪（实机串台感就来自这里）。
        using var taskCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _taskCancellations[task.Id] = taskCts;
        var ct = taskCts.Token;

        var started = DateTimeOffset.UtcNow;
        task.Status = "running";
        task.Message = "正在准备模型与工作流…";
        task.BeginStep("service");
        try
        {
            // 按需启动：目标服务未就绪时自动拉起并等待（可在配置里关闭）
            var cap = Capabilities.First(c => c.Kind == task.Kind);
            task.Message = $"正在检查 {cap.Label} 服务…";
            var probeStarted = DateTimeOffset.UtcNow;
            var ready = await EnsureServiceReadyAsync(cap.Service, ct, message =>
            {
                task.Elapsed = (int)(DateTimeOffset.UtcNow - probeStarted).TotalSeconds;
                task.Message = message;
            });
            if (!ready)
            {
                // 被手工停止 / 停机取消时，EnsureServiceReadyAsync 会返回 false；
                // 这里必须先走取消分支，否则用户看到的是误导性的"服务未就绪"。
                ct.ThrowIfCancellationRequested();

                var port = cap.Service switch { "text2image" => 8188, "vision" => 8000, _ => 8189 };
                throw new InvalidOperationException(
                    $"{cap.Label} 服务未就绪（:{port}）。页面右上角可点「启动」，" +
                    "或检查 ComfyStudio:AutoStartServices / 启动脚本配置（自动启动最多等待 " +
                    $"{Math.Max(10, _options.AutoStartWaitSeconds)} 秒）。");
            }
            task.DoneStep("service", "服务已就绪");

            task.Message = "正在准备模型与工作流…";
            StudioResultDto result;
            if (task.Kind is "vision" or "video2text")
                result = await RunVisionAsync(task, ct);
            else
                result = await RunComfyAsync(task, ct);
            task.DoneStep("save");

            task.Status = "done";
            task.Message = "已完成";
            task.Result = result;
            task.Elapsed = (int)(DateTimeOffset.UtcNow - started).TotalSeconds;
            task.FinishAllSteps();
            AppendGallery(task);
            await SaveArtworkRecordAsync(task, started);
            _logger.LogInformation(
                "ComfyStudio 任务完成: {TaskId} {Kind} | 模型={Model} | ComfyPrompt={PromptId} | " +
                "耗时={Elapsed}s | 文件={FileCount}",
                task.Id, task.Kind, task.Model ?? "-", task.PromptId ?? "-",
                task.Elapsed, task.Result?.Files.Count ?? 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            task.Status = "error";
            task.Error = stoppingToken.IsCancellationRequested
                ? "服务停止，任务已取消"
                : "任务已中断：服务被手工停止（页面右上角的「停止」）";
            task.Message = "已取消";
            task.FailRunningStep("已取消");
        }
        catch (Exception ex)
        {
            var (message, code) = DescribeTaskError(ex);
            // 结构化字段一次打全：taskId/kind 之外还有模型、ComfyUI prompt_id、错误码、采样步数、
            // 参考图数量、提示词。旧版只记 taskId+kind+堆栈，日志里看不出当时在用哪个模型/参数。
            _logger.LogError(ex,
                "ComfyStudio 任务失败: {TaskId} {Kind} | 模型={Model} | promptId={PromptId} | " +
                "错误码={ErrorCode} | 采样={Step}/{Total} | 耗时={Elapsed}s | 图片数={ImageCount} | " +
                "提示词={Prompt} | 用户提示={UserMessage}",
                task.Id, task.Kind, task.Model ?? "-", task.PromptId ?? "-", code ?? "-",
                task.ProgressStep?.ToString() ?? "-", task.ProgressTotal?.ToString() ?? "-",
                task.Elapsed, task.ImageIds.Count, Truncate(task.Request.Prompt, 200), message);
            task.Status = "error";
            task.Error = message;
            task.ErrorCode = code;
            task.Message = "失败";
            task.Elapsed = (int)(DateTimeOffset.UtcNow - started).TotalSeconds;
            task.FailRunningStep(code ?? "error");
        }
        finally
        {
            _taskCancellations.TryRemove(task.Id, out _);
        }
    }

    private async Task<StudioResultDto> RunComfyAsync(StudioTask task, CancellationToken ct)
    {
        // 端点漂移防护：工作流与端点由 ComfyStudioWorkflows.EndpointFor 统一决定，
        // 这里不再自己写 kind→地址 的映射（两处各写一份迟早对不上）。
        var configured = ComfyStudioWorkflows.EndpointFor(task.Kind) == ComfyStudioWorkflows.OvEndpoint
            ? _options.ComfyOvUrl
            : _options.ComfyMainUrl;
        var baseUrl = await _comfy.ResolveAsync(configured, ct);
        task.BeginStep("prompt");

        // 图生图模型可按任务选择：qwen（原生中文，无需英译）/ flux（T5 只认英文，必须英译）。
        // FLUX 路径无论全局开关如何都强制英译——否则中文提示词等于"无指令"，会原图直出（2026-12-01 实机确认）。
        // Qwen 路径默认不英译，除非显式打开 PromptTranslateEnabled 兼容旧配置。
        var useFlux = task.Kind == "edit" && ComfyStudioWorkflows.IsFluxModel(task.Request.Model);
        var needTranslate = task.Kind == "edit" && (useFlux || _options.PromptTranslateEnabled);
        var prompt = task.Request.Prompt;

        // 文生图短提示词自动补画质后缀（默认开，可显式关掉）。实测短句直提容易退化成
        // "有景无人"的普通照片，补足主体/光影/细节描述后语义与画质都明显改善。
        if (task.Kind == "text2image" && task.Request.EnhancePrompt != false)
        {
            var enhanced = ComfyStudioWorkflows.EnhanceText2ImagePrompt(prompt);
            if (!string.Equals(enhanced, prompt, StringComparison.Ordinal))
            {
                prompt = enhanced;
                _logger.LogInformation("ComfyStudio 文生图提示词已画质增强: {Original} → {Enhanced}",
                    task.Request.Prompt, prompt);
            }
        }

        if (needTranslate && ContainsCjk(prompt))
        {
            task.Message = "提示词含中文，正在翻译成英文（图生图模型只懂英文指令）…";
            try
            {
                var translated = await _translator.TranslateAsync(prompt, ct);
                if (!string.IsNullOrWhiteSpace(translated))
                {
                    prompt = translated;
                    task.TranslatedPrompt = translated;
                    _logger.LogInformation("ComfyStudio 提示词已英译（{Kind}）：{Original} → {Translated}",
                        task.Kind, task.Request.Prompt, translated);
                }
                else
                {
                    _logger.LogWarning("ComfyStudio 提示词英译返回为空，改用原文提交（图生图可能忽略中文）");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ComfyStudio 提示词翻译失败，改用原文提交");
            }
        }
        // 记录实际提交的提示词，任务详情里展示给用户（增强/翻译后与原文不同时尤其有用）
        task.EffectivePrompt = prompt;
        task.DoneStep("prompt", needTranslate && !string.IsNullOrEmpty(task.TranslatedPrompt)
            ? "已英译" : !string.Equals(prompt, task.Request.Prompt, StringComparison.Ordinal)
                ? "已画质增强" : "提示词已就绪");

        // 图生图支持多参考图：把上传的图片全部送到 ComfyUI（i2v 等仍然只有 1 张，Submit 已限制）
        task.BeginStep("upload");
        var imageNames = new List<string>();
        foreach (var id in task.ImageIds)
        {
            var imageFile = FindUpload(id)
                ?? throw new FileNotFoundException("上传图片已失效", id);
            task.Message = task.ImageIds.Count > 1
                ? $"正在上传参考图（{imageNames.Count + 1}/{task.ImageIds.Count}）…"
                : "正在上传图片…";
            var bytes = await File.ReadAllBytesAsync(imageFile.FullName, ct);
            imageNames.Add(await _comfy.UploadImageAsync(baseUrl, bytes, imageFile.Name, ct));
        }
        task.DoneStep("upload", imageNames.Count > 0 ? $"{imageNames.Count} 张参考图" : "无参考图");

        var p = new StudioGenerateParams(
            prompt, task.Request.Negative, task.Request.Size, task.Request.Seconds,
            task.Request.Guidance, task.Request.Steps, task.Request.Seed, imageNames, task.Request.Model);
        var (workflow, _) = _workflows.Build(task.Kind, p);

        // 进度监听必须在提交前建立：ComfyUI 用 client_id 把 progress 事件定向推给该 WebSocket 会话。
        // 连不上就降级为无进度（轮询照常工作），不让可选的展示能力拖垮生成。
        await using var progress = await ComfyProgressListener.ConnectAsync(baseUrl, _logger, ct: ct);
        task.BeginStep("submit");
        var promptId = await _comfy.SubmitAsync(baseUrl, workflow, ct, progress?.ClientId);
        task.PromptId = promptId;
        task.DoneStep("submit", $"prompt {promptId[..Math.Min(8, promptId.Length)]}");
        task.Message = $"已提交到 ComfyUI（{promptId[..Math.Min(8, promptId.Length)]}），等待生成…";

        var started = DateTimeOffset.UtcNow;
        task.BeginStep("sample");
        var polled = await AwaitComfyResultAsync(
            token => _comfy.PollAsync(baseUrl, promptId, token),
            TimeSpan.FromMinutes(Math.Max(0.01, _options.TaskTimeoutMinutes)),
            TimeSpan.FromSeconds(3),
            elapsed =>
            {
                task.Elapsed = elapsed;
                task.Message = "生成中…"; // 秒数由页面本地计时展示，避免与右侧 elapsed 重复
                ApplyProgress(task, progress?.Current, promptId);
            },
            ct,
            token => _comfy.ProbeAsync(baseUrl, token)); // 上游崩溃看门狗：连续 3 次探活失败就判失败
        ApplyProgress(task, progress?.Current, promptId); // 收尾时取最后一次快照（可能刚好在两次轮询之间完成）

        if (polled.IsError)
            throw new InvalidOperationException("生成失败: " + polled.Error);

        if (polled.Files.Count == 0)
            throw new InvalidOperationException("生成完成但未找到输出文件");

        task.DoneStep("sample", task.ProgressLabel.Length > 0 ? task.ProgressLabel : "采样完成");
        task.BeginStep("save");
        var files = new List<StudioResultFileDto>();
        var dayDir = DayDirectory(_resultsDir);
        task.ResultDay = Path.GetFileName(dayDir);
        foreach (var file in polled.Files)
        {
            var bytes = await _comfy.GetFileAsync(baseUrl, file, ct);
            var ext = Path.GetExtension(file.Filename);
            if (string.IsNullOrWhiteSpace(ext)) ext = task.ResultType == "video" ? ".mp4" : ".png";
            var name = $"{Guid.NewGuid():N}{ext}";
            await File.WriteAllBytesAsync(Path.Combine(dayDir, name), bytes, ct);
            files.Add(new StudioResultFileDto
            {
                Name = name,
                Type = task.ResultType,
                // URL 带日期段，对应 results/yyyy-MM-dd/{name} 物理布局
                Url = $"/api/studio/results/{Path.GetFileName(dayDir)}/{name}",
                Source = file.Filename
            });
        }
        // 生成完成后顺带清理过期文件（按 RetentionDays）
        CleanExpiredFiles();

        return new StudioResultDto
        {
            Type = task.ResultType,
            Files = files,
            Url = files.FirstOrDefault()?.Url,
            Elapsed = (int)(DateTimeOffset.UtcNow - started).TotalSeconds
        };
    }

    /// <summary>
    /// 轮询 ComfyUI 直到完成/报错，超时统一抛 <see cref="TimeoutException"/>。
    ///
    /// 单独抽出来是为了让"超时"这条路径可测且错误文案正确：原实现把超时令牌直接传给
    /// HttpClient/延时，超时后抛的是 <see cref="OperationCanceledException"/>，最终
    /// 用户看到的是 "The operation was canceled."（而不是"生成超时"），末尾那句
    /// TimeoutException 实际上永远走不到（循环条件先退出了）。
    ///
    /// 可选的 isAlive 是上游存活性探测：ComfyUI 进程崩溃时 /history 会一直连接拒绝，若只靠 poll
    /// 会永远卡在"生成中"（2026-12-01 任务 ba253374f8de 卡在 1/20 十几分钟即此因）。连续失败
    /// 达到 deadCheckLimit 即抛 <see cref="ComfyUpstreamLostException"/>，让任务及时失败而不是假装在跑。
    /// </summary>
    internal static async Task<StudioComfyResult> AwaitComfyResultAsync(
        Func<CancellationToken, Task<StudioComfyResult?>> poll,
        TimeSpan timeout,
        TimeSpan interval,
        Action<int>? onWaiting,
        CancellationToken ct,
        Func<CancellationToken, Task<bool>>? isAlive = null,
        TimeSpan? aliveCheckInterval = null,
        int deadCheckLimit = 3)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var started = DateTimeOffset.UtcNow;
        var lastAliveCheck = started;
        var deadChecks = 0;
        try
        {
            while (!timeoutCts.IsCancellationRequested)
            {
                var polled = await poll(timeoutCts.Token);
                if (polled != null) return polled;

                onWaiting?.Invoke((int)(DateTimeOffset.UtcNow - started).TotalSeconds);

                // 默认每 30 秒探一次上游存活；连续 3 次（约 90 秒）连不上就判崩溃。
                // 探活失败与"推理忙导致 /history 超时"分开：这里只把明确连不上的情况算数。
                var checkEvery = aliveCheckInterval ?? TimeSpan.FromSeconds(30);
                if (isAlive != null && DateTimeOffset.UtcNow - lastAliveCheck >= checkEvery)
                {
                    lastAliveCheck = DateTimeOffset.UtcNow;
                    deadChecks = await isAlive(timeoutCts.Token) ? 0 : deadChecks + 1;
                    if (deadChecks >= deadCheckLimit)
                        throw new ComfyUpstreamLostException(
                            "ComfyUI 服务无响应（进程可能已崩溃），生成已中断。请检查 :8189 服务并重新提交任务。");
                }

                await Task.Delay(interval, timeoutCts.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 外部未取消 ⇒ 是超时令牌到期：翻译成明确的超时错误
            throw new TimeoutException(DescribeTimeout(timeout));
        }

        throw new TimeoutException(DescribeTimeout(timeout));
    }

    /// <summary>
    /// 把 ComfyUI 的实时进度快照写进任务对象，供 API / WebUI / MCP 读取。
    /// 只接受本任务的 prompt_id（WebSocket 可能收到其他会话的残留事件）；数值单调不回退，
    /// 避免多节点采样（如先去噪再 VAE）时进度条往回跳。
    /// </summary>
    internal static void ApplyProgress(StudioTask task, ComfyProgressSnapshot? snapshot, string promptId)
    {
        if (snapshot == null) return;
        if (!string.IsNullOrEmpty(snapshot.PromptId) &&
            !string.Equals(snapshot.PromptId, promptId, StringComparison.Ordinal)) return;

        if (snapshot.Max <= 0) return;
        var step = Math.Clamp(snapshot.Step, 0, snapshot.Max);
        if (step < task.ProgressStep.GetValueOrDefault()) return; // 单调不回退

        task.Progress = step * 100 / snapshot.Max;
        task.ProgressStep = step;
        task.ProgressTotal = snapshot.Max;
        task.ProgressLabel = $"采样 {step}/{snapshot.Max} 步";
        // 步骤清单与进度条共用同一份快照，避免两处显示互相矛盾
        var sampling = task.Steps.FirstOrDefault(s => s.Key == "sample");
        if (sampling != null) sampling.Detail = task.ProgressLabel;
    }

    /// <summary>提示词里是否含中文（含常见中文字符区间，够用即可）。</summary>
    internal static bool ContainsCjk(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var ch in text)
        {
            if (ch is >= '\u4e00' and <= '\u9fff' or >= '\u3400' and <= '\u4dbf' or >= '\uf900' and <= '\ufaff')
                return true;
        }
        return false;
    }

    private static string DescribeTimeout(TimeSpan timeout) => timeout.TotalMinutes >= 1
        ? $"生成超时（等待 {timeout.TotalMinutes:0.#} 分钟未完成）"
        : $"生成超时（等待 {timeout.TotalSeconds:0.#} 秒未完成）";

    /// <summary>
    /// 把底层错误翻译成用户能照着处理的提示，并给出机器可读的错误类别
    /// （<c>oom</c> / <c>timeout</c>），供 WebUI / MCP 客户端决定要不要提示"停掉某个服务"。
    ///
    /// GPU OOM 是本机最常见的失败（OVMS + 两个 ComfyUI 同开时显存不够），而 ComfyUI 原始报错
    /// 是一大段 JSON，直接丢给用户看不懂、也不知道下一步该做什么（2026-11-30 实机 edit 任务 OOM）。
    /// </summary>
    internal static (string Message, string? Code) DescribeTaskError(Exception ex)
    {
        var raw = (ex.Message ?? string.Empty).Trim();
        if (raw.Length == 0) raw = ex.GetType().Name;

        if (IsOutOfMemory(raw))
        {
            return ("显存不足（GPU OOM）：显卡当前被其他服务占满，生成无法继续。" +
                    "可以：① 停止暂时不用的服务（例如另一个 ComfyUI 实例 :8188 / 视觉服务 OVMS :8000）；" +
                    "② 把尺寸/步数调小后重试。" +
                    "原始错误：" + Truncate(raw, 300), "oom");
        }

        if (ex is TimeoutException)
            return (Truncate(raw, 600), "timeout");

        if (ex is ComfyUpstreamLostException)
            return (Truncate(raw, 600), "upstream_lost");

        // ComfyUI 的 LoadImage 解码失败（损坏图片 / 不支持的格式，例如某些 HEIC、CMYK JPEG）
        if (raw.Contains("LoadImage", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("avcodec_receive_frame", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("image file is truncated", StringComparison.OrdinalIgnoreCase))
        {
            return ("上传的图片无法解码（文件可能损坏或格式不受支持）。" +
                    "请换成常见的 JPG/PNG 后重试。原始错误：" + Truncate(raw, 300), "bad_image");
        }

        return (Truncate(raw, 600), null);
    }

    internal static bool IsOutOfMemory(string? message) =>
        message != null &&
        (message.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("allocation failed", StringComparison.OrdinalIgnoreCase) ||
         message.Contains("outofmemory", StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…（完整内容见服务日志）";

    private async Task<StudioResultDto> RunVisionAsync(StudioTask task, CancellationToken ct)
    {
        task.BeginStep("upload");
        var images = new List<byte[]>();
        foreach (var id in task.ImageIds)
        {
            var imageFile = FindUpload(id) ?? throw new FileNotFoundException("上传图片已失效", id);
            images.Add(await File.ReadAllBytesAsync(imageFile.FullName, ct));
        }
        task.DoneStep("upload", $"{images.Count} 张图片");
        task.Message = "正在调用视觉模型…";
        task.BeginStep("infer");

        var started = DateTimeOffset.UtcNow;
        var visionTimeout = TimeSpan.FromMinutes(Math.Max(0.01, _options.VisionTimeoutMinutes));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(visionTimeout);
        string text;
        try
        {
            text = await _vision.DescribeAsync(task.Request.Prompt, images, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(DescribeTimeout(visionTimeout));
        }

        task.DoneStep("infer");
        task.BeginStep("save");
        // 视觉理解也是几十秒级任务：同样要把耗时回填，否则页面上一直显示 0 秒（历史里也是 0）
        var elapsed = (int)(DateTimeOffset.UtcNow - started).TotalSeconds;
        task.Elapsed = elapsed;
        return new StudioResultDto { Type = "text", Text = text, Elapsed = elapsed };
    }

    /// <summary>
    /// 工作台状态。默认用 2 秒缓存（页面轮询不必每次都打三个后端）；
    /// <paramref name="force"/> = true 时跳过缓存——用户手动点「刷新」必须是权威结果，
    /// 否则刚启动的服务会因缓存继续显示"未启动"，看起来像刷新没生效。
    /// </summary>
    public async Task<StudioStatusDto> GetStatusAsync(bool force = false, CancellationToken ct = default)
    {
        if (!force && _statusCache != null && DateTimeOffset.UtcNow - _statusCacheAt < TimeSpan.FromSeconds(2))
            return _statusCache;

        var ovTask = _comfy.ProbeAsync(_options.ComfyOvUrl, ct);
        var mainTask = _comfy.ProbeAsync(_options.ComfyMainUrl, ct);
        var visionTask = _vision.ProbeAsync(ct);
        await Task.WhenAll(ovTask, mainTask, visionTask);

        var runningTask = _tasks.Values.FirstOrDefault(t => t.Status == "running");
        var primaryVision = TryResolvePrimaryVisionEndpoint();
        var status = new StudioStatusDto
        {
            Queue = Volatile.Read(ref _queueDepth),
            Running = runningTask?.ToDto(),
            Capabilities = Capabilities.ToList()
        };
        status.Services["text2image"] = new StudioServiceStatusDto { Key = "text2image", Label = "文生图", Port = 8188, Ready = await ovTask, Group = "comfy-ov" };
        status.Services["edit"] = new StudioServiceStatusDto { Key = "edit", Label = "图生图", Port = 8189, Ready = await mainTask, Group = "comfy-main" };
        status.Services["video"] = new StudioServiceStatusDto { Key = "video", Label = "视频生成", Port = 8189, Ready = await mainTask, Group = "comfy-main" };
        status.Services["vision"] = new StudioServiceStatusDto
        {
            Key = "vision",
            Label = "视觉理解",
            Port = primaryVision?.TryGetPort() ?? 0,
            Ready = await visionTask,
            Group = primaryVision?.Id ?? "ovms"
        };
        MarkRunningServiceReady(status, runningTask);

        _statusCache = status;
        _statusCacheAt = DateTimeOffset.UtcNow;
        return status;
    }

    /// <summary>
    /// 正在跑任务的服务一定是活的：ComfyUI 推理时会阻塞事件循环，/system_stats 探测会超时，
    /// 仅凭探测会把"正在生成"误报成"未启动"，页面上还会给出"启动"按钮
    /// （点了会再拉起一个 ComfyUI 实例，和正在跑的任务抢显存）。这里按运行中任务补齐同组服务状态。
    /// </summary>
    private void MarkRunningServiceReady(StudioStatusDto status, StudioTask? runningTask)
    {
        if (runningTask == null) return;
        var cap = Capabilities.FirstOrDefault(c => c.Kind == runningTask.Kind);
        if (cap == null || !status.Services.TryGetValue(cap.Service, out var running)) return;

        foreach (var svc in status.Services.Values)
        {
            if (string.Equals(svc.Group, running.Group, StringComparison.Ordinal))
                svc.Ready = true;
        }
    }

    public StudioSubmitDto Submit(StudioGenerateRequest request)
    {
        // 工作台被禁用时 worker 不会启动：若照常接收，任务会永远停在"排队中"（页面/调用方无从得知）。
        if (!_options.Enabled)
            throw new InvalidOperationException("生成工作台已在配置中禁用（ComfyStudio:Enabled=false），无法提交任务");

        var cap = Capabilities.FirstOrDefault(c => c.Kind == request.Kind);
        if (cap == null) throw new ArgumentException($"未知能力: {request.Kind}");
        if (cap.Kind is not ("vision" or "video2text") && string.IsNullOrWhiteSpace(request.Prompt))
            throw new ArgumentException("请填写提示词");

        // 图片张数：固定张数（MultiImage，如视频生文 6 帧）> 可选多图上限（MaxImages，如图生图 1..3）> NeedsImage 的 1 张
        var minImages = cap.NeedsImage ? 1 : 0;
        var maxImages = cap.MultiImage > 0
            ? cap.MultiImage
            : cap.MaxImages > 0 ? cap.MaxImages : minImages;

        if (minImages > 0 && request.Images.Count == 0)
            throw new ArgumentException("请先上传图片");
        if (request.Images.Count > maxImages)
            throw new ArgumentException($"最多上传 {maxImages} 张图片");
        if (cap.MultiImage > 0 && request.Images.Count != cap.MultiImage)
            throw new ArgumentException($"请上传 {cap.MultiImage} 张图片");

        var task = new StudioTask
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Kind = cap.Kind,
            Request = request,
            ImageIds = request.Images.ToList(),
            ResultType = cap.Result,
            Model = cap.Kind == "edit"
                ? (ComfyStudioWorkflows.IsFluxModel(request.Model) ? "flux" : "qwen")
                : null,
            Status = "queued",
            Message = "排队中",
            CreatedAt = DateTimeOffset.UtcNow
        };
        task.Steps.AddRange(StudioTask.BuildSteps(cap.Kind, task.ImageIds.Count));

        _logger.LogInformation(
            "ComfyStudio 任务接收: {TaskId} {Kind} | 模型={Model} | 图片数={ImageCount} | " +
            "提示词={Prompt}",
            task.Id, task.Kind, task.Model ?? "-", task.ImageIds.Count,
            Truncate(task.Request.Prompt, 200));

        if (_tasks.Count > 200)
        {
            foreach (var old in _tasks.OrderBy(x => x.Value.CreatedAt).Take(_tasks.Count - 200).Select(x => x.Key))
                _tasks.TryRemove(old, out _);
        }
        _tasks[task.Id] = task;
        // 先增计数再入队，避免 worker 抢先取走任务导致计数为负。
        var position = Interlocked.Increment(ref _queueDepth);
        _queue.Writer.TryWrite(task);
        return new StudioSubmitDto { TaskId = task.Id, Position = position };
    }

    public StudioTaskDto? GetTask(string id) => _tasks.TryGetValue(id, out var task) ? task.ToDto() : null;

    public StudioUploadDto SaveUpload(string name, string dataUrl)
    {
        var match = Regex.Match(dataUrl, @"^data:(image/[\w.+-]+);base64,(.+)$", RegexOptions.Singleline);
        if (!match.Success) throw new ArgumentException("图片格式无效");
        var mime = match.Groups[1].Value;
        var raw = Convert.FromBase64String(match.Groups[2].Value);
        if (raw.Length > 25 * 1024 * 1024) throw new ArgumentException("图片超过 25 MB");
        var ext = StudioMedia.ExtensionFromMime(mime);
        var id = $"{Guid.NewGuid():N}{ext}";
        var dayDir = DayDirectory(_uploadsDir);
        File.WriteAllBytes(Path.Combine(dayDir, id), raw);
        return new StudioUploadDto { Id = id, Url = $"/api/studio/uploads/{Path.GetFileName(dayDir)}/{id}", Size = raw.Length };
    }

    public FileInfo? GetUploadFile(string id) => SafeFile(_uploadsDir, id);
    public FileInfo? GetResultFile(string id) => SafeFile(_resultsDir, id);

    /// <summary>把提示词翻成英文（图生图只认英文；供自动翻译与页面「英译」按钮复用）。失败返回 null。</summary>
    public Task<string?> TranslatePromptAsync(string prompt, CancellationToken ct = default)
        => _translator.TranslateAsync(prompt, ct);
    /// <summary>
    /// 删除一个上传图片（页面把缩略图移除时调用，避免"选了又删"留下垃圾文件）。
    /// 已被任务引用的不删（排队/运行中的任务还要读它），返回 false。
    /// </summary>
    public bool DeleteUpload(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (_tasks.Values.Any(t => t.ImageIds.Contains(id, StringComparer.Ordinal))) return false;

        var file = SafeFile(_uploadsDir, id);
        if (file == null) return false;

        try
        {
            file.Delete();
            CleanExpiredFiles(); // 顺带清掉被删空的日期目录
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除上传图片失败: {Id}", id);
            return false;
        }
    }

    /// <summary>生成结果根目录（绝对路径）。</summary>
    public string ResultsDirectory => _resultsDir;

    /// <summary>
    /// 把请求里的相对路径解析为 results 目录下的真实文件夹：空 = 根目录，"yyyy-MM-dd" = 当天子目录。
    /// 只允许这两种形态（拒绝穿越/任意路径），不存在返回 null。
    /// </summary>
    public string? ResolveResultsFolder(string? relative = null)
    {
        if (!Directory.Exists(_resultsDir)) return null;

        var clean = (relative ?? string.Empty).Replace('\\', '/').Trim().Trim('/');
        if (clean.Length == 0) return _resultsDir;

        if (!Regex.IsMatch(clean, @"^\d{4}-\d{2}-\d{2}$")) return null;
        var dir = Path.Combine(_resultsDir, clean);
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>在宿主机文件管理器里打开目录（Windows: explorer，Linux: xdg-open）。</summary>
    public static bool OpenInFileManager(string path)
    {
        try
        {
            var psi = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }
                : new ProcessStartInfo("xdg-open", $"\"{path}\"") { UseShellExecute = true };
            using var proc = Process.Start(psi);
            return proc != null;
        }
        catch (Exception ex)
        {
            // 服务端可能没有图形界面（容器/服务态），失败时由调用方提示路径
            Console.Error.WriteLine($"打开文件夹失败({path}): {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 在根目录或 yyyy-MM-dd 子目录里查找文件。兼容新布局（日期子目录）与旧布局（扁平）。
    /// 严格校验 name 为纯文件名，拒绝路径穿越。
    /// </summary>
    private static FileInfo? SafeFile(string dir, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        // 支持 "yyyy-MM-dd/{name}"（日期子目录）或纯文件名（旧扁平布局）
        var parts = name.Split('/');
        if (parts.Length == 2)
        {
            if (!Regex.IsMatch(parts[0], @"^\d{4}-\d{2}-\d{2}$")) return null;
            if (parts[1].Contains('\\') || parts[1].Contains("..")) return null;
            var dated = Path.Combine(dir, parts[0], parts[1]);
            return File.Exists(dated) ? new FileInfo(dated) : null;
        }
        if (parts.Length != 1 || name.Contains('\\') || name.Contains("..")) return null;
        var flat = Path.Combine(dir, name);
        if (File.Exists(flat)) return new FileInfo(flat);
        // 任务里的 ImageIds 是裸文件名（上传时写入日期子目录），逐日期目录回查
        foreach (var day in Directory.EnumerateDirectories(dir))
        {
            if (!Regex.IsMatch(Path.GetFileName(day), @"^\d{4}-\d{2}-\d{2}$")) continue;
            var candidate = Path.Combine(day, name);
            if (File.Exists(candidate)) return new FileInfo(candidate);
        }
        return null;
    }

    /// <summary>按 id 查上传图片（支持日期子目录），供任务执行时读取输入图。</summary>
    private FileInfo? FindUpload(string id) => SafeFile(_uploadsDir, id);

    public IReadOnlyDictionary<string, StudioPresetCapabilityDto> GetPresets() => _presets;

    public List<StudioGalleryItemDto> GetGallery()
    {
        lock (_galleryLock) return _gallery.ToList();
    }

    /// <summary>
    /// 删除一条工作台历史：从清单移除并删掉它落盘的结果文件（不删上传的原图，可能还被其它记录引用）。
    /// 返回是否真的删到了记录。
    /// </summary>
    public bool DeleteGalleryItem(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;

        StudioGalleryItemDto? removed;
        lock (_galleryLock)
        {
            removed = _gallery.FirstOrDefault(g => string.Equals(g.Id, id, StringComparison.Ordinal));
            if (removed == null) return false;
            _gallery.Remove(removed);
        }

        foreach (var file in removed.Result?.Files ?? new List<StudioResultFileDto>())
        {
            var relative = RelativeResultPath(file);
            if (relative == null) continue;
            var info = GetResultFile(relative);
            if (info == null) continue;
            try { info.Delete(); }
            catch (Exception ex) { _logger.LogWarning(ex, "删除工作台结果文件失败: {File}", info.FullName); }
        }

        // 顺带清理被删空的日期目录
        CleanExpiredFiles();
        SaveManifest();
        _logger.LogInformation("已删除工作台历史: {Id}（{Kind}）", removed.Id, removed.Kind);
        return true;
    }

    /// <summary>从结果 URL（/api/studio/results/yyyy-MM-dd/name）取出可交给 SafeFile 的相对路径。</summary>
    private static string? RelativeResultPath(StudioResultFileDto file)
    {
        const string prefix = "/api/studio/results/";
        return file.Url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? file.Url[prefix.Length..]
            : null;
    }

    /// <summary>服务名是否合法。</summary>
    private static bool IsValidService(string name) => name is "text2image" or "edit" or "video" or "vision";

    /// <summary>统一就绪探测：按服务名探测对应后端（不读缓存，用于启停判定）。</summary>
    private async Task<bool> ProbeServiceAsync(string name, CancellationToken ct)
    {
        switch (name)
        {
            case "text2image":
                return await _comfy.ProbeAsync(_options.ComfyOvUrl, ct);
            case "edit":
            case "video":
                return await _comfy.ProbeAsync(_options.ComfyMainUrl, ct);
            case "vision":
                // 启停针对主端点（优先级最高），避免回退端点还活着导致「已停止」永远等不到
                return await _vision.ProbeEndpointAsync(RequirePrimaryVisionEndpoint(), ct);
            default:
                return false;
        }
    }

    private VisionEndpoint RequirePrimaryVisionEndpoint()
    {
        var endpoints = VisionEndpointResolver.Resolve(_options);
        if (endpoints.Count == 0)
            throw new InvalidOperationException("未配置可用的视觉端点");
        return endpoints[0];
    }

    /// <summary>
    /// 返回后端可托管启停的主视觉端点；非本机或 Runtime 为 external/留空/未知值时返回 null，
    /// 这类外部管理端点后端只探测与调用，不拉起或停止其进程。
    /// </summary>
    private VisionEndpoint? ManagedVisionEndpoint()
    {
        var ep = TryResolvePrimaryVisionEndpoint();
        if (ep is null) return null;
        return ep.IsLocal && VisionEndpointResolver.IsManagedRuntime(ep.Runtime) ? ep : null;
    }

    private VisionEndpoint? TryResolvePrimaryVisionEndpoint()
    {
        try
        {
            return VisionEndpointResolver.Resolve(_options).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static string[] VisionRuntimeArgs(VisionEndpoint endpoint, string action)
    {
        var verb = action == "start" ? "启动" : "停止";
        if (!endpoint.IsLocal)
            throw new InvalidOperationException(
                $"视觉端点 {endpoint.Target} 不是本机地址，无法自动{verb}；请手工管理该服务");
        if (!VisionEndpointResolver.IsManagedRuntime(endpoint.Runtime))
            throw new InvalidOperationException(
                $"视觉端点 {endpoint.Target} 由外部进程管理（Runtime=external 或留空），后端不自动{verb}；请手工管理对应服务");
        var command = endpoint.Runtime switch
        {
            VisionEndpointResolver.RuntimeMlxVlm => "mlx-vlm",
            VisionEndpointResolver.RuntimeOvms => "ovms",
            _ => throw new InvalidOperationException(
                $"视觉端点 {endpoint.Target} 未配置受支持的本地运行时（Runtime 支持 mlx-vlm / ovms），无法自动{verb}")
        };
        return [command, action];
    }

    /// <summary>
    /// 按需启动：任务执行前若目标服务未就绪且开启了 AutoStartServices，则自动拉起并等待就绪。
    /// 带 _serviceLock 串行化，避免多任务同时探测→重复启动；同一服务的启动者只有一个。
    /// 不开启自动启动时直接返回当前就绪状态，由调用方决定是否报错。
    ///
    /// <paramref name="onProgress"/> 用来把"正在自动启动…已等待 N 秒"回给任务卡片：
    /// 图生图/视频首次冷加载要 1-4 分钟，不给进度的话用户会以为卡死（或以为必须手动点启动）。
    /// </summary>
    private async Task<bool> EnsureServiceReadyAsync(string name, CancellationToken ct, Action<string>? onProgress = null)
    {
        if (!IsValidService(name)) return false;
        if (await ProbeServiceAsync(name, ct)) return true;
        if (!_options.AutoStartServices) return false;

        var label = ServiceLabels.TryGetValue(name, out var l) ? l : name;
        await _serviceLock.WaitAsync(ct);
        try
        {
            // 双重检查：等锁期间可能已被另一个任务/手动按钮拉起
            if (await ProbeServiceAsync(name, ct)) return true;
            _logger.LogInformation("ComfyStudio 按需启动服务: {Name}", name);
            onProgress?.Invoke($"正在自动启动 {label} 服务（未就绪，冷加载 1–4 分钟）…");
            var started = DateTimeOffset.UtcNow;
            await StartCoreAsync(name, ct);

            var waitTimeout = TimeSpan.FromSeconds(Math.Max(10, _options.AutoStartWaitSeconds));
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(waitTimeout);
            while (!wait.IsCancellationRequested)
            {
                if (await ProbeServiceAsync(name, wait.Token))
                {
                    var elapsed = (int)(DateTimeOffset.UtcNow - started).TotalSeconds;
                    _logger.LogInformation("ComfyStudio 按需启动成功: {Name} 用时 {Elapsed}s", name, elapsed);
                    onProgress?.Invoke($"{label} 服务已就绪（自动启动用时 {elapsed} 秒）");
                    return true;
                }

                onProgress?.Invoke($"正在自动启动 {label} 服务（冷加载 1–4 分钟，最多等 {Math.Round(waitTimeout.TotalSeconds)} 秒）…");
                await Task.Delay(TimeSpan.FromSeconds(3), wait.Token);
            }
            return await ProbeServiceAsync(name, CancellationToken.None);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ComfyStudio 按需启动服务失败: {Name}", name);
            return false;
        }
        finally { _serviceLock.Release(); }
    }

    internal static readonly Dictionary<string, string> ServiceLabels = new()
    {
        ["text2image"] = "文生图", ["edit"] = "图生图", ["video"] = "视频生成", ["vision"] = "视觉理解"
    };

    /// <summary>实际拉起服务进程（不含锁、不含就绪等待）。</summary>
    private async Task StartCoreAsync(string name, CancellationToken ct)
    {
        // 8188 与 8189 允许同开（见 docs/COMFY_MULTIMODAL.md；本机实测两实例可并发）。
        // 启动其中一个不再停止另一个，避免误杀正在生成的任务。
        switch (name)
        {
            case "text2image":
                RequireConfiguredScript(_options.StartOvScript, "ComfyStudio:StartOvScript");
                await SpawnAsync(_options.StartOvScript, Array.Empty<string>(), "text2image"); break;
            case "edit":
            case "video":
                RequireConfiguredScript(_options.StartMainScript, "ComfyStudio:StartMainScript");
                // XPU 上 --lowvram 因动态显存而不生效（ComfyUI 帮助原文），FLUX Kontext fp8 会整块
                // full load 占满 16GB，采样时 fp8 反量化必 OOM。改用 --novram 分块加载。
                await SpawnAsync(_options.StartMainScript, new[] { "-NoVram", "-CpuVae" }, "comfy-main"); break;
            case "vision":
                // 外部管理端点（external/留空/未知 Runtime、远程地址）后端不拉起进程，保持现状由探测决定是否就绪。
                if (ManagedVisionEndpoint() is null) return;
                await SpawnAsync(_options.BhScript, VisionRuntimeArgs(RequirePrimaryVisionEndpoint(), "start"), "vision"); break;
            default:
                throw new ArgumentException($"未知服务: {name}");
        }
    }

    /// <summary>
    /// ComfyUI 启动脚本必须显式配置：留空时 <see cref="ResolveScript"/> 会退化成"向上找 tools/bh/bh.ps1"，
    /// 结果是把 bh CLI 当成启动脚本跑起来（只打印用法），接口却回报"服务启动中"，
    /// 用户于是看到按钮一直转、服务永远不就绪。这里直接给出可执行的错误。
    /// </summary>
    private static void RequireConfiguredScript(string? script, string configKey)
    {
        if (string.IsNullOrWhiteSpace(script))
            throw new InvalidOperationException(
                $"未配置 {configKey}（appsettings.json 的 ComfyStudio 节），无法从这里启动服务；" +
                "请先手工启动 ComfyUI，或补齐启动脚本路径。");
    }

    public async Task<StudioServiceActionDto> StartServiceAsync(string name, CancellationToken ct = default)
    {
        if (!IsValidService(name)) throw new ArgumentException($"未知服务: {name}");

        if (await ProbeServiceAsync(name, ct))
            return new StudioServiceActionDto { Ok = true, Message = "服务已就绪" };

        if (name == "vision" && ManagedVisionEndpoint() is null)
            return new StudioServiceActionDto
            {
                Ok = false,
                Message = "该视觉端点由外部进程管理（Runtime=external 或留空，或为远程地址），后端不自动启动；请先手工启动对应服务"
            };

        await _serviceLock.WaitAsync(ct);
        try
        {
            // 双重检查，避免与按需启动/另一个按钮重复拉起
            if (await ProbeServiceAsync(name, ct))
                return new StudioServiceActionDto { Ok = true, Message = "服务已就绪" };
            await StartCoreAsync(name, ct);
            return new StudioServiceActionDto { Ok = true, Message = "服务启动中，请稍候（约需 1-4 分钟冷加载）" };
        }
        finally { _serviceLock.Release(); }
    }

    public async Task<StudioServiceActionDto> StopServiceAsync(string name, CancellationToken ct = default)
    {
        if (!IsValidService(name)) throw new ArgumentException($"未知服务: {name}");

        await _serviceLock.WaitAsync(ct);
        try
        {
            // 先中断正在用这个实例的任务：否则它继续轮询，状态面板会因"有任务在跑"继续显示就绪，
            // 而服务其实已经被杀掉了（图生图/视频生成共用 :8189 时尤其容易串台）。
            CancelRunningTasksForService(name);

            switch (name)
            {
                case "text2image": StopPort(8188); break;
                case "edit":
                case "video": StopPort(8189); break;
                case "vision":
                    // 外部管理端点不由后端停止进程，避免误杀用户自启的推理服务。
                    if (ManagedVisionEndpoint() is null)
                        return new StudioServiceActionDto
                        {
                            Ok = true,
                            Message = "外部管理的视觉端点，后端未停止其进程；请手工管理对应服务"
                        };
                    await SpawnAsync(_options.BhScript, VisionRuntimeArgs(RequirePrimaryVisionEndpoint(), "stop"), "vision-stop");
                    // 容器 stop 是异步的：等它真的不可达再返回。否则页面刚看到"未启动"就点"启动"，
                    // start 会和仍在进行的 stop 打架（实机：视觉服务自此再也没起来）。
                    await WaitUntilNotReadyAsync(name, TimeSpan.FromSeconds(60), ct);
                    break;
            }
            // 清掉状态缓存，让页面下次刷新立刻反映停机（缓存仅 2 秒，这里主动失效更稳）
            _statusCache = null;
            return new StudioServiceActionDto { Ok = true, Message = "服务已停止" };
        }
        finally { _serviceLock.Release(); }
    }

    /// <summary>
    /// 拉起启动脚本。除了启动，还负责两件让用户"看得见"的事：
    /// ① 抓脚本输出落到 studio 日志（comfy-studio/logs/studio-service-*.log）；
    /// ② 3 秒内秒退且退出码非 0 时立刻抛错（带输出尾巴），而不是让页面干等几分钟。
    /// 这条是实机教训：视觉服务 stop→start 挨得太近时 start 脚本会直接失败，
    /// 旧实现把输出丢了、还回报"服务启动中"，页面只能一直转。
    /// </summary>
    private async Task SpawnAsync(string script, IReadOnlyList<string> args, string purpose)
    {
        var resolved = ResolveScript(script);
        if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
            throw new FileNotFoundException($"未配置或找不到启动脚本: {resolved}");

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var isWindows = OperatingSystem.IsWindows();
        if (resolved.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) || isWindows)
        {
            psi.FileName = "pwsh";
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(resolved);
        }
        else
        {
            // macOS / Linux 的 bh 入口是 shell 脚本（tools/bh/bh.sh 等）
            psi.FileName = "/bin/bash";
            psi.ArgumentList.Add(resolved);
        }
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var proc = Process.Start(psi);
        if (proc == null) throw new InvalidOperationException("启动进程失败");

        var logPath = Path.Combine(_dataDir, "logs", $"studio-service-{purpose}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        var tail = new StringBuilder();
        void Capture(object? _, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (tail)
            {
                tail.AppendLine(e.Data);
                if (tail.Length > 8000) tail.Remove(0, 4000);
            }
        }

        proc.OutputDataReceived += Capture;
        proc.ErrorDataReceived += Capture;
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        // 秒退检测：脚本立刻失败时把输出交给调用方（500 + 可读原因），让页面马上告警
        var exitTask = proc.WaitForExitAsync();
        var quick = await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(3)));
        if (quick == exitTask && proc.ExitCode != 0)
        {
            await Task.Delay(300); // 等异步输出读完
            string output;
            lock (tail) output = tail.ToString().Trim();
            TryWriteLog(logPath, output);
            throw new InvalidOperationException(
                $"启动脚本异常退出（exit {proc.ExitCode}）：{Path.GetFileName(resolved)} " +
                $"{string.Join(' ', args)}。输出：{Truncate(output, 400)}");
        }

        // 长驻进程：把输出继续落到日志文件，供 bh logs / 排查使用
        _ = Task.Run(async () =>
        {
            try
            {
                using var writer = new StreamWriter(logPath, append: false);
                string last;
                lock (tail) last = tail.ToString();
                if (last.Length > 0) await writer.WriteAsync(last);
                await proc.WaitForExitAsync(CancellationToken.None);
            }
            catch { /* 日志写失败不影响服务 */ }
        });
    }

    private static void TryWriteLog(string path, string content)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        catch { /* 日志写失败不影响主流程 */ }
    }

    /// <summary>等到服务探测失败（不可达），最多等 timeout；用于把"停止"做完整。</summary>
    private async Task WaitUntilNotReadyAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        try
        {
            while (!wait.IsCancellationRequested)
            {
                if (!await ProbeServiceAsync(name, wait.Token)) return;
                await Task.Delay(TimeSpan.FromSeconds(1), wait.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // 外部取消或等待超时：停止命令已发出，状态由页面下一次刷新确认
        }
    }

    /// <summary>服务名 → 端口（edit 与 video 共用 8189，判断"同一实例"要按端口而不是名字）。</summary>
    internal static int ServicePort(string name) => name switch
    {
        "text2image" => 8188,
        "edit" or "video" => 8189,
        "vision" => 8000,
        _ => 0
    };

    /// <summary>
    /// 取消所有正在使用该服务实例的任务（含共用同一端口的兄弟服务：
    /// 停止「图生图」时也在用 :8189 的「视频生成」任务要一起中断）。
    /// </summary>
    internal int CancelRunningTasksForService(string name)
    {
        var port = ServicePort(name);
        if (port == 0) return 0;

        var cancelled = 0;
        foreach (var task in _tasks.Values.Where(t => t.Status == "running"))
        {
            var cap = Capabilities.FirstOrDefault(c => c.Kind == task.Kind);
            if (cap == null || ServicePort(cap.Service) != port) continue;
            if (!_taskCancellations.TryGetValue(task.Id, out var cts)) continue;

            _logger.LogInformation("ComfyStudio 手工停止 {Name}(:{Port})：中断任务 {TaskId}（{Kind}）",
                name, port, task.Id, task.Kind);
            try { cts.Cancel(); cancelled++; }
            catch (ObjectDisposedException) { }
        }
        return cancelled;
    }

    private static void StopPort(int port)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = $"-NoProfile -Command \"$p = Get-NetTCPConnection -LocalPort {port} -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess -Unique; foreach($procId in $p){{ Stop-Process -Id $procId -Force -ErrorAction SilentlyContinue }}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(30_000);
        }
        catch (Exception ex)
        {
            // 停止失败不应阻断启动流程；端口占用会在提交任务时暴露。
            Console.Error.WriteLine($"ComfyStudio StopPort({port}) 失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 把 Studio 成功产物写入统一的 ComfyArtworks 数据库表，与 /api/comfy/* 绘图共享历史。
    /// FileName 为结果文件名、Subfolder 记日期段（yyyy-MM-dd），合起来正好是
    /// /api/studio/results/{**id} 能解析的相对路径；Model 前缀 studio: 用于让历史接口区分来源。
    /// PromptId 用 task.Id 作为本次生成的唯一标识（vision 类无 ComfyUI promptId）。
    /// </summary>
    private async Task SaveArtworkRecordAsync(StudioTask task, DateTimeOffset started)
    {
        try
        {
            var files = task.Result?.Files ?? new List<StudioResultFileDto>();
            await _artworks.CreateAsync(new SaveAiComfyArtworkRequest
            {
                Kind = task.Kind,
                Prompt = task.Request.Prompt,
                Model = $"studio:{task.Kind}",
                ParamsJson = JsonSerializer.Serialize(new
                {
                    task.Request.Size, task.Request.Seconds, task.Request.Guidance,
                    task.Request.Steps, task.Request.Seed, task.Request.Negative,
                    Images = task.ImageIds.Count
                }, JsonSerializerOptions.Web),
                FileName = files.FirstOrDefault()?.Name ?? "",
                Subfolder = task.ResultDay ?? "",
                FileType = task.ResultType,
                PromptId = task.PromptId ?? task.Id,
                IsSuccess = true,
                ErrorMessage = null,
                DurationSeconds = Math.Round((DateTimeOffset.UtcNow - started).TotalSeconds, 1)
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入 ComfyArtworks 记录失败（不影响生成结果）: {TaskId}", task.Id);
        }
    }

    private void AppendGallery(StudioTask task)
    {
        if (task.Result == null) return;
        var entry = new StudioGalleryItemDto
        {
            Id = task.Id,
            Kind = task.Kind,
            Label = ComfyStudioService.CapabilityLabels.TryGetValue(task.Kind, out var taskLabel) ? taskLabel : task.Kind,
            Prompt = task.Request.Prompt,
            Created = DateTimeOffset.UtcNow.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
            Result = task.Result
        };
        lock (_galleryLock)
        {
            _gallery.Insert(0, entry);
            if (_gallery.Count > GalleryLimit) _gallery.RemoveRange(GalleryLimit, _gallery.Count - GalleryLimit);
        }
        SaveManifest();
    }

    /// <summary>把当前内存里的历史清单写回 manifest.json（写入失败只告警）。</summary>
    private void SaveManifest()
    {
        try
        {
            List<StudioGalleryItemDto> snapshot;
            lock (_galleryLock) snapshot = _gallery.ToList();
            File.WriteAllText(_manifestPath, JsonSerializer.Serialize(snapshot, JsonSerializerOptions.Web));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入 ComfyStudio 历史清单失败");
        }
    }

    private void LoadManifest()
    {
        if (!File.Exists(_manifestPath)) return;
        try
        {
            var items = JsonSerializer.Deserialize<List<StudioGalleryItemDto>>(
                File.ReadAllText(_manifestPath), JsonSerializerOptions.Web);
            if (items != null) _gallery.AddRange(items.Take(GalleryLimit));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取 ComfyStudio 历史清单失败，将以空历史启动");
        }
    }

    private void LoadPresets(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var cap in doc.RootElement.EnumerateObject())
            {
                var groups = new List<StudioPresetGroupDto>();
                if (cap.Value.TryGetProperty("groups", out var arr))
                {
                    foreach (var group in arr.EnumerateArray())
                    {
                        groups.Add(new StudioPresetGroupDto
                        {
                            Id = GetJsonString(group, "id"),
                            Label = GetJsonString(group, "label"),
                            Items = group.TryGetProperty("items", out var items)
                                ? items.EnumerateArray().Select(i => new StudioPresetItemDto
                                {
                                    Label = GetJsonString(i, "label"),
                                    Desc = GetJsonString(i, "desc"),
                                    Prompt = GetJsonString(i, "prompt")
                                }).ToList()
                                : new List<StudioPresetItemDto>()
                        });
                    }
                }
                _presets[cap.Name] = new StudioPresetCapabilityDto { Groups = groups };
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取灵感库失败: {Path}", path);
        }
    }

    private static string GetJsonString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static string ResolveDataDir(ComfyStudioOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.DataDirectory) && Directory.Exists(options.DataDirectory))
            return options.DataDirectory;
        var home = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        if (!string.IsNullOrWhiteSpace(home)) return Path.Combine(home, "comfy-studio");
        return Path.Combine(Path.GetTempPath(), "baihua-comfy-studio");
    }

    /// <summary>
    /// 解析启动脚本路径：配置为空时按常见位置自动查找（优先 BAIHUA_HOME，再向上找仓库 tools/bh）。
    /// 相对路径基于 BAIHUA_HOME 解析。
    /// </summary>
    private static string ResolveScript(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (Path.IsPathRooted(configured)) return configured;
            var home = Environment.GetEnvironmentVariable("BAIHUA_HOME");
            return string.IsNullOrWhiteSpace(home) ? configured : Path.Combine(home, configured);
        }

        var candidates = new List<string>();
        var homeDir = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        var scriptNames = OperatingSystem.IsWindows()
            ? new[] { "bh.ps1", "bh.cmd" }
            : new[] { "bh.sh", "bh" };
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            foreach (var name in scriptNames)
            {
                candidates.Add(Path.Combine(homeDir, "bin", name));
                candidates.Add(Path.Combine(homeDir, name));
            }
            // 已部署的 server 不在仓库内：优先读 bh install 写下的仓库标记（见 tools/bh/locator.sh）
            try
            {
                var marker = Path.Combine(homeDir, "config", "repo");
                if (File.Exists(marker))
                {
                    var repo = File.ReadLines(marker).FirstOrDefault()?.Trim();
                    if (!string.IsNullOrWhiteSpace(repo))
                    {
                        foreach (var name in scriptNames)
                            candidates.Add(Path.Combine(repo, "tools", "bh", name));
                    }
                }
            }
            catch
            {
                // 标记不可读时继续走其它候选
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userHome))
                candidates.Add(Path.Combine(userHome, ".local", "bin", "bh"));
        }
        // 从程序集目录向上找仓库的 tools/bh/（开发环境）
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            foreach (var name in scriptNames)
                candidates.Add(Path.Combine(dir.FullName, "tools", "bh", name));
            dir = dir.Parent;
        }
        return candidates.FirstOrDefault(File.Exists) ?? "";
    }

    /// <summary>取当天的日期子目录并创建（yyyy-MM-dd）。</summary>
    private static string DayDirectory(string root)
    {
        var dir = Path.Combine(root, DateTime.Now.ToString("yyyy-MM-dd"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// 清理 results/ 与 uploads/ 下超过 RetentionDays 的文件（含日期子目录与旧扁平布局）。
    /// 依据文件 LastWriteTime 判断；删除空日期目录。RetentionDays &lt;= 0 表示永久保留。
    /// 清理失败只记告警，不影响主流程。
    /// </summary>
    private void CleanExpiredFiles()
    {
        var days = _options.RetentionDays;
        if (days <= 0) return;
        var cutoff = DateTime.UtcNow.AddDays(-days);
        foreach (var root in new[] { _resultsDir, _uploadsDir })
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                    }
                    catch (Exception ex) { _logger.LogWarning(ex, "清理 ComfyStudio 过期文件失败: {File}", file); }
                }
                // 删除空的日期子目录（不删根目录）
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                    }
                    catch (Exception ex) { _logger.LogWarning(ex, "清理 ComfyStudio 空目录失败: {Dir}", dir); }
                }
            }
            catch (Exception ex) { _logger.LogWarning(ex, "扫描 ComfyStudio 目录失败: {Root}", root); }
        }

        CleanComfyInputCopies();
    }

    /// <summary>
    /// 清理 ComfyUI 侧的上传副本：我们每次上传都会在 ComfyUI 的 input/ 里留一份
    /// （文件名就是我们的上传 ID：32 位 hex + 扩展名）。超过 <c>ComfyArtifactRetentionDays</c>
    /// 就删掉，避免长期堆积；**只删这个命名模式**，用户自己放进去的图片（cat.png 等）不动。
    /// </summary>
    private void CleanComfyInputCopies()
    {
        var dir = _options.ComfyInputDirectory;
        var keepDays = _options.ComfyArtifactRetentionDays;
        if (string.IsNullOrWhiteSpace(dir) || keepDays <= 0 || !Directory.Exists(dir)) return;

        var cutoff = DateTime.UtcNow.AddDays(-keepDays);
        var pattern = new Regex(@"^[0-9a-f]{32}\.(png|jpg|jpeg|webp|gif)$", RegexOptions.IgnoreCase);
        var deleted = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if (!pattern.IsMatch(Path.GetFileName(file))) continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                        deleted++;
                    }
                }
                catch (Exception ex) { _logger.LogWarning(ex, "清理 ComfyUI 上传副本失败: {File}", file); }
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "扫描 ComfyUI input 目录失败: {Dir}", dir); }

        if (deleted > 0) _logger.LogInformation("已清理 {Count} 个 ComfyUI 上传副本（{Dir}）", deleted, dir);
    }

    internal sealed class StudioTask
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required StudioGenerateRequest Request { get; init; }
        public required List<string> ImageIds { get; init; }
        public required string ResultType { get; init; }
        public string Status { get; set; } = "queued";
        public string Message { get; set; } = "排队中";
        public int Elapsed { get; set; }
        public string? PromptId { get; set; }
        /// <summary>结果落盘的日期子目录（yyyy-MM-dd），写历史记录时作为 Subfolder。</summary>
        public string? ResultDay { get; set; }
        public StudioResultDto? Result { get; set; }
        public string? Error { get; set; }
        /// <summary>图生图自动英译后的提示词（未翻译为 null）。</summary>
        public string? TranslatedPrompt { get; set; }
        /// <summary>实际提交给模型的提示词（画质增强/翻译后）。</summary>
        public string? EffectivePrompt { get; set; }
        /// <summary>实际图生图模型：qwen / flux（仅 kind=edit）。</summary>
        public string? Model { get; set; }
        /// <summary>错误类别：oom / timeout / null（见 <see cref="ComfyStudioService.DescribeTaskError"/>）。</summary>
        public string? ErrorCode { get; set; }
        public int? Progress { get; set; }
        public int? ProgressStep { get; set; }
        public int? ProgressTotal { get; set; }
        public string ProgressLabel { get; set; } = string.Empty;
        /// <summary>完整流水线步骤（含状态），供页面显示「已完成 / 当前 / 待办」。</summary>
        public List<StudioStepDto> Steps { get; } = new();
        public DateTimeOffset CreatedAt { get; init; }

        /// <summary>任务流水线模板。vision/video2text 没有 ComfyUI 的提交/采样阶段。</summary>
        internal static List<StudioStepDto> BuildSteps(string kind, int imageCount)
        {
            if (kind is "vision" or "video2text")
                return new List<StudioStepDto>
                {
                    new() { Key = "service", Label = "检查视觉服务" },
                    new() { Key = "upload", Label = "准备图片" },
                    new() { Key = "infer", Label = "视觉模型推理" },
                    new() { Key = "save", Label = "整理结果" }
                };

            var steps = new List<StudioStepDto>
            {
                new() { Key = "service", Label = "检查并准备生成服务" },
                new() { Key = "prompt", Label = "准备提示词" }
            };
            if (imageCount > 0)
                steps.Add(new StudioStepDto { Key = "upload", Label = "上传参考图" });
            steps.Add(new StudioStepDto { Key = "submit", Label = "提交生成工作流" });
            steps.Add(new StudioStepDto { Key = "sample", Label = "模型采样生成" });
            steps.Add(new StudioStepDto { Key = "save", Label = "保存生成结果" });
            return steps;
        }

        /// <summary>把某步骤切到 running（找不到 key 时静默跳过，兼容 vision 等简化模板）。</summary>
        internal void BeginStep(string key, string? detail = null)
        {
            var step = Steps.FirstOrDefault(s => s.Key == key);
            if (step == null) return;
            step.State = "running";
            if (detail != null) step.Detail = detail;
        }

        internal void DoneStep(string key, string? detail = null)
        {
            var step = Steps.FirstOrDefault(s => s.Key == key);
            if (step == null) return;
            step.State = "done";
            if (detail != null) step.Detail = detail;
        }

        internal void FailRunningStep(string? detail = null)
        {
            var step = Steps.FirstOrDefault(s => s.State == "running");
            if (step == null) return;
            step.State = "error";
            if (detail != null) step.Detail = detail;
        }

        /// <summary>成功收尾时把残留的 pending/running 步骤全部标完成（如监听未连上没走到 sample）。</summary>
        internal void FinishAllSteps()
        {
            foreach (var step in Steps.Where(s => s.State is "pending" or "running"))
                step.State = "done";
        }

        public StudioTaskDto ToDto()
        {
            var label = ComfyStudioService.CapabilityLabels.TryGetValue(Kind, out var l) ? l : Kind;
            return new StudioTaskDto
            {
                Id = Id, Kind = Kind, Label = label, Status = Status, Message = Message,
                Elapsed = Elapsed, Created = CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                Prompt = Request.Prompt, Result = Result, Error = Error, ErrorCode = ErrorCode,
                TranslatedPrompt = TranslatedPrompt, EffectivePrompt = EffectivePrompt, Model = Model,
                Progress = Progress, ProgressStep = ProgressStep, ProgressTotal = ProgressTotal,
                ProgressLabel = ProgressLabel,
                Steps = Steps.Select(s => new StudioStepDto
                {
                    Key = s.Key, Label = s.Label, State = s.State, Detail = s.Detail
                }).ToList()
            };
        }
    }

    internal static readonly Dictionary<string, string> CapabilityLabels = new()
    {
        ["text2image"] = "文生图", ["edit"] = "图生图", ["t2v"] = "文生视频",
        ["i2v"] = "图生视频", ["vision"] = "图生文", ["video2text"] = "视频生文"
    };
}
