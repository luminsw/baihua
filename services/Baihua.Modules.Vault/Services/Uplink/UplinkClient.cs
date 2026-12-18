using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Baihua.Contracts.Uplink;

namespace Baihua.Modules.Vault.Services.Uplink;

/// <summary>花阁返回的业务错误（携带 HTTP 状态码与花阁给的 error 文本）。</summary>
public sealed class UplinkRemoteException : Exception
{
    public int StatusCode { get; }

    public UplinkRemoteException(string message, int statusCode) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>
/// 花阁上行协议的 HTTP 客户端：负责拼签名头、发请求、解析 { error }。
/// 每个受保护请求都用来源私钥签名，签名原文与花阁逐字节一致。
/// </summary>
public sealed class UplinkClient
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<UplinkClient> _logger;

    public UplinkClient(IHttpClientFactory httpClientFactory, ILogger<UplinkClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private HttpClient CreateClient() => _httpClientFactory.CreateClient("BaihuaUplink");

    public async Task<HgPairResponse> PairAsync(
        Uri endpoint, string pairCode, string publicKeySpkiBase64, string platform, CancellationToken ct = default)
    {
        var body = new HgPairRequest
        {
            PairCode = pairCode,
            PublicKey = publicKeySpkiBase64,
            Platform = platform
        };

        var client = CreateClient();
        using var response = await client.PostAsJsonAsync(new Uri(endpoint, "/api/uplink/pair"), body, Json, ct);
        var text = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            throw new UplinkRemoteException(ExtractError(text, response.StatusCode), (int)response.StatusCode);
        }

        var result = JsonSerializer.Deserialize<HgPairResponse>(text, Json)
            ?? throw new UplinkRemoteException("花阁返回空响应", 502);

        return result;
    }

    public Task<HgPingResponse> PingAsync(Uri endpoint, UplinkBinding binding, CancellationToken ct = default)
        => SendSignedAsync<HgPingResponse>(endpoint, HttpMethod.Post, "/api/uplink/ping", binding, new { }, null, ct);

    public Task<HgSessionResponse> CreateSessionAsync(
        Uri endpoint, UplinkBinding binding, HgSessionRequest request, CancellationToken ct = default)
        => SendSignedAsync<HgSessionResponse>(endpoint, HttpMethod.Post, "/api/uplink/sessions", binding, request, null, ct);

    public Task<HgBatchResponse> UploadBatchAsync(
        Uri endpoint, UplinkBinding binding, string sessionId, string sessionToken, HgBatchRequest request, CancellationToken ct = default)
        => SendSignedAsync<HgBatchResponse>(
            endpoint,
            HttpMethod.Put,
            $"/api/uplink/sessions/{Uri.EscapeDataString(sessionId)}/notes",
            binding,
            request,
            sessionToken,
            ct);

    public Task<HgCommitResponse> CommitAsync(
        Uri endpoint, UplinkBinding binding, string sessionId, string sessionToken, string manifestHash, CancellationToken ct = default)
        => SendSignedAsync<HgCommitResponse>(
            endpoint,
            HttpMethod.Post,
            $"/api/uplink/sessions/{Uri.EscapeDataString(sessionId)}/commit",
            binding,
            new HgCommitRequest { ManifestHash = manifestHash },
            sessionToken,
            ct);

    public async Task AbortAsync(
        Uri endpoint, UplinkBinding binding, string sessionId, string sessionToken, CancellationToken ct = default)
    {
        try
        {
            await SendSignedAsync<JsonElement>(
                endpoint,
                HttpMethod.Post,
                $"/api/uplink/sessions/{Uri.EscapeDataString(sessionId)}/abort",
                binding,
                new { },
                sessionToken,
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "放弃花阁上行会话失败（忽略）：{SessionId}", sessionId);
        }
    }

    /// <summary>签名读取云端一篇笔记；笔记或库不存在时抛 StatusCode=404 的 UplinkRemoteException。</summary>
    public async Task<UplinkRemoteNoteDto> ReadNoteAsync(
        Uri endpoint, UplinkBinding binding, string industry, string vaultName, string notePath, CancellationToken ct = default)
    {
        var escapedPath = string.Join('/', notePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        return await SendSignedAsync<UplinkRemoteNoteDto>(
            endpoint,
            HttpMethod.Get,
            $"/api/uplink/notes/{Uri.EscapeDataString(industry)}/{Uri.EscapeDataString(vaultName)}/{escapedPath}",
            binding,
            null,
            null,
            ct,
            // 花阁用 Request.Path.Value（已解码）拼签名原文：中文行业/库名必须按未转义形式签名
            canonicalPathAndQuery: $"/api/uplink/notes/{industry}/{vaultName}/{notePath}");
    }

    private async Task<T> SendSignedAsync<T>(
        Uri endpoint,
        HttpMethod method,
        string path,
        UplinkBinding binding,
        object? body,
        string? sessionToken,
        CancellationToken ct,
        string? canonicalPathAndQuery = null)
    {
        var uri = new Uri(endpoint, path);
        // GET 不带请求体：bodyHash 取空串哈希，与花阁 ReadBodyAsync 读到空内容的口径一致
        var bytes = body == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body, Json));

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = UplinkCrypto.NewNonce();
        var canonical = UplinkCrypto.BuildCanonical(
            method.Method,
            canonicalPathAndQuery ?? uri.PathAndQuery,
            timestamp,
            nonce,
            UplinkCrypto.Sha256Hex(bytes),
            binding.SourceId);
        var signature = UplinkCrypto.Sign(binding.PrivateKeyPkcs8, canonical);

        var client = CreateClient();
        using var request = new HttpRequestMessage(method, uri);
        if (body != null)
        {
            request.Content = new ByteArrayContent(bytes)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } }
            };
        }
        request.Headers.TryAddWithoutValidation(UplinkCrypto.SourceIdHeader, binding.SourceId);
        request.Headers.TryAddWithoutValidation(UplinkCrypto.TimestampHeader, timestamp.ToString());
        request.Headers.TryAddWithoutValidation(UplinkCrypto.NonceHeader, nonce);
        request.Headers.TryAddWithoutValidation(UplinkCrypto.SignatureHeader, signature);
        if (!string.IsNullOrWhiteSpace(sessionToken))
        {
            request.Headers.TryAddWithoutValidation(UplinkCrypto.SessionHeader, sessionToken);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var text = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new UplinkRemoteException("凭据校验失败（来源可能已被吊销）", 401);
            }

            throw new UplinkRemoteException(ExtractError(text, response.StatusCode), (int)response.StatusCode);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new UplinkRemoteException("花阁返回空响应", 502);
        }

        return JsonSerializer.Deserialize<T>(text, Json)
            ?? throw new UplinkRemoteException("花阁返回内容无法解析", 502);
    }

    private static string ExtractError(string text, HttpStatusCode status)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("error", out var error) &&
                    error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString() ?? $"HTTP {(int)status}";
                }
            }
            catch (JsonException)
            {
                // 非 JSON（例如网关错误页），退化为状态码
            }
        }

        return $"HTTP {(int)status} {status}";
    }
}
