namespace Baihua.Contracts.Draw;

/// <summary>六模态生成工作台：对外契约。前后端共用，禁止各自重复定义。</summary>

/// <summary>工作台能力定义。</summary>
public class StudioCapabilityDto
{
    public string Kind { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Service { get; set; } = string.Empty;
    public string Hint { get; set; } = string.Empty;
    public bool NeedsImage { get; set; }

    /// <summary>固定张数（&gt;0 时表示"必须正好这么多张"，如视频生文的 6 帧）。</summary>
    public int MultiImage { get; set; }

    /// <summary>
    /// 可选多图上限（&gt;0 表示"1..N 张都行"）。图生图用 FLUX Kontext 的多参考图，最多 3 张。
    /// 与 <see cref="MultiImage"/> 互斥：固定张数用 MultiImage，可选多图用 MaxImages。
    /// </summary>
    public int MaxImages { get; set; }
    public string Result { get; set; } = "image";
    public string Icon { get; set; } = string.Empty;
}

/// <summary>单个服务运行状态。</summary>
public class StudioServiceStatusDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int Port { get; set; }
    public bool Ready { get; set; }
    public string Group { get; set; } = string.Empty;
}

/// <summary>工作台状态：服务、队列、能力清单。</summary>
public class StudioStatusDto
{
    public Dictionary<string, StudioServiceStatusDto> Services { get; set; } = new();
    public int Queue { get; set; }
    public StudioTaskDto? Running { get; set; }
    public List<StudioCapabilityDto> Capabilities { get; set; } = new();
}

/// <summary>提交生成任务请求。</summary>
public class StudioGenerateRequest
{
    /// <summary>能力标识：text2image / edit / t2v / i2v / vision / video2text。</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>正向提示词或视觉问题。</summary>
    public string Prompt { get; set; } = string.Empty;

    /// <summary>负面提示词（可选）。</summary>
    public string? Negative { get; set; }

    /// <summary>尺寸档位（文生图 384-768，默认 768）。</summary>
    public string? Size { get; set; }

    /// <summary>
    /// 文生图短提示词自动补充画质描述（默认开启；传 false 关闭）。
    /// 实测"道祖老子登临老君山，仙气飘飘"这类短句直接提交会退化成普通风景照，
    /// 补一句通用画质后缀后主体人物、云海霞光都能正确出现。
    /// </summary>
    public bool? EnhancePrompt { get; set; }

    /// <summary>视频秒数，2-3。</summary>
    public int? Seconds { get; set; }

    /// <summary>图生图引导强度。</summary>
    public double? Guidance { get; set; }

    /// <summary>
    /// 图生图模型选择：<c>qwen</c>（默认，Qwen-Image-Edit 2509，原生中文、质量高但 20GB 显存/内存占用大、约 16 分钟/张）
    /// 或 <c>flux</c>（FLUX.1 Kontext，只认英文且自动英译，12GB 更省资源、约 2-4 分钟/张）。仅对 kind=edit 生效。
    /// </summary>
    public string? Model { get; set; }

    public int? Steps { get; set; }
    public int? Seed { get; set; }

    /// <summary>已上传图片 ID 列表，按上传顺序。</summary>
    public List<string> Images { get; set; } = new();
}

/// <summary>提交生成任务响应。</summary>
public class StudioSubmitDto
{
    public string TaskId { get; set; } = string.Empty;
    public int Position { get; set; }
}

