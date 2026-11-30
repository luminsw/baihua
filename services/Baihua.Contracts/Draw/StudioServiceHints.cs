namespace Baihua.Contracts.Draw;

/// <summary>
/// 服务面板的提示逻辑（纯函数，便于单测；WebUI 与 MCP 客户端共用）。
/// 目前只有一件事：GPU OOM 之后，该建议用户停掉哪些服务。
/// </summary>
public static class StudioServiceHints
{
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
