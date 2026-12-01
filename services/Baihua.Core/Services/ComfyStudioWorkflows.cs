using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Baihua.Core.Services;

/// <summary> 加载 studio 的 API 工作流 JSON，按能力注入主参数。
/// 工作流模板来自 Baihua.Core/ComfyStudio/workflows，随程序集一起发布。
/// </summary>
public sealed class ComfyStudioWorkflows
{
    private readonly ComfyStudioOptions _options;
    private readonly ILogger<ComfyStudioWorkflows> _logger;

    /// <summary>实际使用的资源目录（供服务读取 presets.json）。</summary>
    public string ResourceDirectory { get; }
    private readonly Dictionary<string, JsonDocument> _cache = new();
    private readonly object _cacheLock = new();

    /// <summary>
    /// 通用负面提示词。注意：文生图 Turbo 在 cfg=1 下不做负向预测，负面词实际影响很小，
    /// 画质主要靠正向描述+分辨率（见 <see cref="Text2ImageQualitySuffix"/>）；此词表只作兜底。
    /// </summary>
    public const string DefaultNegative = "低清晰度，模糊，失焦，噪点，过曝，暗部死黑，色彩溢出，塑料质感，人体比例失衡，肢体扭曲，多余肢体，手指畸形，多指，缺指，文字，水印，签名，边框";

    /// <summary>
    /// 文生图短提示词的通用画质后缀。2026-12-01 A/B 实测："道祖老子登临老君山，仙气飘飘"
    /// 直接提交只出普通山景（人物缺席），补这一句后老子、云海、霞光都能正确出现。
    /// </summary>
    public const string Text2ImageQualitySuffix =
        "，主体清晰突出，电影级构图与光影，细腻纹理，超高清细节，8K，杰作，氛围感强";

