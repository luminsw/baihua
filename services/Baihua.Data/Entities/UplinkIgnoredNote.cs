namespace Baihua.Data.Entities;

/// <summary>
/// 上行时忽略的笔记（按知识库 + 笔记路径）。命中后不进入清单，也不算冲突。
/// </summary>
public class UplinkIgnoredNote
{
    public int Id { get; set; }

    public string VaultId { get; set; } = "";

    /// <summary>笔记相对路径（不带 notes/ 前缀与 .md 后缀）</summary>
    public string NotePath { get; set; } = "";

    public DateTime CreatedAt { get; set; }
}
