namespace Baihua.Contracts.Uplink;

/// <summary>当前绑定状态（传输页是否显示的依据之一）。</summary>
public class UplinkStatusDto
{
    public bool Bound { get; set; }
    public string Endpoint { get; set; } = "";
    public string SourceId { get; set; } = "";
    public string SourceName { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public List<string> Industries { get; set; } = new();
    public string? VaultName { get; set; }
    public bool AllowOverwrite { get; set; }
    public bool AllowDelete { get; set; }
    public DateTime? PairedAt { get; set; }
    public DateTime? LastVerifiedAt { get; set; }
    public string LastError { get; set; } = "";
}

/// <summary>绑定请求（仅本机管理员可调用）。</summary>
public class UplinkPairRequestDto
{
    public string Endpoint { get; set; } = "";
    public string Code { get; set; } = "";
    public string Industry { get; set; } = "";
    public string? VaultName { get; set; }
}

/// <summary>可上行的知识库。</summary>
public class UplinkVaultCandidateDto
{
    public string VaultId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Industry { get; set; } = "";
    public int NoteCount { get; set; }
    public DateTime? LastTransferAt { get; set; }
    public string LastResult { get; set; } = "";
}

/// <summary>创建传输任务。</summary>
public class UplinkTransferRequestDto
{
    public string VaultId { get; set; } = "";
    public string Mode { get; set; } = "merge";
    public bool Overwrite { get; set; }
}

/// <summary>任务进度 / 结果。</summary>
public class UplinkTransferJobDto
{
    public string JobId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Phase { get; set; } = "";
    public string VaultName { get; set; } = "";
    public string Mode { get; set; } = "";
    public bool Overwrite { get; set; }
    public int Total { get; set; }
    public int Sent { get; set; }
    public int Created { get; set; }
    public int Updated { get; set; }
    public int Skipped { get; set; }
    public int Conflicts { get; set; }
    public long Bytes { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string Error { get; set; } = "";
    public List<UplinkConflictDto> ConflictList { get; set; } = new();
}

/// <summary>冲突项。</summary>
public class UplinkConflictDto
{
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";
}

// ---------------- 与花阁之间的协议（camelCase，客户端按 Web 默认序列化） -------------

public sealed class HgPairRequest
{
    public string PairCode { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string Platform { get; set; } = "";
}

public sealed class HgPairResponse
{
    public string SourceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public List<string> Industries { get; set; } = new();
    public string? VaultName { get; set; }
    public bool AllowOverwrite { get; set; }
    public bool AllowDelete { get; set; }
}

public sealed class HgPingResponse
{
    public string SourceName { get; set; } = "";
    public List<string> Industries { get; set; } = new();
    public string? VaultName { get; set; }
    public bool AllowOverwrite { get; set; }
    public bool AllowDelete { get; set; }
    public DateTime ServerTime { get; set; }
}

public sealed class HgPlanItem
{
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";
}

public sealed class HgSessionLimits
{
    public long MaxNoteBytes { get; set; }
    public long MaxBatchBytes { get; set; }
    public long MaxTotalBytes { get; set; }
    public int MaxNotes { get; set; }
    public int MaxBatchItems { get; set; } = 50;
}

public sealed class HgSessionResponse
{
    public string SessionId { get; set; } = "";
    public string SessionToken { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public HgSessionLimits Limits { get; set; } = new();
    public List<HgPlanItem> Need { get; set; } = new();
    public List<HgPlanItem> Skipped { get; set; } = new();
    public List<HgPlanItem> Conflicts { get; set; } = new();
}

public sealed class HgManifestItem
{
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
}

public sealed class HgManifest
{
    public string Industry { get; set; } = "";
    public string VaultName { get; set; } = "";
    public long TotalBytes { get; set; }
    public string ManifestHash { get; set; } = "";
    public List<HgManifestItem> Items { get; set; } = new();
}

public sealed class HgVaultTarget
{
    public string Industry { get; set; } = "";
    public string Name { get; set; } = "";
}

public sealed class HgSessionRequest
{
    public HgVaultTarget Vault { get; set; } = new();
    public string Mode { get; set; } = "merge";
    public bool Overwrite { get; set; }
    public HgManifest Manifest { get; set; } = new();
}

public sealed class HgBatchItem
{
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Content { get; set; } = "";
}

public sealed class HgBatchRequest
{
    public List<HgBatchItem> Items { get; set; } = new();
}

public sealed class HgBatchReject
{
    public string Path { get; set; } = "";
    public string Code { get; set; } = "";
}

public sealed class HgBatchResponse
{
    public int Accepted { get; set; }
    public List<HgBatchReject> Rejected { get; set; } = new();
}

public sealed class HgCommitRequest
{
    public string ManifestHash { get; set; } = "";
}

public sealed class HgCommitResponse
{
    public string VaultId { get; set; } = "";
    public int Created { get; set; }
    public int Updated { get; set; }
    public int Skipped { get; set; }
    public int Deleted { get; set; }
    public int Conflicts { get; set; }
    public long Bytes { get; set; }
    public long DurationMs { get; set; }
}
