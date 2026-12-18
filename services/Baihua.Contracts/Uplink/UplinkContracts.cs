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

    /// <summary>只传这些笔记路径（用于单篇覆盖重传）；为空表示整库。</summary>
    public List<string>? OnlyPaths { get; set; }
}

/// <summary>任务进度 / 结果。</summary>
public class UplinkTransferJobDto
{
    public string JobId { get; set; } = "";
    public string Status { get; set; } = "";
    public string Phase { get; set; } = "";
    public string VaultId { get; set; } = "";
    public string VaultName { get; set; } = "";
    public string Mode { get; set; } = "";
    public bool Overwrite { get; set; }
    public int Total { get; set; }
    public int Sent { get; set; }
    public int Created { get; set; }
    public int Updated { get; set; }
    public int Skipped { get; set; }
    public int Conflicts { get; set; }

    /// <summary>本地未上传的笔记数（空文件/超上限/读取失败），与云端冲突分开统计</summary>
    public int LocalSkipped { get; set; }

    /// <summary>命中忽略清单、本次未纳入传输的笔记数</summary>
    public int Ignored { get; set; }

    public long Bytes { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string Error { get; set; } = "";
    public List<UplinkConflictDto> ConflictList { get; set; } = new();

    /// <summary>本地跳过明细（Kind=localSkip）</summary>
    public List<UplinkConflictDto> LocalSkipList { get; set; } = new();
}

/// <summary>冲突项。</summary>
public class UplinkConflictDto
{
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";

    /// <summary>conflict（云端冲突）/ localSkip（本地未上传）；旧记录缺省视为 conflict</summary>
    public string Kind { get; set; } = "conflict";
}

/// <summary>冲突详情：本地与云端两端正文，供管理员对比后决定覆盖或忽略。</summary>
public class UplinkConflictDetailDto
{
    public string Path { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? LocalContent { get; set; }
    public string? LocalSha256 { get; set; }
    public string? RemoteContent { get; set; }
    public string? RemoteSha256 { get; set; }
    public string? RemoteTitle { get; set; }
    public string? RemoteUpdatedAt { get; set; }
}

/// <summary>忽略一篇笔记的请求。</summary>
public class UplinkIgnoreRequestDto
{
    public string Path { get; set; } = "";
}

/// <summary>花阁侧一篇笔记的只读内容（签名读取）。</summary>
public class UplinkRemoteNoteDto
{
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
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
