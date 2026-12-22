using System.Collections.Concurrent;
using Baihua.Modules.Vault.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace Baihua.Modules.Vault.Controllers;

public partial class VaultController
{
    /// <summary>
    /// 打包包缓存条目：包字节 + 源库最新修改时间刻度（用于失效判定）。
    /// </summary>
    private sealed record PackageCacheEntry(byte[] Bytes, long SourceLastWriteTicks);

    /// <summary>
    /// 每个库一把打包锁，避免并发请求同时未命中缓存时重复打包（缓存击穿/雪崩）。
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _packageLocks = new();

    /// <summary>
    /// 整库打包下载（供花阁官网客户端使用；百花客户端维持逐文件 /mg/file 不变）。
    /// 一次 ZIP 返回库内允许扩展名条目；客户端解压后对照 /mg/manifest 应用 upsert/delete。
    ///
    /// 性能策略：
    /// - 首取打包后写入内存缓存（按条目大小计入全局 SizeLimit，滑动过期回收）；
    /// - 同库并发请求用独立锁串行化，双检缓存，避免重复打包；
    /// - 源库变更（最新 mtime 刻度变大）才重建；空库用稳定哨兵值，可被缓存；
    /// - 回写 ETag，支持条件请求（If-None-Match 命中返回 304，不重传包体）。
    /// </summary>
    [HttpGet("package")]
    public async Task<IActionResult> GetVaultPackage([FromQuery] string vaultId, [FromQuery] string? deviceId = null)
    {
        var authResult = _syncAuthStrategy.ValidateManifest(HttpContext, vaultId, deviceId);
        if (authResult != null)
        {
            return authResult;
        }

        var baseVaultPath = ResolveVaultPath(vaultId);
        if (string.IsNullOrEmpty(baseVaultPath) || !System.IO.Directory.Exists(baseVaultPath))
        {
            return NotFound(new { error = _loc["Vault_NotFoundOrDeleted"].Value });
        }

        try
        {
            var files = VaultPackageBuilder.CollectFiles(baseVaultPath, AllowedExtensions, ExcludedDirs, includeImages: _packageIncludeImages);
            var sourceTicks = VaultPackageBuilder.SourceLastWriteTicks(files);
            // 图片开关纳入缓存键/ETag，切换配置后强制重建，避免命中陈旧包。
            var imageTag = _packageIncludeImages ? "img" : "noimg";
            var cacheKey = $"vault-package:{vaultId}:{imageTag}";
            var etag = $"\"{vaultId}-{imageTag}-{sourceTicks}\"";

            if (_packageCache.TryGetValue(cacheKey, out PackageCacheEntry? cached) &&
                cached is { } first && first.SourceLastWriteTicks >= sourceTicks)
            {
                var entry = first;
                // 条件请求：客户端未变更则返回 304，不重传包体。
                if (string.Equals(Request.Headers.IfNoneMatch.ToString(), etag, StringComparison.Ordinal))
                {
                    Response.Headers.ETag = etag;
                    return StatusCode(304);
                }

                Response.Headers.ETag = etag;
                return File(entry.Bytes, "application/zip", $"vault-{vaultId}.zip");
            }

            // 同库串行打包，双检缓存；其他库互不阻塞。
            var gate = _packageLocks.GetOrAdd(vaultId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            PackageCacheEntry result;
            try
            {
                if (_packageCache.TryGetValue(cacheKey, out PackageCacheEntry? existing) &&
                    existing is { } second && second.SourceLastWriteTicks >= sourceTicks)
                {
                    result = second;
                }
                else
                {
                    var bytes = VaultPackageBuilder.BuildPackage(files);
                    result = new PackageCacheEntry(bytes, sourceTicks);
                    _packageCache.Set(cacheKey, result, new MemoryCacheEntryOptions
                    {
                        // 条目大小计入全局 SizeLimit；下限兜底避免空包 Size=0 不占配额而常驻（与花gate 口径一致）。
                        Size = Math.Max(1L, bytes.LongLength),
                        SlidingExpiration = TimeSpan.FromMinutes(10),
                        Priority = CacheItemPriority.Normal
                    });
                    _logger.LogInformation("打包知识库：{VaultId}，条目 {Count}，包大小 {Bytes} 字节", vaultId, files.Count, bytes.Length);
                }
            }
            finally
            {
                gate.Release();
            }

            // 重建 / 双检命中 / 新建三分支在出口统一核对条件请求：ETag 未变则 304，不重传包体。
            if (string.Equals(Request.Headers.IfNoneMatch.ToString(), etag, StringComparison.Ordinal))
            {
                Response.Headers.ETag = etag;
                return StatusCode(304);
            }

            Response.Headers.ETag = etag;
            return File(result.Bytes, "application/zip", $"vault-{vaultId}.zip");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "打包知识库失败：{VaultId}", vaultId);
            return StatusCode(500, new { error = _loc["Vault_ReadFailed"], message = ex.Message });
        }
    }
}
