using System.Security.Cryptography;
using System.Text;

namespace Baihua.Modules.Vault.Services.Uplink;

/// <summary>本地生成的 P-256 密钥材料（私钥只以 PKCS8 base64 形式短暂存在于内存/加密库）。</summary>
public sealed record UplinkKeyMaterial(string SpkiBase64, string Pkcs8Base64, string Fingerprint);

/// <summary>
/// 上行请求的签名与哈希工具，必须与花阁 UplinkCrypto 保持逐字节一致：
/// canonical = METHOD\npathAndQuery\ntimestamp\nnonce\nsha256hex(body)\nsourceId
/// </summary>
public static class UplinkCrypto
{
    public const string SignatureHeader = "X-HG-Signature";
    public const string SourceIdHeader = "X-HG-Source-Id";
    public const string TimestampHeader = "X-HG-Timestamp";
    public const string NonceHeader = "X-HG-Nonce";
    public const string SessionHeader = "X-HG-Session";

    public static UplinkKeyMaterial CreateKeyPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spki = ecdsa.ExportSubjectPublicKeyInfo();
        var pkcs8 = ecdsa.ExportPkcs8PrivateKey();
        return new UplinkKeyMaterial(
            Convert.ToBase64String(spki),
            Convert.ToBase64String(pkcs8),
            Fingerprint(spki));
    }

    /// <summary>公钥指纹：SPKI 的 SHA-256 前 8 字节（16 位十六进制），与花阁口径一致。</summary>
    public static string Fingerprint(byte[] spki)
        => Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant()[..16];

    public static string Sha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Sha256Hex(string value)
        => Sha256Hex(Encoding.UTF8.GetBytes(value));

    public static string BuildCanonical(
        string method,
        string pathAndQuery,
        long timestamp,
        string nonce,
        string bodySha256Hex,
        string sourceId)
        => $"{method.ToUpperInvariant()}\n{pathAndQuery}\n{timestamp}\n{nonce}\n{bodySha256Hex}\n{sourceId}";

    /// <summary>ECDSA P-256 + SHA256，IEEE P1363 定长编码，base64。</summary>
    public static string Sign(string pkcs8Base64, string canonical)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Convert.FromBase64String(pkcs8Base64), out _);
        var signature = ecdsa.SignData(
            Encoding.UTF8.GetBytes(canonical),
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Convert.ToBase64String(signature);
    }

    public static string NewNonce()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>规范化用户输入的配对码：去分隔符、转大写。</summary>
    public static string NormalizePairCode(string? code)
        => (code ?? "").Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
}
