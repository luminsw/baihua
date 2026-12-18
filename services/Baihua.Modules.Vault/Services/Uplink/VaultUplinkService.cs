using System.Collections.Concurrent;
using System.Text.Json;
using Baihua.Contracts.Uplink;
using Baihua.Contracts.Vaults;
using Baihua.Core.Services;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Baihua.Modules.Vault.Services.Uplink;

/// <summary>服务层结果：成功带值，失败带对前端的一句话与建议状态码。</summary>
public sealed record UplinkOutcome<T>(T? Value, string? Error, int StatusCode)
{
    public static UplinkOutcome<T> Ok(T value) => new(value, null, 200);
    public static UplinkOutcome<T> Fail(string error, int status) => new(default, error, status);
}

/// <summary>
/// 百花 → 花阁 知识库上行编排：绑定、连通性、清单、分批上传、提交、任务历史。
/// 所有写入动作都必须在「已绑定 + 管理员」前提下发起（管理员由路由与页面双重保证）。
/// </summary>
public sealed class VaultUplinkService
{
    private const long DefaultMaxNoteBytes = 1024 * 1024;
    private const int DefaultMaxNotes = 20000;
    private const long DefaultMaxBatchBytes = 8 * 1024 * 1024;
    private const int DefaultMaxBatchItems = 50;
    private const int MaxJobHistory = 20;

    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    private readonly IDbContextFactory<VaultDbContext> _dbFactory;
    private readonly VaultSettingsService _vaultSettings;
    private readonly UplinkTargetStore _store;
    private readonly UplinkClient _client;
    private readonly ILogger<VaultUplinkService> _logger;

    private int _running;

    /// <summary>运行中任务的取消令牌：任务结束（成功/失败/取消）时移除并释放。</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _jobCancellation = new();

    public VaultUplinkService(
        IDbContextFactory<VaultDbContext> dbFactory,
        VaultSettingsService vaultSettings,
        UplinkTargetStore store,
        UplinkClient client,
        ILogger<VaultUplinkService> logger)
    {
        _dbFactory = dbFactory;
        _vaultSettings = vaultSettings;
        _store = store;
        _client = client;
        _logger = logger;
    }

    public async Task<UplinkStatusDto> GetStatusAsync(CancellationToken ct = default)
    {
        var binding = await _store.GetActiveAsync(ct);
        if (binding == null) return new UplinkStatusDto { Bound = false };

        return new UplinkStatusDto
        {
            Bound = true,
            Endpoint = binding.Endpoint,
            SourceId = binding.SourceId,
            SourceName = binding.SourceName,
            Fingerprint = binding.PublicKeyFingerprint,
            Industries = binding.Industries.ToList(),
            VaultName = binding.VaultName,
            AllowOverwrite = binding.AllowOverwrite,
            AllowDelete = binding.AllowDelete,
            PairedAt = binding.PairedAt,
            LastVerifiedAt = binding.LastVerifiedAt,
            LastError = binding.LastError
        };
    }

    /// <summary>用配对码绑定花阁来源；成功后立刻用 ping 验证签名链路。</summary>
    public async Task<UplinkOutcome<UplinkStatusDto>> PairAsync(UplinkPairRequestDto request, CancellationToken ct = default)
    {
        if (request == null) return UplinkOutcome<UplinkStatusDto>.Fail("请求为空", 400);

        if (!TryNormalizeEndpoint(request.Endpoint, out var endpoint))
        {
            return UplinkOutcome<UplinkStatusDto>.Fail("花阁地址无效（需要 http/https 的完整地址）", 400);
        }

        var code = UplinkCrypto.NormalizePairCode(request.Code);
        if (code.Length != 12)
        {
            return UplinkOutcome<UplinkStatusDto>.Fail("配对码应为 12 位（形如 XXXX-XXXX-XXXX）", 400);
        }

        var industry = (request.Industry ?? "").Trim();
        if (industry.Length == 0)
        {
            return UplinkOutcome<UplinkStatusDto>.Fail("请选择要写入花阁的行业", 400);
        }

        var key = UplinkCrypto.CreateKeyPair();

        HgPairResponse pair;
        try
        {
            pair = await _client.PairAsync(endpoint, code, key.SpkiBase64, $"baihua/{Environment.MachineName}", ct);
        }
        catch (UplinkRemoteException ex)
        {
            _logger.LogWarning(ex, "花阁配对失败：{Message}", ex.Message);
            return UplinkOutcome<UplinkStatusDto>.Fail($"配对失败：{ex.Message}", ex.StatusCode == 429 ? 429 : 400);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "无法连接花阁完成配对：{Endpoint}", endpoint);
            return UplinkOutcome<UplinkStatusDto>.Fail($"无法连接花阁：{ex.Message}", 502);
        }

