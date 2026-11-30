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

    public const string DefaultNegative = "低清晰度，模糊，过曝，噪点，畸形，多余肢体，文字，水印，签名，边框";

    public ComfyStudioWorkflows(ILogger<ComfyStudioWorkflows> logger, IOptions<ComfyStudioOptions> options)
    {
        _logger = logger;
        _options = options.Value;
        ResourceDirectory = ResolveResourceDir(_options);
    }

    public IReadOnlyDictionary<string, string> WorkflowFiles { get; } = new Dictionary<string, string>
    {
        ["text2image"] = "qwen21-turbo-ov.json",
        ["edit"] = "flux-kontext-edit.json",
        ["t2v"] = "wan21-t2v.json",
        ["i2v"] = "wan22-i2v.json"
    };

    /// <summary>构造工作流；返回工作流与应提交到的 ComfyUI 地址键（ov / main）。</summary>
    public (Dictionary<string, object> Workflow, string Endpoint) Build(string kind, StudioGenerateParams p)
    {
        var workflow = kind switch
        {
            "text2image" => BuildText2Image(p),
            "edit" => BuildEdit(p),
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
        var dim = Clamp(int.TryParse(p.Size, out var parsed) ? parsed : null, 384, 768, 512);
        SetInput(wf, "1", "width", dim);
        SetInput(wf, "1", "height", dim);
        SetInput(wf, "2", "text", p.Prompt);
        SetInput(wf, "3", "text", string.IsNullOrWhiteSpace(p.Negative) ? DefaultNegative : p.Negative!);
        SetInput(wf, "4", "seed", p.Seed ?? 0);
        SetInput(wf, "4", "steps", Clamp(p.Steps, 1, 16, 8));
        return wf;
    }

    private Dictionary<string, object> BuildEdit(StudioGenerateParams p)
    {
        if (p.ImageName is null) throw new InvalidOperationException("图生图需要上传图片");
        var wf = Load("edit");
        SetInput(wf, "4", "image", p.ImageName);
        SetInput(wf, "7", "text", p.Prompt);
        SetInput(wf, "9", "guidance", ClampDouble(p.Guidance, 1.0, 5.0, 2.5));
        SetInput(wf, "11", "seed", p.Seed ?? 0);
        SetInput(wf, "11", "steps", Clamp(p.Steps, 1, 40, 20));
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
        if (p.ImageName is null) throw new InvalidOperationException("图生视频需要上传起始图片");
        var wf = Load("i2v");
        var length = Clamp(p.Seconds, 2, 3, 3) * 16 + 1;
        SetInput(wf, "5", "text", p.Prompt);
        SetInput(wf, "6", "text", string.IsNullOrWhiteSpace(p.Negative) ? DefaultNegative : p.Negative!);
        SetInput(wf, "8", "image", p.ImageName);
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

/// <summary>一次生成请求的可选参数（由 Controller DTO 转换而来）。</summary>
public sealed record StudioGenerateParams(
    string Prompt,
    string? Negative,
    string? Size,
    int? Seconds,
    double? Guidance,
    int? Steps,
    int? Seed,
    string? ImageName);
