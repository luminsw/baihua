using System.IO.Compression;
using Baihua.Modules.Vault.Services;
using Xunit;

namespace Baihua.Family.Tests.Services;

public class VaultPackageBuilderTests : IDisposable
{
    private readonly string _root;
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".json", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".bmp", ".ico"
    };
    private static readonly HashSet<string> ExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".obsidian", ".trash", "node_modules", ".DS_Store"
    };

    public VaultPackageBuilderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "vault-pkg-" + Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public void CollectFiles_IncludesAllowedTextAndBinary_ExcludesUnknownAndEmptyAndHiddenDirs()
    {
        Directory.CreateDirectory(Path.Combine(_root, "notes"));
        Directory.CreateDirectory(Path.Combine(_root, "cards"));
        Directory.CreateDirectory(Path.Combine(_root, ".obsidian"));

        File.WriteAllText(Path.Combine(_root, "notes", "a.md"), "# A");
        File.WriteAllText(Path.Combine(_root, "cards", "b.json"), "[]");
        File.WriteAllBytes(Path.Combine(_root, "notes", "pic.png"), new byte[] { 1, 2, 3 });
        File.WriteAllText(Path.Combine(_root, "notes", "skip.txt"), "nope");
        File.WriteAllText(Path.Combine(_root, "notes", "empty.md"), "");
        File.WriteAllText(Path.Combine(_root, ".obsidian", "secret.md"), "hidden");

        var files = VaultPackageBuilder.CollectFiles(_root, Allowed, ExcludedDirs);

        var relPaths = files.Select(f => f.RelPath).OrderBy(p => p).ToArray();
        Assert.Contains("a.md", relPaths);
        Assert.Contains("cards/b.json", relPaths);
        Assert.Contains("pic.png", relPaths);
        Assert.DoesNotContain("skip.txt", relPaths);
        Assert.DoesNotContain("empty.md", relPaths);
        Assert.DoesNotContain(relPaths, p => p.StartsWith(".obsidian/", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildPackage_UsesStoreOnlyRoundTripsContent()
    {
        Directory.CreateDirectory(Path.Combine(_root, "notes"));
        Directory.CreateDirectory(Path.Combine(_root, "cards"));
        File.WriteAllText(Path.Combine(_root, "notes", "a.md"), "笔记正文");
        File.WriteAllText(Path.Combine(_root, "cards", "b.json"), "[]");

        var files = VaultPackageBuilder.CollectFiles(_root, Allowed, ExcludedDirs);
        var bytes = VaultPackageBuilder.BuildPackage(files);

        using var ms = new MemoryStream(bytes);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.Equal(2, archive.Entries.Count);

        foreach (var entry in archive.Entries)
        {
            // 跨端兼容：必须为不压缩（方式 0），客户端 store-only 解码器可解。
            Assert.Equal(0, (int)entry.CompressionMethod);
        }

        var note = archive.GetEntry("a.md")!;
        using var reader = new StreamReader(note.Open());
        Assert.Equal("笔记正文", reader.ReadToEnd());
    }

    [Fact]
    public void SourceLastWriteTicks_EmptyVaultIsStableZero_SourceFileIsPositive()
    {
        var empty = VaultPackageBuilder.SourceLastWriteTicks(new List<VaultPackageBuilder.PackageFile>());
        Assert.Equal(0, empty);

        Directory.CreateDirectory(Path.Combine(_root, "notes"));
        File.WriteAllText(Path.Combine(_root, "notes", "a.md"), "x");
        var files = VaultPackageBuilder.CollectFiles(_root, Allowed, ExcludedDirs);
        Assert.True(VaultPackageBuilder.SourceLastWriteTicks(files) > 0);
    }

    [Fact]
    public void CollectFiles_IncludeImagesFalse_ExcludesBinaryImageKeepsText()
    {
        Directory.CreateDirectory(Path.Combine(_root, "notes"));
        File.WriteAllText(Path.Combine(_root, "notes", "a.md"), "# A");
        File.WriteAllText(Path.Combine(_root, "notes", "data.json"), "[]");
        File.WriteAllBytes(Path.Combine(_root, "notes", "pic.png"), new byte[] { 1, 2, 3 });

        var withoutImages = VaultPackageBuilder.CollectFiles(_root, Allowed, ExcludedDirs, includeImages: false);
        var relWithout = withoutImages.Select(f => f.RelPath).ToArray();
        Assert.Contains("a.md", relWithout);
        Assert.Contains("data.json", relWithout);
        Assert.DoesNotContain("pic.png", relWithout);

        var withImages = VaultPackageBuilder.CollectFiles(_root, Allowed, ExcludedDirs, includeImages: true);
        Assert.Contains(withImages.Select(f => f.RelPath), r => r == "pic.png");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
