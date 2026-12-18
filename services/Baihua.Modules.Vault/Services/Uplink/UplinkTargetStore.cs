using Baihua.Core.Security;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Vault.Services.Uplink;

/// <summary>已绑定的上行目标（含解密后的私钥，只在内存中短暂存在）。</summary>
public sealed record UplinkBinding(
    int Id,
    string SourceId,
    string SourceName,
    string Endpoint,
    string Industry,
    IReadOnlyList<string> Industries,
    string? VaultName,
    bool AllowOverwrite,
    bool AllowDelete,
    string PublicKeyFingerprint,
    string PrivateKeyPkcs8,
    DateTime PairedAt,
    DateTime? LastVerifiedAt,
    string LastError);

/// <summary>绑定写入参数。</summary>
public sealed record UplinkBindingInput(
    string SourceId,
    string SourceName,
    string Endpoint,
    string Industry,
    IReadOnlyList<string> Industries,
    string? VaultName,
    bool AllowOverwrite,
    bool AllowDelete,
    string PublicKeyFingerprint,
    string PrivateKeyPkcs8);

/// <summary>
/// 上行目标的持久化：私钥用 ApiKeyProtectionService（AES-256-GCM）加密后落 SQLite。
/// 一台百花只保留一个 active 目标，重新绑定会替换旧目标。
/// </summary>
public sealed class UplinkTargetStore
{
    private readonly IDbContextFactory<VaultDbContext> _dbFactory;
    private readonly ApiKeyProtectionService _protection;
    private readonly ILogger<UplinkTargetStore> _logger;

    public UplinkTargetStore(
        IDbContextFactory<VaultDbContext> dbFactory,
        ApiKeyProtectionService protection,
        ILogger<UplinkTargetStore> logger)
    {
        _dbFactory = dbFactory;
        _protection = protection;
        _logger = logger;
    }

    public async Task<UplinkBinding?> GetActiveAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var target = await db.UplinkTargets
            .AsNoTracking()
            .Where(t => t.Status == "active")
            .OrderByDescending(t => t.PairedAt)
            .FirstOrDefaultAsync(ct);

        if (target == null) return null;

        string privateKey;
        try
        {
            privateKey = _protection.Decrypt(target.PrivateKeyEncrypted);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "上行私钥解密失败：source={SourceId}", target.SourceId);
            return null;
        }

        if (string.IsNullOrWhiteSpace(privateKey)) return null;

        return new UplinkBinding(
            target.Id,
            target.SourceId,
            target.SourceName,
            target.Endpoint,
            target.Industry,
            SplitIndustries(target.IndustriesCsv),
            string.IsNullOrWhiteSpace(target.VaultName) ? null : target.VaultName,
            target.AllowOverwrite,
            target.AllowDelete,
            target.PublicKeyFingerprint,
            privateKey,
            target.PairedAt,
            target.LastVerifiedAt,
            target.LastError);
    }

    /// <summary>写入（或替换）当前绑定。</summary>
    public async Task SaveAsync(UplinkBindingInput input, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 只保留一个新的 active 目标：旧的置为 replaced，避免历史记录被误用
        var actives = await db.UplinkTargets.Where(t => t.Status == "active").ToListAsync(ct);
        foreach (var old in actives)
        {
            old.Status = "replaced";
        }

        // SourceId 有唯一索引：重新绑定同一来源时先清掉旧行，否则插入会撞唯一约束
        var sameSource = await db.UplinkTargets.Where(t => t.SourceId == input.SourceId).ToListAsync(ct);
        if (sameSource.Count > 0)
        {
            db.UplinkTargets.RemoveRange(sameSource);
        }

        var target = new UplinkTarget
        {
            SourceId = input.SourceId,
            SourceName = input.SourceName,
            Endpoint = input.Endpoint,
            Industry = input.Industry,
            IndustriesCsv = string.Join(",", input.Industries),
            VaultName = input.VaultName ?? "",
            AllowOverwrite = input.AllowOverwrite,
            AllowDelete = input.AllowDelete,
            PrivateKeyEncrypted = _protection.Encrypt(input.PrivateKeyPkcs8),
            PublicKeyFingerprint = input.PublicKeyFingerprint,
            Status = "active",
            PairedAt = DateTime.UtcNow,
            LastError = ""
        };

        db.UplinkTargets.Add(target);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("已绑定花阁上行来源：{SourceId} ({Name}) endpoint={Endpoint}",
            input.SourceId, input.SourceName, input.Endpoint);
    }

    /// <summary>解除绑定（本地清除凭据，云端来源需另行吊销）。</summary>
    public async Task<bool> RemoveActiveAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var actives = await db.UplinkTargets.Where(t => t.Status == "active").ToListAsync(ct);
        if (actives.Count == 0) return false;

        foreach (var target in actives)
        {
            target.Status = "unbound";
            target.PrivateKeyEncrypted = "";
        }

        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task TouchAsync(string sourceId, bool verified, string error, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var target = await db.UplinkTargets
            .FirstOrDefaultAsync(t => t.SourceId == sourceId && t.Status == "active", ct);
        if (target == null) return;

        if (verified)
        {
            target.LastVerifiedAt = DateTime.UtcNow;
            target.LastError = "";
        }
        else
        {
            target.LastError = Truncate(error, 900);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>某知识库的忽略清单（路径比较大小写不敏感，与清单口径一致）。</summary>
    public async Task<HashSet<string>> GetIgnoredPathsAsync(string vaultId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var paths = await db.UplinkIgnoredNotes
            .AsNoTracking()
            .Where(n => n.VaultId == vaultId)
            .Select(n => n.NotePath)
            .ToListAsync(ct);
        return paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>加入忽略清单；已存在返回 false。</summary>
    public async Task<bool> AddIgnoredAsync(string vaultId, string notePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(vaultId) || string.IsNullOrWhiteSpace(notePath)) return false;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var exists = await db.UplinkIgnoredNotes
            .AnyAsync(n => n.VaultId == vaultId && n.NotePath == notePath, ct);
        if (exists) return false;

        db.UplinkIgnoredNotes.Add(new UplinkIgnoredNote
        {
            VaultId = vaultId,
            NotePath = notePath,
            CreatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>取消忽略；不存在返回 false。</summary>
    public async Task<bool> RemoveIgnoredAsync(string vaultId, string notePath, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.UplinkIgnoredNotes
            .Where(n => n.VaultId == vaultId && n.NotePath == notePath)
            .ToListAsync(ct);
        if (rows.Count == 0) return false;

        db.UplinkIgnoredNotes.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static IReadOnlyList<string> SplitIndustries(string csv)
        => string.IsNullOrWhiteSpace(csv)
            ? Array.Empty<string>()
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) ? "" : value.Length <= max ? value : value[..max];
}
