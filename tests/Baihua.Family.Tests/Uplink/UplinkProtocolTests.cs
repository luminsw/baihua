using System.Security.Cryptography;
using System.Text;
using Baihua.Core.Security;
using Baihua.Data;
using Baihua.Modules.Vault.Services.Uplink;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Uplink;

/// <summary>
/// 百花侧上行协议的不变量：签名能被花阁口径验证、清单路径/哈希与花阁一致、
/// 私钥落库前确实被加密。
/// </summary>
public class UplinkProtocolTests
{
    // ---------- 签名 ----------

    [Fact]
    public void Signature_VerifiesWithHuaGeRules()
    {
        var key = UplinkCrypto.CreateKeyPair();
        var canonical = UplinkCrypto.BuildCanonical("POST", "/api/uplink/ping", 1_700_000_000, "nonce-1", "hash", "ul_1");
        var signature = UplinkCrypto.Sign(key.Pkcs8Base64, canonical);

        Assert.True(VerifyLikeHuaGe(key.SpkiBase64, canonical, signature));
    }

    [Fact]
    public void Canonical_ExactLayout()
    {
        var canonical = UplinkCrypto.BuildCanonical("get", "/api/uplink/status", 42, "n", "sha", "ul_x");
        Assert.Equal("GET\n/api/uplink/status\n42\nn\nsha\nul_x", canonical);
    }

    [Fact]
    public void Fingerprint_MatchesHuaGeFormula()
    {
        var key = UplinkCrypto.CreateKeyPair();
        var spki = Convert.FromBase64String(key.SpkiBase64);
        var expected = Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant()[..16];
        Assert.Equal(expected, key.Fingerprint);
    }

    // ---------- 清单 ----------

    [Fact]
    public void Manifest_ScansOnlyNotesAndNormalizesPaths()
    {
        var vaultPath = CreateVault();
        try
        {
            var build = UplinkManifestBuilder.Build(vaultPath, 1024 * 1024, 20000);

            Assert.Equal(new[] { "sub/头痛" }, build.Items.Select(i => i.Path));
            Assert.False(build.FullPathByPath.ContainsKey("cards/不该上传"));
            Assert.Empty(build.Skipped);
            Assert.True(build.Items[0].Size > 0);
            Assert.Equal(UplinkCrypto.Sha256Hex(Encoding.UTF8.GetBytes("头疼\n")), build.Items[0].Sha256);
        }
        finally
        {
            Directory.Delete(vaultPath, true);
        }
    }

    [Fact]
    public void Manifest_SkipsEmptyAndOversizedNotes()
    {
        var vaultPath = CreateVault();
        try
        {
            File.WriteAllText(Path.Combine(vaultPath, "notes", "empty.md"), "");
            File.WriteAllText(Path.Combine(vaultPath, "notes", "big.md"), new string('x', 200));

            var build = UplinkManifestBuilder.Build(vaultPath, 100, 20000);

            Assert.Single(build.Items); // 只有 sub/头痛 在限额内
            Assert.Equal(2, build.Skipped.Count);
            Assert.Contains(build.Skipped, s => s.Reason.Contains("空文件"));
            Assert.Contains(build.Skipped, s => s.Reason.Contains("上限"));
        }
        finally
        {
            Directory.Delete(vaultPath, true);
        }
    }

    [Fact]
    public void ManifestHash_IsOrderIndependent_AndSizeSensitive()
    {
        var a = new Baihua.Contracts.Uplink.HgManifestItem { Path = "a", Sha256 = new string('a', 64), Size = 1 };
        var b = new Baihua.Contracts.Uplink.HgManifestItem { Path = "b", Sha256 = new string('b', 64), Size = 2 };

        Assert.Equal(
            UplinkManifestBuilder.ComputeManifestHash(new[] { a, b }),
            UplinkManifestBuilder.ComputeManifestHash(new[] { b, a }));

        Assert.NotEqual(
            UplinkManifestBuilder.ComputeManifestHash(new[] { a, b }),
            UplinkManifestBuilder.ComputeManifestHash(new[]
            {
                a,
                new Baihua.Contracts.Uplink.HgManifestItem { Path = "b", Sha256 = new string('b', 64), Size = 3 }
            }));
    }

    // ---------- 凭据存储 ----------

    [Fact]
    public async Task TargetStore_EncryptsPrivateKeyAtRest_AndSupportsUnbind()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var options = new DbContextOptionsBuilder<VaultDbContext>()
            .UseSqlite(connection)
            .Options;

        await using (var db = new VaultDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
        }

        var factory = new PooledDbContextFactory<VaultDbContext>(options);
        var protection = new ApiKeyProtectionService(NullLogger<ApiKeyProtectionService>.Instance);
        var store = new UplinkTargetStore(factory, protection, NullLogger<UplinkTargetStore>.Instance);

        var key = UplinkCrypto.CreateKeyPair();
        await store.SaveAsync(new UplinkBindingInput(
            "ul_test", "百花@家", "https://example.test", "中医", new[] { "中医" }, null,
            false, false, key.Fingerprint, key.Pkcs8Base64));

        var binding = await store.GetActiveAsync();
        Assert.NotNull(binding);
        Assert.Equal("ul_test", binding!.SourceId);
        Assert.Equal(key.Pkcs8Base64, binding.PrivateKeyPkcs8);

        await using (var db = new VaultDbContext(options))
        {
            var row = await db.UplinkTargets.SingleAsync();
            Assert.NotEqual(key.Pkcs8Base64, row.PrivateKeyEncrypted);
            Assert.DoesNotContain("PRIVATE KEY", row.PrivateKeyEncrypted);
        }

        Assert.True(await store.RemoveActiveAsync());
        Assert.Null(await store.GetActiveAsync());

        // 同一来源重新绑定：SourceId 唯一索引不能冲突，库里只留一行
        await store.SaveAsync(new UplinkBindingInput(
            "ul_test", "百花@家", "https://example.test", "中医", new[] { "中医" }, null,
            false, false, key.Fingerprint, key.Pkcs8Base64));
        await store.SaveAsync(new UplinkBindingInput(
            "ul_test", "百花@家-新", "https://example.test", "中医", new[] { "中医" }, null,
            false, false, key.Fingerprint, key.Pkcs8Base64));

        await using (var db = new VaultDbContext(options))
        {
            Assert.Single(await db.UplinkTargets.ToListAsync());
        }

        var rebound = await store.GetActiveAsync();
        Assert.Equal("百花@家-新", rebound!.SourceName);
    }

    // ---------- helpers ----------

    /// <summary>完全按花阁 UplinkCrypto.VerifySignature 的做法验签。</summary>
    private static bool VerifyLikeHuaGe(string spkiBase64, string canonical, string signatureBase64)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spkiBase64), out _);
        return ecdsa.VerifyData(
            Encoding.UTF8.GetBytes(canonical),
            Convert.FromBase64String(signatureBase64),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static string CreateVault()
    {
        var root = Path.Combine(Path.GetTempPath(), "bh-uplink-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "notes", "sub"));
        Directory.CreateDirectory(Path.Combine(root, "cards"));

        File.WriteAllText(Path.Combine(root, "notes", "sub", "头痛.md"), "头疼\n");
        File.WriteAllText(Path.Combine(root, "cards", "不该上传.md"), "卡片");

        return root;
    }
}
