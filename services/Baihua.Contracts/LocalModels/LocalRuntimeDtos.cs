namespace Baihua.Contracts.LocalModels;

/// <summary>
/// 本地推理服务（bh 托管的 mlx / mlx-vlm 运行时）状态：供 WebUI「本地模型」页启停按钮展示。
/// </summary>
public class LocalRuntimeStatusDto
{
    /// <summary>服务标识：mlx（文本）/ mlx-vlm（视觉）。</summary>
    public string Id { get; set; } = "";

    /// <summary>页面展示名称。</summary>
    public string Label { get; set; } = "";

    /// <summary>一句话说明（用途 / 对应 bh 命令）。</summary>
    public string Description { get; set; } = "";

    /// <summary>服务端口。</summary>
    public int Port { get; set; }

    /// <summary>当前平台是否支持（仅 macOS Apple Silicon 支持 MLX）。</summary>
    public bool Supported { get; set; }

    /// <summary>服务是否已就绪（端口探测成功）。</summary>
    public bool Running { get; set; }

    /// <summary>是否已安装（venv 存在）。</summary>
    public bool Installed { get; set; }

    /// <summary>是否有启停任务正在执行（后台启停中）。</summary>
    public bool Busy { get; set; }

    /// <summary>当前模型 ID（读 bh 写入的模型文件，未安装时可能为空）。</summary>
    public string? Model { get; set; }

    /// <summary>OpenAI 兼容端点（http://127.0.0.1:端口/v1）。</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>最近一次启停任务的消息/失败原因。</summary>
    public string? Message { get; set; }
}

/// <summary>本地推理服务启停操作结果。</summary>
public class LocalRuntimeActionDto
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}