        if (string.IsNullOrWhiteSpace(pair.SourceId))
        {
            return UplinkOutcome<UplinkStatusDto>.Fail("花阁未返回来源 ID", 502);
        }

        if (!string.IsNullOrWhiteSpace(pair.Fingerprint) && !string.Equals(pair.Fingerprint, key.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return UplinkOutcome<UplinkStatusDto>.Fail("花阁确认的公钥指纹与本地不一致，绑定已中止", 502);
        }

        var industries = pair.Industries.Count > 0 ? pair.Industries : new List<string> { industry };

        var input = new UplinkBindingInput(
            pair.SourceId,
            pair.Name,
            endpoint.ToString().TrimEnd('/'),
            industry,
            industries,
            pair.VaultName,
            pair.AllowOverwrite,
            pair.AllowDelete,
            key.Fingerprint,
            key.Pkcs8Base64);

        // 先用临时绑定做一次签名 ping，确认「花阁认这把钥匙」再落库
        var probe = new UplinkBinding(
            0, input.SourceId, input.SourceName, input.Endpoint, input.Industry,
            industries, input.VaultName, input.AllowOverwrite, input.AllowDelete,
            input.PublicKeyFingerprint, input.PrivateKeyPkcs8, DateTime.UtcNow, null, "");

        try
        {
            await _client.PingAsync(endpoint, probe, ct);
        }
        catch (UplinkRemoteException ex)
        {
            _logger.LogWarning(ex, "配对后的签名校验失败：{Message}", ex.Message);
            return UplinkOutcome<UplinkStatusDto>.Fail($"配对成功但签名校验失败：{ex.Message}", 502);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "配对后无法连通花阁：{Endpoint}", endpoint);
            return UplinkOutcome<UplinkStatusDto>.Fail($"配对成功但无法连通花阁：{ex.Message}", 502);
        }