/// <summary>任务状态与结果。</summary>
public class StudioTaskDto
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Status { get; set; } = "queued";
    public string Message { get; set; } = string.Empty;
    public int Elapsed { get; set; }
    public string Created { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public StudioResultDto? Result { get; set; }
    public string? Error { get; set; }

    /// <summary>
    /// 错误类别，供客户端分支处理（不用解析错误文本）：
    /// <c>oom</c> = 显存不足（应提示停服务/降参数）、<c>timeout</c> = 生成超时、null = 其它（看 Error 文本）。
    /// </summary>
    public string? ErrorCode { get; set; }

    /// <summary>图生图提示词被自动翻译成英文后的文本（未翻译为 null）。</summary>
    public string? TranslatedPrompt { get; set; }

    /// <summary>
    /// 实际提交给模型的提示词（自动画质增强/英译后）。与用户原始 Prompt 不同时供页面展示，
    /// 让用户知道模型到底收到了什么，增强效果不好时也方便据此微调原提示词。
    /// </summary>
    public string? EffectivePrompt { get; set; }

    /// <summary>实际使用的图生图模型：qwen / flux（仅 kind=edit 有值）。</summary>
    public string? Model { get; set; }

    /// <summary>
    /// 实时采样进度百分比 0-100；null 表示尚无进度（排队中 / 非 ComfyUI 任务 / 监听未连上）。
    /// 来自 ComfyUI WebSocket 的 progress 事件 value/max，而非估算。
    /// </summary>
    public int? Progress { get; set; }

    /// <summary>当前采样步（ComfyUI progress.value）；无进度时为 null。</summary>
    public int? ProgressStep { get; set; }

    /// <summary>总采样步数（ComfyUI progress.max）；无进度时为 null。</summary>
    public int? ProgressTotal { get; set; }

    /// <summary>生成阶段标签（如"采样 12/20 步"）；与 Progress 同步更新。</summary>
    public string ProgressLabel { get; set; } = string.Empty;

    /// <summary>
    /// 完整流水线步骤（含已完成 / 当前 / 待办状态），让页面能显示「做到哪一步、还差哪几步」。
    /// 顺序即执行顺序；vision/video2text 走简化模板。
    /// </summary>
    public List<StudioStepDto> Steps { get; set; } = new();
}

/// <summary>
/// 任务流水线中的一个步骤。state：pending（待办）/ running（当前）/ done（已完成）/ error（失败）/ skipped（不适用）。
/// </summary>
public class StudioStepDto
{
    /// <summary>稳定标识：service / prompt / upload / submit / sample / save / infer。</summary>
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string State { get; set; } = "pending";
    /// <summary>补充说明，例如「已英译」「3 张参考图」「采样 12/20 步」。</summary>
    public string Detail { get; set; } = string.Empty;
}

/// <summary>生成结果（图片/视频/文本）。</summary>
public class StudioResultDto
{
    public string Type { get; set; } = "image";
    public string? Url { get; set; }
    public string? Text { get; set; }
    public List<StudioResultFileDto> Files { get; set; } = new();
    public int Elapsed { get; set; }
}

/// <summary>结果文件。</summary>
public class StudioResultFileDto
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "image";
    public string Url { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
}

/// <summary>上传图片响应。</summary>
public class StudioUploadDto
{
    public string Id { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public long Size { get; set; }
}

/// <summary>上传图片请求（data URL）。</summary>
public class StudioUploadRequest
{
    public string Name { get; set; } = "image.png";
    public string Data { get; set; } = string.Empty;
}

/// <summary>历史画廊条目。</summary>
public class StudioGalleryItemDto
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string Created { get; set; } = string.Empty;
    public StudioResultDto? Result { get; set; }
}

/// <summary>灵感库分组。</summary>
public class StudioPresetGroupDto
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<StudioPresetItemDto> Items { get; set; } = new();
}

/// <summary>灵感库提示词条目。</summary>
public class StudioPresetItemDto
{
    public string Label { get; set; } = string.Empty;
    public string Desc { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
}

/// <summary>灵感库：能力标识 → { groups: [...] }。</summary>
public class StudioPresetSetDto
{
    public Dictionary<string, StudioPresetCapabilityDto> Capabilities { get; set; } = new();
}

/// <summary>一个能力的灵感分组集合。</summary>
public class StudioPresetCapabilityDto
{
    public List<StudioPresetGroupDto> Groups { get; set; } = new();
}

/// <summary>服务启停结果。</summary>
public class StudioServiceActionDto
{
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>打开结果文件夹请求（path 可为空的日期子目录，如 2026-12-01）。</summary>
public class StudioOpenFolderRequest
{
    public string? Path { get; set; }
}

/// <summary>把提示词翻成英文的请求（图生图只认英文指令）。</summary>
public class StudioTranslateRequest
{
    public string? Prompt { get; set; }
}
