namespace Baihua.Contracts.OpenWebUi;

/// <summary>Open WebUI 服务状态（AI 对话入口页的启停按钮用）。</summary>
public class OpenWebUiRuntimeStatusDto
{
    /// <summary>本机 8080 上的 Open WebUI 当前是否可访问。</summary>
    public bool Running { get; set; }

    /// <summary>是否正在执行一次 start/stop 操作（页面轮询到结束）。</summary>
    public bool Busy { get; set; }

    /// <summary>是否找得到 bh CLI；找不到时不能从页面启停（仍可打开已手工部署的实例）。</summary>
    public bool Available { get; set; }

    public int Port { get; set; }

    /// <summary>最近一次启停操作的消息（失败原因等）。</summary>
    public string? Message { get; set; }
}

/// <summary>Open WebUI 启停操作结果。</summary>
public class OpenWebUiRuntimeActionDto
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}
