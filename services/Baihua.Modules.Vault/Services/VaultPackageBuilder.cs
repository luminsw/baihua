using System.Collections.Concurrent;
using System.IO.Compression;

namespace Baihua.Modules.Vault.Services;

/// <summary>
/// 整库 ZIP 打包的纯逻辑（不依赖控制器/DI），便于单测验证条目收集与 ZIP 格式。
/// 条目使用 store-only（不压缩，方式 0），与三端最小解压编解码器互通。
/// </summary>
internal static class VaultPackageBuilder
{
    public sealed record PackageFile(string RelPath, string FullPath);

    /// <summary>图片二进制扩展名（.md/.json 为文本资源，不在此列）。</summary>
    public static readonly HashSet<string> BinaryImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".bmp", ".ico"
    };

    public static List<PackageFile> CollectFiles(
        string basePath,
        HashSet<string> allowedExtensions,
        HashSet<string> excludedDirs,
        bool includeImages = true)
    {
        var result = new List<PackageFile>();
        var notesPath = System.IO.Path.Combine(basePath, "notes");
        var cardsPath = System.IO.Path.Combine(basePath, "cards");

        if (System.IO.Directory.Exists(notesPath))
        {
            CollectDir(notesPath, notesPath, "", allowedExtensions, excludedDirs, result, includeImages);
        }
        if (System.IO.Directory.Exists(cardsPath))
        {
            CollectDir(cardsPath, cardsPath, "cards/", allowedExtensions, excludedDirs, result, includeImages);
        }
        if (result.Count == 0 && !System.IO.Directory.Exists(notesPath) && !System.IO.Directory.Exists(cardsPath))
        {
            CollectDir(basePath, basePath, "", allowedExtensions, excludedDirs, result, includeImages);
        }
        return result;
    }

    private static void CollectDir(
        string root,
        string current,
        string prefix,
        HashSet<string> allowedExtensions,
        HashSet<string> excludedDirs,
        List<PackageFile> result,
        bool includeImages)
    {
        foreach (var dir in System.IO.Directory.GetDirectories(current))
        {
            if (excludedDirs.Contains(System.IO.Path.GetFileName(dir)))
            {
                continue;
            }
            CollectDir(root, dir, prefix, allowedExtensions, excludedDirs, result, includeImages);
        }

        foreach (var file in System.IO.Directory.GetFiles(current))
        {
            var ext = System.IO.Path.GetExtension(file);
            if (!allowedExtensions.Contains(ext))
            {
                continue;
            }
            // 开关关闭时不把图片二进制打进官网包（资源有限）；文本 .md/.json 仍纳入。
            if (!includeImages && BinaryImageExtensions.Contains(ext))
            {
                continue;
            }
            var rel = prefix + file.Substring(root.Length).TrimStart('/', '\\').Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(rel))
            {
                continue;
            }
            if (new System.IO.FileInfo(file).Length == 0)
            {
                continue;
            }
            result.Add(new PackageFile(rel, file));
        }
    }

    public static long SourceLastWriteTicks(List<PackageFile> files) =>
        files.Count == 0
            ? 0 // 空库用稳定哨兵值，保证空包可被缓存、不会每次重新打包
            : files.Max(f => System.IO.File.GetLastWriteTimeUtc(f.FullPath).Ticks);

    public static byte[] BuildPackage(List<PackageFile> files)
    {
        using var ms = new System.IO.MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                // NoCompression：不压缩（方式 0），保证与三端 store-only 解压编解码器互通。
                var entry = archive.CreateEntry(file.RelPath, CompressionLevel.NoCompression);
                using var entryStream = entry.Open();
                using var sourceStream = System.IO.File.OpenRead(file.FullPath);
                sourceStream.CopyTo(entryStream);
            }
        }
        return ms.ToArray();
    }
}
