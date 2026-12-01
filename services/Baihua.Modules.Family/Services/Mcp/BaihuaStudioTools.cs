using System.ComponentModel;
using System.Text.Json;
using Baihua.Contracts.Draw;
using Baihua.Core.Services;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace Baihua.Modules.Family.Services.Mcp;

/// <summary>
/// 百花 MCP 工具：六模态生成工作台（文生图 / 图生图 / 文生视频 / 图生视频 / 图生文 / 视频生文）。
/// 进程内直调 ComfyStudioService，与 WebUI(/studio) 和 HTTP API(/api/studio/*) 共用同一套串行队列、服务编排与结果落盘。
/// 生成是分钟级长任务：Generate 只提交并返回 taskId，调用方用 baihua_studio_task 轮询，
/// 不在单次 MCP 调用里阻塞等待（避免客户端超时）。
/// 工具名统一 baihua_studio_* 前缀，不改动既有数据类工具名。
/// </summary>
[McpServerToolType]
public sealed class BaihuaStudioTools
{
    private readonly ComfyStudioService _studio;
    private readonly string _publicBaseUrl;
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptions.Web;

    public BaihuaStudioTools(ComfyStudioService studio, IOptions<ComfyStudioOptions> options)
    {
        _studio = studio;
        _publicBaseUrl = (options.Value.PublicBaseUrl ?? "").TrimEnd('/');
    }

    [McpServerTool(Name = "baihua_studio_status"), Description("查看生成工作台状态：各服务就绪情况（文生图:8188 / 图生图与视频:8189 / 视觉:8000）、队列深度、当前运行任务、六种可用能力。提交生成前可先调它确认服务就绪；服务未就绪时可先调 baihua_studio_service 启动。")]
    public async Task<string> Status()
    {
        try
        {
            var s = await _studio.GetStatusAsync();
            return JsonSerializer.Serialize(new
            {
                ok = true,
                services = s.Services,
                queue = s.Queue,
                running = s.Running,
                capabilities = s.Capabilities
            }, JsonOpts);
        }
        catch (Exception ex) { return Fail(ex); }
    }

    [McpServerTool(Name = "baihua_studio_generate"), Description("提交生成任务，立即返回 task_id（不等待完成），再用 baihua_studio_task 轮询结果。kind 必填：text2image(文生图)/edit(图生图)/t2v(文生视频)/i2v(图生视频)/vision(图生文)/video2text(视频生文)。prompt 为提示词或视觉问题。image_paths 为图片本地绝对路径，多张用英文逗号分隔（vision 需1张、video2text 按顺序需6张、edit/i2v 需1张）；路径须为百花服务所在机器可读的文件。size 为文生图尺寸档位(384-768)，seconds 为视频秒数(2-3)，guidance 为图生图强度，steps/seed 为高级参数。文生图默认尺寸 768、固定 8 步（Turbo 官方 schedule），短提示词会自动补画质后缀（enhance_prompt=false 可关闭，长提示词不重复追加）。图生图可用 model 选模型：qwen（默认，原生中文、质量高但约16分钟/张且占内存大）或 flux（只认英文会自动英译、约3分钟/张省资源）。生成约需数十秒到十几分钟。")]
    public string Generate(
        string kind,
        string prompt,
        string? negative = null,
        string? size = null,
        int? seconds = null,
        double? guidance = null,
        int? steps = null,
        int? seed = null,
        string? image_paths = null,
        string? model = null,
        bool? enhance_prompt = null)
    {
        try
        {
            if (!_studio.Enabled)
                throw new InvalidOperationException("生成工作台已在配置中禁用");

            var images = UploadImages(image_paths);
            var request = new StudioGenerateRequest
            {
                Kind = kind,
                Prompt = prompt,
                Negative = negative,
                Size = size,
                Seconds = seconds,
                Guidance = guidance,
                Steps = steps,
                Seed = seed,
                Model = model,
                EnhancePrompt = enhance_prompt,
                Images = images.ToList()
            };
            var sub = _studio.Submit(request);
            return JsonSerializer.Serialize(new
            {
                ok = true,
                task_id = sub.TaskId,
                position = sub.Position,
                message = "任务已提交，请用 baihua_studio_task 轮询结果"
            }, JsonOpts);
        }
        catch (Exception ex) { return Fail(ex); }
    }

