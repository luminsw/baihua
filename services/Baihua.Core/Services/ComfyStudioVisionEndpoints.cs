using System.Net;

namespace Baihua.Core.Services;

/// <summary>appsettings 中 ComfyStudio:VisionEndpoints 的一项配置。</summary>
public sealed class VisionEndpointOption
{
    /// <summary>端点标识（也用作工作台状态里的服务分组，如 mlx-vlm / ovms）。</summary>
    public string Id { get; set; } = "";

    /// <summary>展示名（日志与错误提示用，缺省用 Id）。</summary>
    public string Label { get; set; } = "";

    /// <summary>OpenAI 兼容服务根地址（不带 /v1；带 /v1 也可兼容）。</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>请求体里的 model 字段。</summary>
    public string Model { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>适用平台（macos / windows / linux；留空或 * 表示全部）。</summary>
    public List<string> Platforms { get; set; } = new();

    /// <summary>数字越小越优先，失败时按顺序回退。</summary>
    public int Priority { get; set; } = 100;

    /// <summary>
    /// 后端托管的本地运行时：ovms（Intel OpenVINO Model Server）/ mlx-vlm（Apple Silicon MLX）。
    /// 留空或 external 表示外部/OpenAI 兼容进程，由用户或系统服务手工管理，后端不自动启停。
    /// 其它推理后端（vLLM、TensorRT-LLM、llama.cpp server、ROCm 等）只要暴露 OpenAI 兼容接口，
    /// 填 BaseUrl/Model 并把 Runtime 留空或 external 即可被调用，无需后端启停。
    /// </summary>
    public string Runtime { get; set; } = "";

    /// <summary>可选 Bearer Token（远程 OpenAI 兼容服务）。</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>端点级超时（分钟）；0 表示沿用 ComfyStudio:VisionTimeoutMinutes。</summary>
    public int TimeoutMinutes { get; set; }
}

/// <summary>解析后的视觉端点（运行时路由与探测使用）。</summary>
public sealed record VisionEndpoint(
    string Id,
    string Label,
    string BaseUrl,
    string Model,
    int Priority,
    TimeSpan Timeout,
    string Runtime,
    string ApiKey,
    bool IsLocal)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Label) ? Id : Label;

    public string Target => $"{DisplayName}（{BaseUrl}，模型 {Model}）";

    public int? TryGetPort()
        => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri.Port : null;

    /// <summary>兼容 BaseUrl 是否自带 /v1 的两种写法，返回追加 tail 后的相对路径。</summary>
    public string RelativePath(string tail)
    {
        var path = Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            ? uri.AbsolutePath.TrimEnd('/')
            : "";
        return path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? tail.TrimStart('/')
            : "v1/" + tail.TrimStart('/');
    }
}

/// <summary>一次视觉识别结果及实际命中的端点（回退后方便日志与错误定位）。</summary>
public sealed record VisionDescribeResult(string Text, VisionEndpoint Endpoint);

/// <summary>
/// 视觉端点解析：按当前操作系统筛选 VisionEndpoints 并按 Priority 排序，调用失败自动回退。
/// 协议为 OpenAI 兼容 /v1/chat/completions，与推理后端厂商无关：vLLM、TensorRT-LLM、
/// llama.cpp server、ROCm、本地 oMLX 等只要暴露兼容接口即可填入。
/// 未配置 VisionEndpoints 时由 OvmsUrl / MlxVisionUrl 推导默认端点：
/// macOS 优先本地 MLX-VLM(:8011) 再回退 OVMS(:8000)，Windows/Linux 只用 OVMS。
/// </summary>
public static class VisionEndpointResolver
{
    public const string RuntimeOvms = "ovms";
    public const string RuntimeMlxVlm = "mlx-vlm";

    /// <summary>外部/OpenAI 兼容进程：不由后端启停，仅参与探测与调用。</summary>
    public const string RuntimeExternal = "external";

    /// <summary>
    /// 判断该运行时是否由后端通过 bh CLI 托管启停。仅 ovms / mlx-vlm 为托管运行时；
    /// external、留空及其它未知值均视为外部管理端点，后端只调用、不拉起或停止进程。
    /// </summary>
    public static bool IsManagedRuntime(string? runtime)
    {
        var value = (runtime ?? "").Trim().ToLowerInvariant();
        return value is RuntimeOvms or RuntimeMlxVlm;
    }

    public static string CurrentPlatform =>
        OperatingSystem.IsMacOS() ? "macos" :
        OperatingSystem.IsWindows() ? "windows" :
        OperatingSystem.IsLinux() ? "linux" : "unknown";

    public static List<VisionEndpoint> Resolve(ComfyStudioOptions options)
        => Resolve(options, CurrentPlatform);

