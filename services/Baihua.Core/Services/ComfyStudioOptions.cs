namespace Baihua.Core.Services;

/// <summary>
/// 六模态生成工作台配置。对应 studio/README.md 的环境变量，改为 appsettings 配置节 "ComfyStudio"。
/// 所有路径均可用绝对路径覆盖；相对路径按 BAIHUA_HOME 解析。
/// </summary>
public class ComfyStudioOptions
{
    public const string SectionName = "ComfyStudio";

    /// <summary>是否注册工作台服务与 API（默认开启）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>文生图 ComfyUI（OV runtime）。</summary>
    public string ComfyOvUrl { get; set; } = "http://127.0.0.1:8188";

    /// <summary>图生图 / 文生视频 / 图生视频 ComfyUI。</summary>
    public string ComfyMainUrl { get; set; } = "http://127.0.0.1:8189";

    /// <summary>容器内无法访问 127.0.0.1 时的回退地址。</summary>
    public string FallbackHost { get; set; } = "172.30.208.1";

    /// <summary>
    /// OVMS（OpenVINO Model Server）视觉模型服务，仅适配 Intel CPU/iGPU/dGPU（OpenVINO 栈）。
    /// 这是遗留默认后端；NVIDIA / AMD / Apple Silicon 等其它显卡请在 VisionEndpoints 里配置
    /// 对应 OpenAI 兼容服务（vLLM、TensorRT-LLM、llama.cpp server、ROCm、MLX 等）。
    /// </summary>
    public string OvmsUrl { get; set; } = "http://127.0.0.1:8000";

    /// <summary>OVMS 视觉模型 ID。</summary>
    public string VisionModel { get; set; } = "qwen3-vl-4b";

    /// <summary>macOS Apple Silicon 的 MLX-VLM 视觉模型服务（留空则 macOS 默认不启用）。</summary>
    public string MlxVisionUrl { get; set; } = "http://127.0.0.1:8011";

    /// <summary>MLX-VLM 视觉模型 ID（需与 mlx_vlm.server 的 --model 完全一致）。</summary>
    public string MlxVisionModel { get; set; } = "mlx-community/Qwen3-VL-4B-Instruct-4bit";

    /// <summary>
    /// 多平台视觉端点列表。非空时优先生效（按 Platforms 匹配当前系统并按 Priority 排序，
    /// 调用失败自动回退到下一个）；留空则由 OvmsUrl / MlxVisionUrl 推导默认端点。
    /// 协议为 OpenAI 兼容，与后端厂商无关；Runtime 留空或 external 表示外部管理、后端不自动启停。
    /// </summary>
    public List<VisionEndpointOption> VisionEndpoints { get; set; } = new();

    /// <summary>
    /// 图生图参考图最长边（像素）。FLUX Kontext 的 FluxKontextImageScale 会把任意输入放大到
    /// ~1MP（最长边可达 1568），双参考图 conditioning 翻倍后 16GB XPU 采样必 OOM。
    /// 本项在缩放节点后追加降采样到该尺寸（输入与输出一起降）；默认 768，约省一半显存。
    /// 范围 384–1280；调大可能 OOM，调小出图更快但细节变少。
    /// </summary>
    public int EditImageMaxSide { get; set; } = 768;

    /// <summary>
    /// 把中文提示词英译后再提交（FLUX Kontext 时代必需；Qwen-Image-Edit 原生中文，默认关闭）。
    /// 只有手工切回 FLUX 工作流时才需要打开。线上免费模型偶发半截返回，能不译就不译。
    /// </summary>
    public bool PromptTranslateEnabled { get; set; } = false;

    /// <summary>英译超时（秒）。线上 AI 优先，失败再走本机 OVMS。</summary>
    public int PromptTranslateTimeoutSeconds { get; set; } = 20;

    /// <summary>翻译提示词用的 OVMS 文本模型。</summary>
    public string PromptTranslateModel { get; set; } = "qwen3.5-4b";

    /// <summary>启动 :8188 的脚本（留空则不支持页面内启动）。</summary>
    public string StartOvScript { get; set; } = "";

    /// <summary>启动 :8189 的脚本（留空则不支持页面内启动）。</summary>
    public string StartMainScript { get; set; } = "";

    /// <summary>bh CLI 路径，用于托管运行时（ovms / mlx-vlm）的 start/stop；external 端点不使用（留空则自动查找）。</summary>
    public string BhScript { get; set; } = "";

    /// <summary>工作流与灵感库资源目录（留空则用 ContentRootPath/ComfyStudioResources）。</summary>
    public string ResourceDirectory { get; set; } = "";

    /// <summary>上传/结果数据目录（留空则用 BAIHUA_HOME/comfy-studio）。</summary>
    public string DataDirectory { get; set; } = "";

    /// <summary>单个 ComfyUI 任务超时（分钟）。图生视频实测约 6.5 分钟，默认 30 分钟。</summary>
    public int TaskTimeoutMinutes { get; set; } = 30;

    /// <summary>视觉理解任务超时（分钟）。</summary>
    public int VisionTimeoutMinutes { get; set; } = 10;

    /// <summary>服务就绪等待上限（秒）。</summary>
    public int ServiceReadyTimeoutSeconds { get; set; } = 240;

    /// <summary>
    /// :8188 与 :8189 允许同时运行（本机实测可并发，OVMS + 单个 ComfyUI 已验证）。
    /// 仅任务队列保持串行，避免同时提交多个 GPU 重任务；页面启停不再互相 kill 端口。
    /// </summary>
    public bool AllowBothComfyInstances { get; set; } = true;

    /// <summary>
    /// 模型名替换表：key 为工作流 JSON 里的默认文件名，value 为本机实际文件名。
    /// 迁移机器或模型改名时只改配置，不改工作流 JSON。
    /// </summary>
    public Dictionary<string, string> ModelOverrides { get; set; } = new();

    /// <summary>结果/上传文件保留天数（0 = 永久保留）。启动时与每次生成后清理过期文件。</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>
    /// ComfyUI 的 input 目录（可选）。每次上传都会在那边留一份副本，配置后按
    /// <see cref="ComfyArtifactRetentionDays"/> 清理我们自己的副本（仅 32 位 hex 命名的文件）。
    /// 留空则不清理。
    /// </summary>
    public string ComfyInputDirectory { get; set; } = "";

    /// <summary>ComfyUI input 上传副本保留天数（0 = 不清理；默认 3 天）。</summary>
    public int ComfyArtifactRetentionDays { get; set; } = 3;

    /// <summary>画廊清单最多保留条数（同时限制数据库 artwork 历史读取上限）。</summary>
    public int MaxResults { get; set; } = 60;

    /// <summary>
    /// 对外可访问的基础地址，用于把 /api/studio/* 相对地址拼成完整 URL（MCP 跨机场景）。
    /// 留空则返回相对地址（同机 WebUI 够用）。
    /// </summary>
    public string PublicBaseUrl { get; set; } = "";

    /// <summary>提交/执行生成任务时，若目标服务未就绪是否自动拉起（默认开启）。</summary>
    public bool AutoStartServices { get; set; } = true;

    /// <summary>按需启动后等待服务就绪的秒数（默认 10 分钟；ComfyUI :8189 冷加载可能超过 4 分钟）。</summary>
    public int AutoStartWaitSeconds { get; set; } = 600;
}
