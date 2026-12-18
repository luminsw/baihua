namespace Baihua.Data.Entities;

/// <summary>
/// 上行目标：已绑定到一个花阁来源（一台家庭服务器通常只绑一个）。
/// 私钥以 AES-GCM 加密后落库，任何接口都不回显明文。
/// </summary>
public class UplinkTarget
{
    public int Id { get; set; }

    /// <summary>花阁返回的来源 ID（ul_ 前缀）</summary>
    public string SourceId { get; set; } = "";

    public string SourceName { get; set; } = "";

    /// <summary>花阁地址（如 https://www.shzhengji.com）</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>绑定时选择的行业</summary>
    public string Industry { get; set; } = "";

    /// <summary>花阁为该来源开放的行业（逗号分隔）</summary>
    public string IndustriesCsv { get; set; } = "";

    /// <summary>花阁是否允许覆盖云端已有笔记</summary>
    public bool AllowOverwrite { get; set; }

    /// <summary>花阁是否允许镜像删除</summary>
    public bool AllowDelete { get; set; }

    /// <summary>绑定时确定的知识库名（为空表示沿用百花库名）</summary>
    public string VaultName { get; set; } = "";

    /// <summary>P-256 私钥（PKCS8，AES-GCM 加密后的字符串）</summary>
    public string PrivateKeyEncrypted { get; set; } = "";

    public string PublicKeyFingerprint { get; set; } = "";

    /// <summary>active / disabled</summary>
    public string Status { get; set; } = "active";

    public DateTime PairedAt { get; set; }

    public DateTime? LastVerifiedAt { get; set; }

    public string LastError { get; set; } = "";
}
