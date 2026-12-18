namespace Baihua.Data.Entities;

/// <summary>
/// 一次知识库上行任务（百花 → 花阁）。用于进度展示与历史记录。
/// </summary>
public class UplinkTransfer
{
    public int Id { get; set; }

    /// <summary>任务 ID（对前端暴露）</summary>
    public string JobId { get; set; } = "";

    public string SourceId { get; set; } = "";

    public string VaultId { get; set; } = "";

    public string VaultName { get; set; } = "";

    /// <summary>merge / mirror</summary>
    public string Mode { get; set; } = "merge";

    public bool Overwrite { get; set; }

    /// <summary>queued / running / succeeded / failed / cancelled</summary>
    public string Status { get; set; } = "queued";

    /// <summary>当前阶段说明（“生成清单”“上传 12/30”等）</summary>
    public string Phase { get; set; } = "";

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

    /// <summary>冲突清单（JSON 数组，便于前端展开）</summary>
    public string ConflictsJson { get; set; } = "";
}
