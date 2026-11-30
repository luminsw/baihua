namespace Baihua.Contracts.Draw;

/// <summary>服务面板上的一张卡（一个后端实例）。同一实例可能对应多个能力（:8189 = 图生图/视频生成）。</summary>
public sealed class StudioServiceView
{
    /// <summary>启停用的服务 key（同实例取第一个，例如 :8189 → edit）。</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>展示名（多个能力合并，例如「图生图 / 视频生成」）。</summary>
    public string Label { get; init; } = string.Empty;

    public int Port { get; init; }
    public bool Ready { get; init; }
    public string Group { get; init; } = string.Empty;

    /// <summary>该实例覆盖的全部服务 key（edit、video）。</summary>
    public IReadOnlyList<string> Keys { get; init; } = Array.Empty<string>();
}

/// <summary>
/// 服务面板的提示逻辑（纯函数，便于单测；WebUI 与 MCP 客户端共用）。
/// 目前两件事：① 把同一实例的能力合并成一张卡；② GPU OOM 之后建议停掉哪些服务。
/// </summary>
public static class StudioServiceHints
{
    /// <summary>
    /// 按后端实例（<see cref="StudioServiceStatusDto.Group"/>，缺省用 key）合并服务卡片：
    /// 「图生图」和「视频生成」都是同一个 ComfyUI :8189，合成一张卡、一个启停按钮，
    /// 避免用户看到两个按钮会互相影响（实机反馈的"串台"）。
    /// </summary>
    public static List<StudioServiceView> BuildViews(IEnumerable<StudioServiceStatusDto>? services)
    {
        if (services == null) return new List<StudioServiceView>();

        return services
            .GroupBy(s => string.IsNullOrEmpty(s.Group) ? s.Key : s.Group, StringComparer.Ordinal)
            .Select(g =>
            {
                var first = g.First();
                var labels = g.Select(s => s.Label).Where(l => !string.IsNullOrWhiteSpace(l)).Distinct().ToList();
                return new StudioServiceView
                {
                    Key = first.Key,
                    Label = labels.Count == 0 ? first.Key : string.Join(" / ", labels),
                    Port = first.Port,
                    Ready = g.Any(s => s.Ready),
                    Group = g.Key,
                    Keys = g.Select(s => s.Key).ToList()
                };
            })
            .ToList();
    }

    /// <summary>
    /// OOM 后建议停掉的服务：只看当前**就绪**的，且要排除出错任务自己用的那个实例。
    ///
    /// 之所以按 <see cref="StudioServiceStatusDto.Group"/>（而不是 key）排除：
    /// 「图生图」和「视频生成」是同一个 ComfyUI :8189，若把它们当"别的服务"建议停掉，
    /// 既没释放新的显存，还会把用户刚用的服务杀掉、没法重试。
    /// 同一实例的兄弟项最后也只保留一张卡（避免出现两个"停掉 :8189"）。
    /// </summary>
    public static List<StudioServiceStatusDto> SuggestStops(
        IEnumerable<StudioServiceStatusDto>? services,
        IEnumerable<StudioCapabilityDto>? capabilities,
        string? taskKind)
    {
        var ready = services?.Where(s => s.Ready).ToList() ?? new List<StudioServiceStatusDto>();
        if (ready.Count == 0) return ready;

        var taskService = capabilities?.FirstOrDefault(c => c.Kind == taskKind)?.Service;
        var ownGroup = taskService == null ? null : ready.FirstOrDefault(s => s.Key == taskService)?.Group;

        if (!string.IsNullOrEmpty(ownGroup))
            ready = ready.Where(s => !string.Equals(s.Group, ownGroup, StringComparison.Ordinal)).ToList();

        // 同一实例只留一张卡（:8189 → 图生图/视频生成 只提示一次）
        return ready
            .GroupBy(s => string.IsNullOrEmpty(s.Group) ? s.Key : s.Group, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
    }
}