    [McpServerTool(Name = "baihua_studio_task"), Description("按 task_id 查询生成任务的进度与结果。status 为 queued/running/done/error；done 时 result.files[].url 为结果地址，配置了 PublicBaseUrl 时为可直接访问的完整 URL。建议每隔 5-10 秒轮询一次，直到终态。")]
    public string QueryTask(string task_id)
    {
        try
        {
            var task = _studio.GetTask(task_id);
            if (task == null)
                return JsonSerializer.Serialize(new { ok = false, error = $"任务不存在: {task_id}" }, JsonOpts);
            // 拼绝对地址：契约 DTO 保持相对 URL 给 WebUI，仅 MCP 出口转换，避免跨机客户端拿到无法使用的相对路径。
            var result = task.Result == null ? null : new
            {
                type = task.Result.Type,
                url = Absolute(task.Result.Url),
                text = task.Result.Text,
                files = task.Result.Files.Select(f => new
                {
                    name = f.Name, type = f.Type, url = Absolute(f.Url), source = f.Source
                }).ToList(),
                elapsed = task.Result.Elapsed
            };
            var payload = new
            {
                id = task.Id, kind = task.Kind, label = task.Label, status = task.Status,
                message = task.Message, elapsed = task.Elapsed, created = task.Created,
                prompt = task.Prompt, error = task.Error, error_code = task.ErrorCode,
                translated_prompt = task.TranslatedPrompt, effective_prompt = task.EffectivePrompt,
                model = task.Model, result,
                progress = task.Progress, progress_step = task.ProgressStep,
                progress_total = task.ProgressTotal, progress_label = task.ProgressLabel,
                steps = task.Steps.Select(s => new { key = s.Key, label = s.Label, state = s.State, detail = s.Detail }).ToList()
            };
            return JsonSerializer.Serialize(new { ok = true, task = payload }, JsonOpts);
        }
        catch (Exception ex) { return Fail(ex); }
    }

    private string Absolute(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url ?? "";
        if (string.IsNullOrEmpty(_publicBaseUrl) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return url;
        return _publicBaseUrl + (url.StartsWith('/') ? url : "/" + url);
    }

    [McpServerTool(Name = "baihua_studio_presets"), Description("获取生成灵感库：按能力分组的提示词（人像美化、风格转换等 61 条），可作为 prompt 来源。常与 baihua_studio_generate 搭配使用。")]
    public string Presets()
    {
        try
        {
            return JsonSerializer.Serialize(new { ok = true, presets = _studio.GetPresets() }, JsonOpts);
        }
        catch (Exception ex) { return Fail(ex); }
    }

    [McpServerTool(Name = "baihua_studio_gallery"), Description("查看最近生成历史画廊（含提示词、能力与结果文件地址）。limit 默认 20，最大 100。")]
    public string Gallery(int limit = 20)
    {
        try
        {
            var items = _studio.GetGallery().Take(Math.Clamp(limit, 1, 100)).Select(i => new
            {
                id = i.Id, kind = i.Kind, label = i.Label, prompt = i.Prompt, created = i.Created,
                result = i.Result == null ? null : new
                {
                    type = i.Result.Type,
                    url = Absolute(i.Result.Url),
                    text = i.Result.Text,
                    files = i.Result.Files.Select(f => new { name = f.Name, type = f.Type, url = Absolute(f.Url) }).ToList()
                }
            }).ToList();
            return JsonSerializer.Serialize(new { ok = true, items }, JsonOpts);
        }
        catch (Exception ex) { return Fail(ex); }
    }

    [McpServerTool(Name = "baihua_studio_service"), Description("启动或停止生成工作台依赖的服务。name 取值：text2image(:8188) / edit(:8189) / video(:8189) / vision(ovms:8000)；action 取值 start/stop。:8188 与 :8189 允许同时运行。启动脚本需在 appsettings.json 的 ComfyStudio 节配置（StartOvScript/StartMainScript），否则 start 会返回错误；ovms 走 bh CLI。")]
    public async Task<string> ServiceAction(string name, string action)
    {
        try
        {
            var result = action switch
            {
                "start" => await _studio.StartServiceAsync(name),
                "stop" => await _studio.StopServiceAsync(name),
                _ => throw new ArgumentException($"未知操作: {action}，仅支持 start/stop")
            };
            return JsonSerializer.Serialize(new { ok = result.Ok, message = result.Message }, JsonOpts);
        }
        catch (Exception ex) { return Fail(ex); }
    }

    /// <summary>把服务端本地图片文件读成 data URL 并存入工作台上传区，返回图片 ID 列表。</summary>
    private string[] UploadImages(string? imagePaths)
    {
        if (string.IsNullOrWhiteSpace(imagePaths)) return [];

        var ids = new List<string>();
        foreach (var raw in imagePaths.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var full = Path.GetFullPath(raw);
            if (!File.Exists(full)) throw new FileNotFoundException($"图片不存在: {raw}");
            if (!StudioMedia.IsSupportedImageExtension(full))
            {
                var ext = Path.GetExtension(full).ToLowerInvariant();
                throw new ArgumentException($"不支持的图片格式: {ext}（支持 png/jpg/jpeg/webp/gif）");
            }
            // 统一走 StudioMedia：data URL 的 MIME 必须与真实扩展名一致（服务端按 MIME 决定落盘后缀）
            var dataUrl = StudioMedia.BuildDataUrl(File.ReadAllBytes(full), full);
            ids.Add(_studio.SaveUpload(Path.GetFileName(full), dataUrl).Id);
        }
        return ids.ToArray();
    }

    private static string Fail(Exception ex) =>
        JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
}
