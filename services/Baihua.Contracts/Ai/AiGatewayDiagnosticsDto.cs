namespace Baihua.Contracts.Ai;

public sealed class AiGatewayDiagnosticsDto
{
    public List<AiProviderDiagnosticsDto> Providers { get; set; } = new();
}

public sealed class AiProviderDiagnosticsDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public AiModelTier Tier { get; set; }
    public bool? IsReachable { get; set; }
    public string? ErrorCode { get; set; }

    /// <summary>
    /// 该 Tier2 提供方的地址是否指向本机（回环地址或本机网卡 IP）。
    /// false 表示是局域网其它机器上的算力池/远程推理服务——模型可用 != 本机在跑推理。
    /// 前端据此区分「本机推理」与「局域网算力池」，避免把远程模型误标为本地模型。
    /// </summary>
    public bool IsLocalMachine { get; set; }

    public List<AiModelDiagnosticsDto> Models { get; set; } = new();
}

public sealed class AiModelDiagnosticsDto
{
    public string Id { get; set; } = "";
    public bool IsConfigured { get; set; }
    public bool? IsAvailable { get; set; }
}