        await _store.SaveAsync(input, ct);
        return UplinkOutcome<UplinkStatusDto>.Ok(await GetStatusAsync(ct));
    }

    public async Task<bool> UnbindAsync(CancellationToken ct = default)
        => await _store.RemoveActiveAsync(ct);

    /// <summary>可上行的知识库列表（按来源允许的行业/库名过滤）。</summary>
    public async Task<List<UplinkVaultCandidateDto>> GetCandidatesAsync(CancellationToken ct = default)
    {
        var binding = await _store.GetActiveAsync(ct);
        var result = new List<UplinkVaultCandidateDto>();

        foreach (var vault in _vaultSettings.GetVaults())
        {
            if (binding != null)
            {
                if (!string.IsNullOrWhiteSpace(binding.Industry) &&
                    !string.IsNullOrWhiteSpace(vault.Industry) &&
                    !string.Equals(binding.Industry, vault.Industry, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(binding.VaultName) &&
                    !string.Equals(binding.VaultName, vault.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            result.Add(new UplinkVaultCandidateDto
            {
                VaultId = vault.Id,
                Name = vault.Name,
                // 未标注行业的库按来源行业展示，和实际写入的行业保持一致
                Industry = string.IsNullOrWhiteSpace(vault.Industry) ? (binding?.Industry ?? "") : vault.Industry,
                NoteCount = CountNotes(vault.Path)
            });
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var recent = await db.UplinkTransfers
            .AsNoTracking()
            .Where(t => t.FinishedAt != null)
            .OrderByDescending(t => t.FinishedAt)
            .Take(200)
            .ToListAsync(ct);

        foreach (var item in result)
        {
            var last = recent.FirstOrDefault(t =>
                string.Equals(t.VaultId, item.VaultId, StringComparison.OrdinalIgnoreCase));
            if (last == null) continue;

            item.LastTransferAt = last.FinishedAt;
            item.LastResult = last.Status == "succeeded"
                ? $"新建 {last.Created} / 更新 {last.Updated} / 跳过 {last.Skipped} / 冲突 {last.Conflicts}"
                : $"失败：{Truncate(last.Error, 60)}";
        }

        return result;
    }

    /// <summary>创建并异步执行一次上行任务，返回任务 ID。</summary>
    public async Task<UplinkOutcome<string>> StartTransferAsync(UplinkTransferRequestDto request, CancellationToken ct = default)
    {
        if (request == null) return UplinkOutcome<string>.Fail("请求为空", 400);

        var binding = await _store.GetActiveAsync(ct);
        if (binding == null) return UplinkOutcome<string>.Fail("尚未绑定花阁，请先完成配对", 400);

        // 先做全部只读校验，再抢执行权；避免校验失败把 _running 卡住（后续任务全部 409）
        var vault = _vaultSettings.GetVaults()
            .FirstOrDefault(v => string.Equals(v.Id, request.VaultId, StringComparison.OrdinalIgnoreCase));

        if (vault == null) return UplinkOutcome<string>.Fail("知识库不存在", 404);
        if (string.IsNullOrWhiteSpace(vault.Path) || !Directory.Exists(vault.Path))
        {
            return UplinkOutcome<string>.Fail("知识库目录不存在", 400);
        }

        // 未标注行业的本地库按来源行业上传，避免“无行业”库永远传不了
        var effectiveIndustry = string.IsNullOrWhiteSpace(vault.Industry) ? binding.Industry : vault.Industry;

        if (!string.IsNullOrWhiteSpace(binding.Industry) &&
            !string.IsNullOrWhiteSpace(vault.Industry) &&
            !string.Equals(binding.Industry, vault.Industry, StringComparison.OrdinalIgnoreCase))
        {
            return UplinkOutcome<string>.Fail($"该知识库属于行业「{vault.Industry}」，与来源允许的「{binding.Industry}」不一致", 400);
        }

        if (string.IsNullOrWhiteSpace(effectiveIndustry))
        {
            return UplinkOutcome<string>.Fail("无法确定要写入的行业，请先在百花给该库标注行业", 400);
        }

        var mode = (request.Mode ?? "merge").Trim().ToLowerInvariant();
        if (mode is not ("merge" or "mirror"))
        {
            return UplinkOutcome<string>.Fail("mode 只支持 merge 或 mirror", 400);
        }

        if (mode == "mirror" && !binding.AllowDelete)
        {
            return UplinkOutcome<string>.Fail("花阁未给该来源开启镜像删除", 403);
        }

        if (request.Overwrite && !binding.AllowOverwrite)
        {
            return UplinkOutcome<string>.Fail("花阁未给该来源开启覆盖权限", 403);
        }

        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            return UplinkOutcome<string>.Fail("已有传输任务在进行，请等待完成", 409);
        }

        try
        {
            var jobId = "up_" + Guid.NewGuid().ToString("N")[..12];
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                db.UplinkTransfers.Add(new UplinkTransfer
                {
                    JobId = jobId,
                    SourceId = binding.SourceId,
                    VaultId = vault.Id,
                    VaultName = vault.Name,
                    Mode = mode,
                    Overwrite = request.Overwrite,
                    Status = "queued",
                    Phase = "排队中",
                    StartedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync(ct);
            }

            var onlyPaths = request.OnlyPaths?
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim().Replace('\\', '/').Trim('/'))
                .Where(IsSafeNotePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var vaultPath = vault.Path;
            var vaultName = vault.Name;
            var cancellation = new CancellationTokenSource();
            _jobCancellation[jobId] = cancellation;
            _ = Task.Run(() => RunTransferAsync(
                jobId, binding, vault.Id, vaultPath, vaultName, effectiveIndustry, mode, request.Overwrite,
                onlyPaths, cancellation));

            return UplinkOutcome<string>.Ok(jobId);
        }
        catch
        {
            Interlocked.Exchange(ref _running, 0);
            throw;
        }
    }

    public async Task<UplinkTransferJobDto?> GetJobAsync(string jobId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var job = await db.UplinkTransfers.AsNoTracking()
            .FirstOrDefaultAsync(t => t.JobId == jobId, ct);
        return job == null ? null : MapJob(job);
    }

    public async Task<List<UplinkTransferJobDto>> ListJobsAsync(int limit = MaxJobHistory, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var jobs = await db.UplinkTransfers.AsNoTracking()
            .OrderByDescending(t => t.Id)
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync(ct);
        return jobs.Select(MapJob).ToList();
    }

    /// <summary>取消正在传输的任务：中断后续批次并放弃花阁会话（已提交的笔记不回滚）。</summary>
    public async Task<UplinkOutcome<bool>> CancelAsync(string jobId, CancellationToken ct = default)
    {
        var job = await GetJobAsync(jobId, ct);
        if (job == null) return UplinkOutcome<bool>.Fail("任务不存在", 404);
        if (job.Status is not ("queued" or "running"))
        {
            return UplinkOutcome<bool>.Fail("任务已结束，无需取消", 400);
        }

        if (!_jobCancellation.TryGetValue(jobId, out var cancellation))
        {
            return UplinkOutcome<bool>.Fail("任务不是本进程发起的（可能重启过服务），无法取消", 400);
        }

        cancellation.Cancel();
        return UplinkOutcome<bool>.Ok(true);
    }

    /// <summary>按原任务的库、模式、覆盖开关重新发起一次传输。花阁按内容哈希去重，重试只补传缺失部分。</summary>
    public async Task<UplinkOutcome<string>> RetryAsync(string jobId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var job = await db.UplinkTransfers.AsNoTracking().FirstOrDefaultAsync(t => t.JobId == jobId, ct);
        if (job == null) return UplinkOutcome<string>.Fail("任务不存在", 404);
        if (job.Status is "queued" or "running")
        {
            return UplinkOutcome<string>.Fail("任务仍在进行，请先取消或等待结束", 400);
        }

        return await StartTransferAsync(new UplinkTransferRequestDto
        {
            VaultId = job.VaultId,
            Mode = job.Mode,
            Overwrite = job.Overwrite
        }, ct);
    }

    /// <summary>冲突详情：本地正文 + 云端正文（云端读取走同一套签名鉴权）。</summary>
    public async Task<UplinkOutcome<UplinkConflictDetailDto>> GetConflictDetailAsync(
        string jobId, string notePath, CancellationToken ct = default)
    {
        var normalized = (notePath ?? "").Trim().Replace('\\', '/').Trim('/');
        if (!IsSafeNotePath(normalized))
        {
            return UplinkOutcome<UplinkConflictDetailDto>.Fail("笔记路径无效", 400);
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var job = await db.UplinkTransfers.AsNoTracking().FirstOrDefaultAsync(t => t.JobId == jobId, ct);
        if (job == null) return UplinkOutcome<UplinkConflictDetailDto>.Fail("任务不存在", 404);

        var reason = DeserializeConflicts(job.ConflictsJson)
            .FirstOrDefault(c => string.Equals(c.Path, normalized, StringComparison.OrdinalIgnoreCase))?.Reason ?? "";

        var detail = new UplinkConflictDetailDto { Path = normalized, Reason = reason };

        var vault = _vaultSettings.GetVaults()
            .FirstOrDefault(v => string.Equals(v.Id, job.VaultId, StringComparison.OrdinalIgnoreCase));
        if (vault != null && !string.IsNullOrWhiteSpace(vault.Path))
        {
            var notesRoot = Path.GetFullPath(Path.Combine(vault.Path, UplinkManifestBuilder.NotesFolder));
            var fullPath = Path.GetFullPath(Path.Combine(notesRoot, normalized + ".md"));
            if (fullPath.StartsWith(notesRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) && File.Exists(fullPath))
            {
                var content = await File.ReadAllTextAsync(fullPath, ct);
                detail.LocalContent = content;
                detail.LocalSha256 = UplinkCrypto.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(content));
            }
        }

        var binding = await _store.GetActiveAsync(ct);
        if (binding == null)
        {
            return UplinkOutcome<UplinkConflictDetailDto>.Ok(detail);
        }

        var industry = vault == null || string.IsNullOrWhiteSpace(vault.Industry) ? binding.Industry : vault.Industry;
        try
        {
            var remote = await _client.ReadNoteAsync(new Uri(binding.Endpoint), binding, industry, job.VaultName, normalized, ct);
            detail.RemoteContent = remote.Content;
            detail.RemoteSha256 = remote.Sha256;
            detail.RemoteTitle = remote.Title;
            detail.RemoteUpdatedAt = remote.UpdatedAt;
        }
        catch (UplinkRemoteException ex) when (ex.StatusCode == 404)
        {
            // 云端没有这篇（例如已被删除）：只展示本地
        }
        catch (UplinkRemoteException ex)
        {
            // 云端读取失败不能把整个详情拖成 500：本地对比仍可用，错误如实告知
            return UplinkOutcome<UplinkConflictDetailDto>.Fail($"读取云端正文失败：{ex.Message}", 502);
        }

        return UplinkOutcome<UplinkConflictDetailDto>.Ok(detail);
    }

    /// <summary>查看某知识库的忽略清单。</summary>
    public async Task<List<string>> ListIgnoredAsync(string vaultId, CancellationToken ct = default)
    {
        var paths = await _store.GetIgnoredPathsAsync(vaultId, ct);
        return paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<UplinkOutcome<bool>> AddIgnoredAsync(string vaultId, string notePath, CancellationToken ct = default)
    {
        var normalized = (notePath ?? "").Trim().Replace('\\', '/').Trim('/');
        if (!IsSafeNotePath(normalized))
        {
            return UplinkOutcome<bool>.Fail("笔记路径无效", 400);
        }

        var added = await _store.AddIgnoredAsync(vaultId, normalized, ct);
        return UplinkOutcome<bool>.Ok(added);
    }

    public Task<bool> RemoveIgnoredAsync(string vaultId, string notePath, CancellationToken ct = default)
        => _store.RemoveIgnoredAsync(vaultId, (notePath ?? "").Trim().Replace('\\', '/').Trim('/'), ct);

    // ---------------- 传输执行 ----------------

    private async Task RunTransferAsync(
        string jobId, UplinkBinding binding, string vaultId, string vaultPath, string vaultName, string industry,
        string mode, bool overwrite, IReadOnlyList<string>? onlyPaths, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        var endpoint = new Uri(binding.Endpoint);
        string? sessionId = null;
        string? sessionToken = null;
        string manifestHash = "";

        try
        {
            await UpdateJobAsync(jobId, j =>
            {
                j.Status = "running";
                j.Phase = "生成清单";
            });
            ct.ThrowIfCancellationRequested();

            var build = UplinkManifestBuilder.Build(vaultPath, DefaultMaxNoteBytes, DefaultMaxNotes);

            // 本地跳过单独分类：不再混入「云端冲突」
            var localSkipped = build.Skipped
                .Select(s => new UplinkConflictDto { Path = s.Path, Reason = s.Reason, Kind = "localSkip" })
                .ToList();

            var ignoredPaths = await _store.GetIgnoredPathsAsync(vaultId, ct);
            var ignored = build.Items
                .Where(i => ignoredPaths.Contains(i.Path))
                .Select(i => new UplinkConflictDto { Path = i.Path, Reason = "已忽略", Kind = "ignored" })
                .ToList();

            var items = ignored.Count > 0
                ? build.Items.Where(i => !ignoredPaths.Contains(i.Path)).ToList()
                : build.Items;

            // 单篇重传：只保留指定路径
            if (onlyPaths is { Count: > 0 })
            {
                var only = onlyPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                items = items.Where(i => only.Contains(i.Path)).ToList();
            }

            // 过滤后必须重算清单哈希，否则花阁校验的清单与实际提交不一致
            manifestHash = UplinkManifestBuilder.ComputeManifestHash(items);
            var totalBytes = items.Sum(i => i.Size);

            await UpdateJobAsync(jobId, j =>
            {
                j.Phase = $"上传中 0/{items.Count}";
                j.Total = items.Count;
                j.Skipped = 0;
                j.Conflicts = 0;
                j.ConflictsJson = SerializeConflicts(localSkipped.Concat(ignored).ToList());
            });

            if (items.Count == 0)
            {
                await UpdateJobAsync(jobId, j =>
                {
                    j.Status = "succeeded";
                    j.Phase = ignored.Count > 0 ? "没有可上传的笔记（其余均已忽略）" : "没有可上传的笔记";
                    j.FinishedAt = DateTime.UtcNow;
                });
                return;
            }

            var sessionRequest = new HgSessionRequest
            {
                Vault = new HgVaultTarget { Industry = industry, Name = vaultName },
                Mode = mode,
                Overwrite = overwrite,
                Manifest = new HgManifest
                {
                    Industry = industry,
                    VaultName = vaultName,
                    TotalBytes = totalBytes,
                    ManifestHash = manifestHash,
                    Items = items
                }
            };

            await UpdateJobAsync(jobId, j => j.Phase = "申请传输会话");
            var session = await _client.CreateSessionAsync(endpoint, binding, sessionRequest, ct);
            sessionId = session.SessionId;
            sessionToken = session.SessionToken;

            var conflicts = ToConflicts(session.Conflicts);
            var notes = localSkipped.Concat(ignored).Concat(conflicts).ToList();
            await UpdateJobAsync(jobId, j =>
            {
                j.Total = session.Need.Count;
                j.Skipped = session.Skipped.Count;
                j.Conflicts = conflicts.Count;
                j.ConflictsJson = SerializeConflicts(notes);
                j.Phase = $"上传中 0/{session.Need.Count}";
            });

            var limits = session.Limits ?? new HgSessionLimits();
            var maxBatchItems = limits.MaxBatchItems > 0 ? limits.MaxBatchItems : DefaultMaxBatchItems;
            var maxBatchBytes = limits.MaxBatchBytes > 0 ? limits.MaxBatchBytes : DefaultMaxBatchBytes;

            var needPaths = session.Need.Select(n => n.Path).ToList();
            var sent = 0;

            foreach (var batch in BuildBatches(needPaths, build, maxBatchItems, maxBatchBytes))
            {
                ct.ThrowIfCancellationRequested();

                var batchRequest = new HgBatchRequest { Items = batch };
                var batchResponse = await _client.UploadBatchAsync(endpoint, binding, sessionId, sessionToken, batchRequest, ct);
                sent += batchResponse.Accepted;

                if (batchResponse.Rejected.Count > 0)
                {
                    foreach (var reject in batchResponse.Rejected)
                    {
                        conflicts.Add(new UplinkConflictDto { Path = reject.Path, Reason = reject.Code });
                    }
                }

                var progress = sent;
                var conflictCount = conflicts.Count;
                var snapshot = SerializeConflicts(localSkipped.Concat(ignored).Concat(conflicts).ToList());
                await UpdateJobAsync(jobId, j =>
                {
                    j.Sent = progress;
                    j.Conflicts = conflictCount;
                    j.ConflictsJson = snapshot;
                    j.Phase = $"上传中 {progress}/{session.Need.Count}";
                });
            }

            ct.ThrowIfCancellationRequested();
            await UpdateJobAsync(jobId, j => j.Phase = "提交");
            var commit = await _client.CommitAsync(endpoint, binding, sessionId, sessionToken, manifestHash, ct);
            sessionId = null; // 已提交，后续不再 abort

            await _store.TouchAsync(binding.SourceId, true, "");

            await UpdateJobAsync(jobId, j =>
            {
                j.Status = "succeeded";
                j.Phase = "完成";
                j.Sent = commit.Created + commit.Updated;
                j.Created = commit.Created;
                j.Updated = commit.Updated;
                j.Skipped = commit.Skipped;
                j.Conflicts = commit.Conflicts;
                j.Bytes = commit.Bytes;
                j.FinishedAt = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(commit.VaultId))
                {
                    j.Phase = $"完成（花阁库 {commit.VaultId}）";
                }
            });

            _logger.LogInformation(
                "上行完成：job={JobId} vault={VaultName} created={Created} updated={Updated} skipped={Skipped} conflicts={Conflicts}",
                jobId, vaultName, commit.Created, commit.Updated, commit.Skipped, commit.Conflicts);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _logger.LogInformation("上行任务被用户取消：job={JobId} vault={VaultName}", jobId, vaultName);

            if (sessionId != null && sessionToken != null)
            {
                await _client.AbortAsync(endpoint, binding, sessionId, sessionToken);
            }

            await UpdateJobAsync(jobId, j =>
            {
                j.Status = "cancelled";
                j.Phase = "已取消；已上传但未提交的批次不会入库，重试会补齐";
                j.FinishedAt = DateTime.UtcNow;
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "上行失败：job={JobId} vault={VaultName}", jobId, vaultName);

            if (sessionId != null && sessionToken != null)
            {
                await _client.AbortAsync(endpoint, binding, sessionId, sessionToken);
            }

            await _store.TouchAsync(binding.SourceId, false, ex.Message);
            await UpdateJobAsync(jobId, j =>
            {
                j.Status = "failed";
                j.Phase = "失败";
                j.Error = Truncate(ex.Message, 900);
                j.FinishedAt = DateTime.UtcNow;
            });
        }
        finally
        {
            _jobCancellation.TryRemove(jobId, out _);
            cancellation.Dispose();
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private static IEnumerable<List<HgBatchItem>> BuildBatches(
        List<string> needPaths,
        UplinkManifestBuildResult build,
        int maxItems,
        long maxBytes)
    {
        var batch = new List<HgBatchItem>();
        long bytes = 0;

        foreach (var path in needPaths)
        {
            if (!build.FullPathByPath.TryGetValue(path, out var fullPath)) continue;

            var item = build.ItemByPath.GetValueOrDefault(path);
            if (item == null) continue;

            string content;
            try
            {
                content = UplinkManifestBuilder.ReadContent(fullPath);
            }
            catch
            {
                continue;
            }

            var contentBytes = System.Text.Encoding.UTF8.GetByteCount(content);

            if (batch.Count > 0 && (batch.Count >= maxItems || bytes + contentBytes > maxBytes))
            {
                yield return batch;
                batch = new List<HgBatchItem>();
                bytes = 0;
            }

            batch.Add(new HgBatchItem { Path = item.Path, Sha256 = item.Sha256, Content = content });
            bytes += contentBytes;
        }

        if (batch.Count > 0) yield return batch;
    }

    private async Task UpdateJobAsync(string jobId, Action<UplinkTransfer> mutate)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            var job = await db.UplinkTransfers.FirstOrDefaultAsync(t => t.JobId == jobId);
            if (job == null) return;
            mutate(job);
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "写入上行任务进度失败：job={JobId}", jobId);
        }
    }

    private static UplinkTransferJobDto MapJob(UplinkTransfer job)
    {
        var notes = DeserializeConflicts(job.ConflictsJson);
        // 旧记录没有 Kind：全部按云端冲突展示，保持历史显示不变
        var conflicts = notes.Where(n => n.Kind is not ("localSkip" or "ignored")).ToList();

        return new UplinkTransferJobDto
        {
            JobId = job.JobId,
            Status = job.Status,
            Phase = job.Phase,
            VaultId = job.VaultId,
            VaultName = job.VaultName,
            Mode = job.Mode,
            Overwrite = job.Overwrite,
            Total = job.Total,
            Sent = job.Sent,
            Created = job.Created,
            Updated = job.Updated,
            Skipped = job.Skipped,
            Conflicts = conflicts.Count,
            LocalSkipped = notes.Count(n => n.Kind == "localSkip"),
            Ignored = notes.Count(n => n.Kind == "ignored"),
            Bytes = job.Bytes,
            StartedAt = job.StartedAt,
            FinishedAt = job.FinishedAt,
            Error = job.Error,
            ConflictList = conflicts,
            LocalSkipList = notes.Where(n => n.Kind == "localSkip").ToList()
        };
    }

    /// <summary>笔记路径必须是相对路径且不能跳出 notes/ 目录。</summary>
    private static bool IsSafeNotePath(string path)
        => !string.IsNullOrWhiteSpace(path)
           && !path.StartsWith('/')
           && !Path.IsPathRooted(path)
           && !path.Split('/').Any(part => part is ".." or ".");

    private static List<UplinkConflictDto> ToConflicts(IEnumerable<HgPlanItem> items)
        => items.Select(i => new UplinkConflictDto { Path = i.Path, Reason = i.Reason }).ToList();

    private static string SerializeConflicts(List<UplinkConflictDto> conflicts)
        => conflicts.Count == 0 ? "" : JsonSerializer.Serialize(conflicts, Json);

    private static List<UplinkConflictDto> DeserializeConflicts(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<UplinkConflictDto>();
        try
        {
            return JsonSerializer.Deserialize<List<UplinkConflictDto>>(json, Json) ?? new List<UplinkConflictDto>();
        }
        catch (JsonException)
        {
            return new List<UplinkConflictDto>();
        }
    }

    private static int CountNotes(string? vaultPath)
    {
        if (string.IsNullOrWhiteSpace(vaultPath)) return 0;
        var notesRoot = Path.Combine(vaultPath, UplinkManifestBuilder.NotesFolder);
        if (!Directory.Exists(notesRoot)) return 0;

        try
        {
            return Directory.EnumerateFiles(notesRoot, "*.md", SearchOption.AllDirectories).Count();
        }
        catch
        {
            return 0;
        }
    }

    private static bool TryNormalizeEndpoint(string? raw, out Uri endpoint)
    {
        endpoint = null!;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;

        endpoint = new Uri(uri.GetLeftPart(UriPartial.Authority));
        return true;
    }

    private static string Truncate(string? value, int max)
        => string.IsNullOrEmpty(value) ? "" : value.Length <= max ? value : value[..max];
}
