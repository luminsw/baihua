namespace Baihua.Contracts.LocalModels;

/// <summary>本地推理服务偏好设置（按需自动启动，默认关闭）。</summary>
public class LocalRuntimeSettingsDto
{
    /// <summary>请求命中未运行的 MLX / MLX-VLM 时，是否允许自动启动对应服务。</summary>
    public bool AutoStart { get; set; }
}