    /// <summary>
    /// 对短提示词补充画质描述。已写足细节（≥60 字）或自带画质词的不重复追加，
    /// 避免覆盖用户自己指定的画风（例如水墨/油画）。
    /// </summary>
    public static string EnhanceText2ImagePrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return prompt;
        if (prompt.Length >= 60) return prompt;
        if (prompt.Contains("8K", StringComparison.OrdinalIgnoreCase) ||
            prompt.Contains("杰作", StringComparison.Ordinal) ||
            prompt.Contains("电影级", StringComparison.Ordinal)) return prompt;
        return prompt.TrimEnd('，', '。', ',', '.') + Text2ImageQualitySuffix;
    }

    public ComfyStudioWorkflows(ILogger<ComfyStudioWorkflows> logger, IOptions<ComfyStudioOptions> options)
    {
        _logger = logger;
        _options = options.Value;
        ResourceDirectory = ResolveResourceDir(_options);
    }

    public IReadOnlyDictionary<string, string> WorkflowFiles { get; } = new Dictionary<string, string>
    {
        ["text2image"] = "qwen21-turbo-ov.json",
        ["edit"] = "qwen-image-edit.json",
        ["edit-flux"] = "flux-kontext-edit.json",
        ["t2v"] = "wan21-t2v.json",
        ["i2v"] = "wan22-i2v.json"
    };

    /// <summary>图生图模型标识（大小写不敏感）：qwen=原生中文/大内存，flux=英文/省内存。</summary>
    public static bool IsFluxModel(string? model) =>
        string.Equals(model, "flux", StringComparison.OrdinalIgnoreCase);

    /// <summary>构造工作流；返回工作流与应提交到的 ComfyUI 地址键（ov / main）。</summary>
    public (Dictionary<string, object> Workflow, string Endpoint) Build(string kind, StudioGenerateParams p)
    {
        var workflow = kind switch
        {
            "text2image" => BuildText2Image(p),
            "edit" => IsFluxModel(p.Model) ? BuildFluxEdit(p) : BuildQwenEdit(p),
            "t2v" => BuildT2v(p),
            "i2v" => BuildI2v(p),
            _ => throw new InvalidOperationException($"不支持的能力: {kind}")
        };
        return (workflow, EndpointFor(kind));
    }

    /// <summary>能力 → ComfyUI 端点键（ov = :8188 文生图；main = :8189 图生图/视频）。</summary>
    public static string EndpointFor(string kind) => kind switch
    {
        "text2image" => OvEndpoint,
        "edit" or "t2v" or "i2v" => MainEndpoint,
        _ => throw new InvalidOperationException($"不支持的能力: {kind}")
    };

    public const string OvEndpoint = "ov";
    public const string MainEndpoint = "main";

    private Dictionary<string, object> BuildText2Image(StudioGenerateParams p)
    {
        var wf = Load("text2image");
        // 默认 768：512 下细节明显不足（2026-12-01 实测同一提示词 512→768 建筑/纹理显著改善）。
        var dim = AlignTo16(Clamp(int.TryParse(p.Size, out var parsed) ? parsed : null, 384, 768, 768));
        SetInput(wf, "1", "width", dim);
        SetInput(wf, "1", "height", dim);
        SetInput(wf, "2", "text", p.Prompt);
        SetInput(wf, "3", "text", string.IsNullOrWhiteSpace(p.Negative) ? DefaultNegative : p.Negative!);
        SetInput(wf, "4", "seed", p.Seed ?? 0);
        // Turbo 节点只接受官方固定的 8 步 sigma schedule（object_info 的 steps 选项只有 [8]），
        // 传别的值 ComfyUI 会直接校验失败，所以这里不再让用户参数改写。
        SetInput(wf, "4", "steps", 8);
        return wf;
    }

    /// <summary>
    /// 图生图：Qwen-Image-Edit 2509（原生中文，文本编码器 qwen_2.5_vl_7b 直接理解中文指令）。
    /// 取代原来的 FLUX.1 Kontext（T5/CLIP 只认英文，必须英译且偶发半截导致原图直出）。
    ///
    /// 节点约定见 qwen-image-edit.json：4/5=主图加载与降采样，6=VAEEncode（从参考图得到 latent），
    /// 7=TextEncodeQwenImageEditPlus（中文 prompt + 最多 3 张参考图），9=KSampler，10=VAEDecode，
    /// 12=LoraLoaderModelOnly（Lightning 8 步蒸馏 LoRA，模型从节点 1 接入）。
    /// 参考图控制张数由 Controller 限制（最多 3 张），这里多出来的按 1-3 塞进 image1/2/3。
    /// </summary>
    private Dictionary<string, object> BuildQwenEdit(StudioGenerateParams p)
    {
        if (p.ImageNames.Count == 0) throw new InvalidOperationException("图生图需要上传图片");
        var wf = Load("edit");

        // 输出尺寸：降采样与显存平衡。对齐到 8 的倍数保证 VAE 整除（节点 5 缩放参考图，
        // 节点 6 VAEEncode 从缩放后的图得到 latent，输出尺寸自然跟随参考图）。
        var side = AlignTo16(Clamp(_options.EditImageMaxSide, 384, 1280, 768));
        SetInput(wf, "5", "largest_size", side);

        SetInput(wf, "4", "image", p.ImageNames[0]);
        // 中文 prompt 直接进 Qwen-VL 编码器，无需英译
        SetInput(wf, "7", "prompt", p.Prompt);
        SetInput(wf, "9", "seed", p.Seed ?? 0);
        // Lightning 8 步蒸馏 LoRA（节点 12）配 8 步 / cfg 1.0；原版 2509 官方要 20 步 / cfg 2.5，
        // 本机 16GB 显存分块换入太慢，故用蒸馏版。步数仍允许 4-16 由用户微调。
        SetInput(wf, "9", "steps", Clamp(p.Steps, 4, 16, 8));

        // 多参考图：TextEncodeQwenImageEditPlus 原生接受 image1/image2/image3。
        for (var i = 1; i < p.ImageNames.Count && i <= 2; i++)
        {
            var n = 100 + i * 10; // 110, 120 ... 与模板节点号（1-11）不冲突
            var load = n.ToString();
            var scale = (n + 1).ToString();
            wf[load] = new Dictionary<string, object>
            {
                ["class_type"] = "LoadImage",
                ["inputs"] = new Dictionary<string, object> { ["image"] = p.ImageNames[i] }
            };
            wf[scale] = new Dictionary<string, object>
            {
                ["class_type"] = "ImageScaleToMaxDimension",
                ["inputs"] = new Dictionary<string, object>
                {
                    ["image"] = new object[] { load, 0 },
                    ["upscale_method"] = "area",
                    ["largest_size"] = side
                }
            };
            SetInput(wf, "7", $"image{i + 1}", new object[] { scale, 0 });
        }
        return wf;
    }

    /// <summary>
    /// 图生图 FLUX.1 Kontext 路径（省资源）：12GB fp8，双参考图约 2-4 分钟/张，
    /// T5/CLIP 文本编码器只认英文，调用方（ComfyStudioService）会先自动英译再传进来。
    /// 多参考图用 ReferenceLatent 串联，guidance 走 FluxGuidance 节点 9。
    /// </summary>
    private Dictionary<string, object> BuildFluxEdit(StudioGenerateParams p)
    {
        if (p.ImageNames.Count == 0) throw new InvalidOperationException("图生图需要上传图片");
        var wf = Load("edit-flux");
        var maxSide = AlignTo16(Clamp(_options.EditImageMaxSide, 384, 1280, 768));
        SetInput(wf, "5", "largest_size", maxSide);
        SetInput(wf, "4", "image", p.ImageNames[0]);
        SetInput(wf, "7", "text", p.Prompt);
        SetInput(wf, "9", "guidance", ClampDouble(p.Guidance, 1.0, 5.0, 2.5));
        SetInput(wf, "11", "seed", p.Seed ?? 0);
        SetInput(wf, "11", "steps", Clamp(p.Steps, 1, 40, 20));

        // FLUX Kontext 的 ReferenceLatent 可串联多张参考图；第 2/3 张动态加 Load→Scale→Encode→ReferenceLatent。
        var previousRef = "8";
        for (var i = 1; i < p.ImageNames.Count; i++)
        {
            var n = 100 + i * 10;
            var load = n.ToString();
            var scale = (n + 1).ToString();
            var encode = (n + 2).ToString();
            var reference = (n + 3).ToString();
            wf[load] = new Dictionary<string, object>
            {
                ["class_type"] = "LoadImage",
                ["inputs"] = new Dictionary<string, object> { ["image"] = p.ImageNames[i] }
            };
            wf[scale] = new Dictionary<string, object>
            {
                ["class_type"] = "ImageScaleToMaxDimension",
                ["inputs"] = new Dictionary<string, object>
                {
                    ["image"] = new object[] { load, 0 },
                    ["upscale_method"] = "area",
                    ["largest_size"] = maxSide
                }
            };
            wf[encode] = new Dictionary<string, object>
            {
                ["class_type"] = "VAEEncode",
                ["inputs"] = new Dictionary<string, object>
                {
                    ["pixels"] = new object[] { scale, 0 },
                    ["vae"] = new object[] { "3", 0 }
                }
            };
            wf[reference] = new Dictionary<string, object>
            {
                ["class_type"] = "ReferenceLatent",
                ["inputs"] = new Dictionary<string, object>
                {
                    ["conditioning"] = new object[] { previousRef, 0 },
                    ["latent"] = new object[] { encode, 0 }
                }
            };
            previousRef = reference;
        }
        SetInput(wf, "9", "conditioning", new object[] { previousRef, 0 });
        return wf;
    }

    private Dictionary<string, object> BuildT2v(StudioGenerateParams p)
    {
        var wf = Load("t2v");
        var length = Clamp(p.Seconds, 2, 3, 3) * 16 + 1;
        SetInput(wf, "5", "text", p.Prompt);
        SetInput(wf, "6", "text", string.IsNullOrWhiteSpace(p.Negative) ? DefaultNegative : p.Negative!);
        SetInput(wf, "7", "width", 480);
        SetInput(wf, "7", "height", 320);
        SetInput(wf, "7", "length", length);
        SetInput(wf, "8", "seed", p.Seed ?? 42);
        SetInput(wf, "8", "steps", Clamp(p.Steps, 1, 40, 20));
        return wf;
    }

    private Dictionary<string, object> BuildI2v(StudioGenerateParams p)
    {
        if (p.ImageNames.Count == 0) throw new InvalidOperationException("图生视频需要上传起始图片");
        var wf = Load("i2v");
        var length = Clamp(p.Seconds, 2, 3, 3) * 16 + 1;
        SetInput(wf, "5", "text", p.Prompt);
        SetInput(wf, "6", "text", string.IsNullOrWhiteSpace(p.Negative) ? DefaultNegative : p.Negative!);
        SetInput(wf, "8", "image", p.ImageNames[0]);
        SetInput(wf, "7", "width", 480);
        SetInput(wf, "7", "height", 320);
        SetInput(wf, "7", "length", length);
        // 固定 seed=42：规避 Arc XPU 上随机种子造成的块状伪影（见 docs/COMFY_MULTIMODAL.md）
        SetInput(wf, "9", "seed", 42);
        SetInput(wf, "9", "steps", Clamp(p.Steps, 1, 40, 20));
        return wf;
    }

    private Dictionary<string, object> Load(string kind)
    {
        if (!WorkflowFiles.TryGetValue(kind, out var file))
            throw new InvalidOperationException($"未知工作流: {kind}");

        JsonDocument doc;
        lock (_cacheLock)
        {
            if (!_cache.TryGetValue(kind, out doc!))
            {
                var path = Path.Combine(ResourceDirectory, "workflows", file);
                if (!File.Exists(path))
                    throw new FileNotFoundException($"找不到工作流模板: {path}", path);
                doc = JsonDocument.Parse(File.ReadAllText(path));
                _cache[kind] = doc;
            }
        }

        var result = new Dictionary<string, object>();
        foreach (var node in doc.RootElement.EnumerateObject())
        {
            var inputs = new Dictionary<string, object>();
            if (node.Value.TryGetProperty("inputs", out var src))
            {
                foreach (var input in src.EnumerateObject())
                    inputs[input.Name] = ConvertValue(input.Value);
            }
            result[node.Name] = new Dictionary<string, object>
            {
                ["class_type"] = node.Value.TryGetProperty("class_type", out var ct) ? ct.GetString() ?? "" : "",
                ["inputs"] = inputs
            };
        }
        return result;
    }

    private object ConvertValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => ApplyModelOverride(value.GetString() ?? ""),
        JsonValueKind.Number when value.TryGetInt32(out var i) => i,
        JsonValueKind.Number when value.TryGetInt64(out var l) => l,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Array => value.EnumerateArray()
            .Select(ConvertValue)
            .ToArray(),
        JsonValueKind.Object => value.EnumerateObject()
            .ToDictionary(x => x.Name, x => ConvertValue(x.Value)),
        _ => ""
    };

    private string ApplyModelOverride(string value)
    {
        if (_options.ModelOverrides.Count == 0) return value;
        foreach (var (from, to) in _options.ModelOverrides)
            if (string.Equals(value, from, StringComparison.OrdinalIgnoreCase)) return to;
        return value;
    }

    private static void SetInput(Dictionary<string, object> wf, string node, string key, object value)
    {
        if (!wf.TryGetValue(node, out var nodeObj) || nodeObj is not Dictionary<string, object> nodeDict ||
            !nodeDict.TryGetValue("inputs", out var inputsObj) || inputsObj is not Dictionary<string, object> inputs)
            throw new InvalidOperationException($"工作流缺少节点 {node}.inputs.{key}");
        inputs[key] = value;
    }

    private static int Clamp(int? value, int low, int high, int fallback)
    {
        if (value is null) return fallback;
        return Math.Max(low, Math.Min(high, value.Value));
    }

    /// <summary>VAE 8× 下采样 + Flux patchify，尺寸取 16 的倍数避免非整除。</summary>
    private static int AlignTo16(int size) => Math.Max(16, (size / 16) * 16);

    private static double ClampDouble(double? value, double low, double high, double fallback)
    {
        if (value is null) return fallback;
        return Math.Max(low, Math.Min(high, value.Value));
    }

    private static string ResolveResourceDir(ComfyStudioOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.ResourceDirectory) && Directory.Exists(options.ResourceDirectory))
            return options.ResourceDirectory;
        var home = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        if (!string.IsNullOrWhiteSpace(home))
        {
            var candidate = Path.Combine(home, "ComfyStudio");
            if (Directory.Exists(candidate)) return candidate;
        }
        var baseDir = AppContext.BaseDirectory;
        var local = Path.Combine(baseDir, "ComfyStudio");
        if (Directory.Exists(local)) return local;
        // 开发环境：从程序集目录向上找仓库里的源文件
        var dir = new DirectoryInfo(baseDir);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "services", "Baihua.Core", "ComfyStudio");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return local;
    }
}

/// <summary>
/// 一次生成请求的可选参数（由 Controller DTO 转换而来）。
/// ImageNames 为已上传到 ComfyUI 的图片名：图生图可多张参考图（最多 3 张），其余能力只用第 1 张。
/// </summary>
public sealed record StudioGenerateParams(
    string Prompt,
    string? Negative,
    string? Size,
    int? Seconds,
    double? Guidance,
    int? Steps,
    int? Seed,
    IReadOnlyList<string> ImageNames,
    string? Model = null);
