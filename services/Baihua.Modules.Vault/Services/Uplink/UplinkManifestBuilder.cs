using System.Text;
using Baihua.Contracts.Uplink;

namespace Baihua.Modules.Vault.Services.Uplink;

/// <summary>清单构建结果：清单条目 + 路径到磁盘文件的映射 + 被跳过的文件原因。</summary>
public sealed record UplinkManifestBuildResult(
    List<HgManifestItem> Items,
    Dictionary<string, string> FullPathByPath,
    Dictionary<string, HgManifestItem> ItemByPath,
    List<UplinkConflictDto> Skipped,
    long TotalBytes,
    string ManifestHash);

/// <summary>
/// 扫描知识库 notes/ 目录生成上行清单。
/// 路径口径与花阁一致：正斜杠、去掉 notes/ 前缀与 .md 后缀、大小写不敏感去重。
/// </summary>
public static class UplinkManifestBuilder
{
    public const string NotesFolder = "notes";

    /// <summary>计算清单哈希（与花阁 UplinkSessionService.ComputeManifestHash 同算法）。</summary>
    public static string ComputeManifestHash(IEnumerable<HgManifestItem> items)
    {
        var builder = new StringBuilder();
        foreach (var item in items.OrderBy(i => i.Path, StringComparer.Ordinal))
        {
            builder.Append(item.Path).Append('\n')
                   .Append(item.Sha256.ToLowerInvariant()).Append('\n')
                   .Append(item.Size).Append('\n');
        }
        return UplinkCrypto.Sha256Hex(builder.ToString());
    }

    public static UplinkManifestBuildResult Build(string vaultPath, long maxNoteBytes, int maxNotes)
    {
        var items = new List<HgManifestItem>();
        var fullPathByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var itemByPath = new Dictionary<string, HgManifestItem>(StringComparer.OrdinalIgnoreCase);
        var skipped = new List<UplinkConflictDto>();
        long totalBytes = 0;

        var notesRoot = Path.Combine(vaultPath, NotesFolder);
        if (!Directory.Exists(notesRoot))
        {
            return new UplinkManifestBuildResult(items, fullPathByPath, itemByPath, skipped, 0, ComputeManifestHash(items));
        }

        foreach (var file in Directory.EnumerateFiles(notesRoot, "*.md", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(notesRoot, file);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part.StartsWith('.', StringComparison.Ordinal)))
            {
                continue;
            }

            var notePath = NormalizeNotePath(relative);
            if (string.IsNullOrEmpty(notePath))
            {
                continue;
            }

            if (fullPathByPath.ContainsKey(notePath))
            {
                skipped.Add(new UplinkConflictDto { Path = notePath, Reason = "本地路径重复" });
                continue;
            }

            long size;
            string content;
            try
            {
                var info = new FileInfo(file);
                size = info.Length;
                if (size <= 0)
                {
                    skipped.Add(new UplinkConflictDto { Path = notePath, Reason = "空文件" });
                    continue;
                }

                if (size > maxNoteBytes)
                {
                    skipped.Add(new UplinkConflictDto { Path = notePath, Reason = $"超过单篇上限 {maxNoteBytes} 字节" });
                    continue;
                }

                content = File.ReadAllText(file, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                skipped.Add(new UplinkConflictDto { Path = notePath, Reason = $"读取失败：{ex.Message}" });
                continue;
            }

            // 以「实际要发送的文本的 UTF-8 字节」计算哈希与体积，避免 BOM/换行差异导致花阁判为 hash-mismatch
            var bytes = Encoding.UTF8.GetBytes(content);
            if (bytes.Length == 0)
            {
                skipped.Add(new UplinkConflictDto { Path = notePath, Reason = "空文件" });
                continue;
            }

            if (bytes.Length > maxNoteBytes)
            {
                skipped.Add(new UplinkConflictDto { Path = notePath, Reason = $"超过单篇上限 {maxNoteBytes} 字节" });
                continue;
            }

            if (items.Count >= maxNotes)
            {
                skipped.Add(new UplinkConflictDto { Path = notePath, Reason = $"超过单次 {maxNotes} 篇上限" });
                continue;
            }

            items.Add(new HgManifestItem
            {
                Path = notePath,
                Sha256 = UplinkCrypto.Sha256Hex(bytes),
                Size = bytes.Length
            });
            itemByPath[notePath] = items[^1];
            fullPathByPath[notePath] = file;
            totalBytes += bytes.Length;
        }

        var hash = ComputeManifestHash(items);
        return new UplinkManifestBuildResult(items, fullPathByPath, itemByPath, skipped, totalBytes, hash);
    }

    /// <summary>读取笔记正文（上传时按需读取，避免整库驻留内存）。</summary>
    public static string ReadContent(string fullPath) => File.ReadAllText(fullPath, Encoding.UTF8);

    private static string NormalizeNotePath(string relativePath)
    {
        var path = relativePath.Replace('\\', '/').Trim();
        if (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^3];
        }

        return path.Trim('/');
    }
}