    public static List<VisionEndpoint> Resolve(ComfyStudioOptions options, string platform)
    {
        ArgumentNullException.ThrowIfNull(options);
        var current = NormalizePlatform(platform);
        var defaultTimeout = TimeSpan.FromMinutes(Math.Max(0.01, options.VisionTimeoutMinutes));

        var configured = options.VisionEndpoints?.Where(e => e != null).ToList() ?? new();
        if (configured.Count > 0)
        {
            var matched = new List<(VisionEndpoint Endpoint, int Index)>();
            for (var i = 0; i < configured.Count; i++)
            {
                var item = configured[i]!;
                if (!item.Enabled || !MatchesPlatform(item.Platforms, current)) continue;
                var baseUrl = NormalizeBaseUrl(item.BaseUrl, item.Id);
                var model = (item.Model ?? "").Trim();
                if (baseUrl.Length == 0 || model.Length == 0) continue;
                matched.Add((ToEndpoint(item, baseUrl, model, defaultTimeout, i), i));
            }
            if (matched.Count == 0)
                throw new InvalidOperationException(
                    $"ComfyStudio:VisionEndpoints 中没有适用于当前平台（{current}）的可用视觉端点，请检查 Enabled / Platforms / BaseUrl / Model");

            return matched
                .OrderBy(x => x.Endpoint.Priority)
                .ThenBy(x => x.Index)
                .Select(x => x.Endpoint)
                .ToList();
        }

        var defaults = new List<VisionEndpoint>();
        if (current == "macos")
        {
            var mlxUrl = NormalizeBaseUrl(options.MlxVisionUrl, "mlx-vlm");
            var mlxModel = (options.MlxVisionModel ?? "").Trim();
            if (mlxUrl.Length > 0 && mlxModel.Length > 0)
                defaults.Add(new VisionEndpoint(
                    "mlx-vlm", "MLX 视觉模型", mlxUrl, mlxModel, 10, defaultTimeout,
                    RuntimeMlxVlm, "", IsLocalUrl(mlxUrl)));
        }

        var ovmsUrl = NormalizeBaseUrl(options.OvmsUrl, "ovms");
        var ovmsModel = (options.VisionModel ?? "").Trim();
        if (ovmsUrl.Length > 0 && ovmsModel.Length > 0)
            defaults.Add(new VisionEndpoint(
                "ovms", "OVMS", ovmsUrl, ovmsModel, 20, defaultTimeout,
                RuntimeOvms, "", IsLocalUrl(ovmsUrl)));

        if (defaults.Count == 0)
            throw new InvalidOperationException(
                $"未配置可用的视觉端点：请设置 ComfyStudio:MlxVisionUrl/VisionModel（macOS）、ComfyStudio:OvmsUrl/VisionModel 或 ComfyStudio:VisionEndpoints");

        return defaults.OrderBy(e => e.Priority).ToList();
    }

    public static bool MatchesPlatform(IEnumerable<string>? platforms, string platform)
    {
        if (platforms == null) return true;
        var normalized = platforms
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizePlatform)
            .ToList();
        if (normalized.Count == 0) return true;
        if (normalized.Any(p => p is "*" or "any" or "all")) return true;
        var current = NormalizePlatform(platform);
        return normalized.Any(p => string.Equals(p, current, StringComparison.Ordinal));
    }

    public static string NormalizePlatform(string? raw)
    {
        var value = (raw ?? "").Trim().ToLowerInvariant();
        return value switch
        {
            "macos" or "mac" or "osx" or "darwin" => "macos",
            "windows" or "win" or "win32" or "win64" => "windows",
            "linux" => "linux",
            _ => value
        };
    }

    private static VisionEndpoint ToEndpoint(
        VisionEndpointOption item,
        string baseUrl,
        string model,
        TimeSpan defaultTimeout,
        int index)
    {
        var runtime = NormalizeRuntime(item.Runtime, item.Id);
        var id = !string.IsNullOrWhiteSpace(item.Id)
            ? item.Id.Trim()
            : runtime.Length > 0 ? runtime : $"vision-{index + 1}";
        var label = !string.IsNullOrWhiteSpace(item.Label) ? item.Label.Trim() : id;
        var timeout = item.TimeoutMinutes > 0
            ? TimeSpan.FromMinutes(Math.Max(0.01, item.TimeoutMinutes))
            : defaultTimeout;
        return new VisionEndpoint(
            id, label, baseUrl, model, item.Priority, timeout, runtime,
            (item.ApiKey ?? "").Trim(), IsLocalUrl(baseUrl));
    }

    private static string NormalizeRuntime(string? runtime, string? id)
    {
        var value = (runtime ?? "").Trim().ToLowerInvariant();
        if (value.Length > 0) return NormalizeRuntimeAlias(value);
        return (id ?? "").Trim().ToLowerInvariant() switch
        {
            "mlx" or "mlx-vlm" => RuntimeMlxVlm,
            "ovms" => RuntimeOvms,
            "external" => RuntimeExternal,
            _ => ""
        };
    }

    private static string NormalizeRuntimeAlias(string value) => value switch
    {
        "mlx" or "mlx-vlm" => RuntimeMlxVlm,
        "ovms" => RuntimeOvms,
        "external" or "openai" or "openai-compatible" or "openai-compat" => RuntimeExternal,
        _ => value
    };

    private static string NormalizeBaseUrl(string? raw, string? id)
    {
        var text = (raw ?? "").Trim().TrimEnd('/');
        if (text.Length == 0) return "";
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                $"ComfyStudio 视觉端点 {id} 的 BaseUrl 无效（需为 http/https 地址）: {raw}");
        }
        return text;
    }

    private static bool IsLocalUrl(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.IsLoopback) return true;
        if (IPAddress.TryParse(uri.Host, out var address)) return IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any);
        return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
    }
}
