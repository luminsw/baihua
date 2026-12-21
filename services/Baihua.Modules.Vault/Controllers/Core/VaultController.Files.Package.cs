using System.Collections.Concurrent;
using Baihua.Modules.Vault.Services;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Vault.Controllers;

public partial class VaultController
{
    /// <summary>
    /// 服务端整库包缓存：首取打包，后续复用；按库内最新修改时间失效重建。
    /// </summary>
    private sealed record PackageCacheEntry(byte[] Bytes, long SourceLastWriteTicks);
    private static readonly ConcurrentDictionary<string, PackageCacheEntry> _packageCache = new();

    /// <summary>
    /// 整库打包下载（供花阁官网客户端使用；百花客户端维持逐文件 /mg/file 不变）。
    /// 一次 ZIP 返回库内允许扩展名条目；客户端解压后对照 /mg/manifest 应用 upsert/delete。
    /// </summary>
    [HttpGet("package")]
    public IActionResult GetVaultPackage([FromQuery] string vaultId, [FromQuery] string? deviceId = null)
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
            var files = VaultPackageBuilder.CollectFiles(baseVaultPath, AllowedExtensions, ExcludedDirs);
            var sourceTicks = VaultPackageBuilder.SourceLastWriteTicks(files);

            if (_packageCache.TryGetValue(vaultId, out var cached) && cached.SourceLastWriteTicks >= sourceTicks)
            {
                return File(cached.Bytes, "application/zip", $"vault-{vaultId}.zip");
            }

            var bytes = VaultPackageBuilder.BuildPackage(files);
            _packageCache[vaultId] = new PackageCacheEntry(bytes, sourceTicks);
            _logger.LogInformation("打包知识库：{VaultId}，条目 {Count}，包大小 {Bytes} 字节", vaultId, files.Count, bytes.Length);
            return File(bytes, "application/zip", $"vault-{vaultId}.zip");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "打包知识库失败：{VaultId}", vaultId);
            return StatusCode(500, new { error = _loc["Vault_ReadFailed"], message = ex.Message });
        }
    }
}
