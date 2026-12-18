using System.Net.Http.Json;
using System.Text.Json;
using Baihua.Contracts.Uplink;

namespace Baihua.Web.Services;

/// <summary>百花 → 花阁 上行（管理员直传）的 WebUI 客户端。</summary>
public partial class ApiService
{
    public async Task<UplinkStatusDto?> GetUplinkStatusAsync()
    {
        try
        {
            using var quick = new CancellationTokenSource(QuickCallTimeout);
            var response = await _httpClient.GetAsync("/api/vault-uplink/status", quick.Token);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<UplinkStatusDto>(quick.Token);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取花阁绑定状态失败");
            return null;
        }
    }

    public async Task<(UplinkStatusDto? status, string? error)> PairUplinkAsync(UplinkPairRequestDto request)
    {
        try
        {
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var response = await _httpClient.PostAsync("/api/vault-uplink/pair",
                JsonContent.Create(request), quick.Token);
            var body = await response.Content.ReadAsStringAsync(quick.Token);

            if (response.IsSuccessStatusCode)
            {
                return (await response.Content.ReadFromJsonAsync<UplinkStatusDto>(quick.Token), null);
            }

            return (null, ExtractError(body, response));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "绑定花阁失败");
            return (null, ex.Message);
        }
    }

    public async Task<(bool ok, string? error)> UnbindUplinkAsync()
    {
        try
        {
            using var quick = new CancellationTokenSource(QuickCallTimeout);
            var response = await _httpClient.PostAsync("/api/vault-uplink/unbind", null, quick.Token);
            if (response.IsSuccessStatusCode) return (true, null);
            var body = await response.Content.ReadAsStringAsync(quick.Token);
            return (false, ExtractError(body, response));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "解除花阁绑定失败");
            return (false, ex.Message);
        }
    }

    public async Task<List<UplinkVaultCandidateDto>> GetUplinkVaultsAsync()
    {
        try
        {
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var response = await _httpClient.GetAsync("/api/vault-uplink/vaults", quick.Token);
            if (!response.IsSuccessStatusCode) return new List<UplinkVaultCandidateDto>();
            return await response.Content.ReadFromJsonAsync<List<UplinkVaultCandidateDto>>(quick.Token)
                   ?? new List<UplinkVaultCandidateDto>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取可上行知识库失败");
            return new List<UplinkVaultCandidateDto>();
        }
    }

    public async Task<(string? jobId, string? error)> StartUplinkTransferAsync(UplinkTransferRequestDto request)
    {
        try
        {
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var response = await _httpClient.PostAsync("/api/vault-uplink/transfers",
                JsonContent.Create(request), quick.Token);
            var body = await response.Content.ReadAsStringAsync(quick.Token);

            if (!response.IsSuccessStatusCode) return (null, ExtractError(body, response));

            using var doc = JsonDocument.Parse(body);
            var jobId = doc.RootElement.TryGetProperty("jobId", out var id) ? id.GetString() : null;
            return (jobId, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "发起上行任务失败");
            return (null, ex.Message);
        }
    }

    public async Task<UplinkTransferJobDto?> GetUplinkJobAsync(string jobId)
    {
        try
        {
            using var quick = new CancellationTokenSource(QuickCallTimeout);
            var response = await _httpClient.GetAsync($"/api/vault-uplink/transfers/{Uri.EscapeDataString(jobId)}", quick.Token);
            if (!response.IsSuccessStatusCode) return null;
            return await response.Content.ReadFromJsonAsync<UplinkTransferJobDto>(quick.Token);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取上行任务失败: {JobId}", jobId);
            return null;
        }
    }

    public async Task<List<UplinkTransferJobDto>> GetUplinkJobsAsync()
    {
        try
        {
            using var quick = new CancellationTokenSource(QuickCallTimeout);
            var response = await _httpClient.GetAsync("/api/vault-uplink/transfers", quick.Token);
            if (!response.IsSuccessStatusCode) return new List<UplinkTransferJobDto>();
            return await response.Content.ReadFromJsonAsync<List<UplinkTransferJobDto>>(quick.Token)
                   ?? new List<UplinkTransferJobDto>();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取上行历史失败");
            return new List<UplinkTransferJobDto>();
        }
    }

    /// <summary>取消正在传输的任务。</summary>
    public async Task<(bool ok, string? error)> CancelUplinkTransferAsync(string jobId)
    {
        try
        {
            using var quick = new CancellationTokenSource(QuickCallTimeout);
            var response = await _httpClient.PostAsync($"/api/vault-uplink/transfers/{Uri.EscapeDataString(jobId)}/cancel", null, quick.Token);
            if (response.IsSuccessStatusCode) return (true, null);
            var body = await response.Content.ReadAsStringAsync(quick.Token);
            return (false, ExtractError(body, response));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "取消上行任务失败");
            return (false, ex.Message);
        }
    }

    /// <summary>按原参数重试，返回新任务 ID。</summary>
    public async Task<(string? jobId, string? error)> RetryUplinkTransferAsync(string jobId)
    {
        try
        {
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var response = await _httpClient.PostAsync($"/api/vault-uplink/transfers/{Uri.EscapeDataString(jobId)}/retry", null, quick.Token);
            var body = await response.Content.ReadAsStringAsync(quick.Token);
            if (!response.IsSuccessStatusCode) return (null, ExtractError(body, response));

            using var doc = JsonDocument.Parse(body);
            return (doc.RootElement.TryGetProperty("jobId", out var id) ? id.GetString() : null, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "重试上行任务失败");
            return (null, ex.Message);
        }
    }

    /// <summary>冲突详情（本地/云端正文）。</summary>
    public async Task<(UplinkConflictDetailDto? detail, string? error)> GetUplinkConflictAsync(string jobId, string path)
    {
        try
        {
            var escaped = string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var response = await _httpClient.GetAsync($"/api/vault-uplink/transfers/{Uri.EscapeDataString(jobId)}/conflicts/{escaped}", quick.Token);
            if (response.IsSuccessStatusCode)
            {
                return (await response.Content.ReadFromJsonAsync<UplinkConflictDetailDto>(quick.Token), null);
            }

            var body = await response.Content.ReadAsStringAsync(quick.Token);
            return (null, ExtractError(body, response));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取冲突详情失败");
            return (null, ex.Message);
        }
    }

    public async Task<List<string>> GetUplinkIgnoredAsync(string vaultId)
    {
        try
        {
            using var quick = new CancellationTokenSource(QuickCallTimeout);
            var response = await _httpClient.GetAsync($"/api/vault-uplink/vaults/{Uri.EscapeDataString(vaultId)}/ignored", quick.Token);
            if (!response.IsSuccessStatusCode) return new List<string>();
            return await response.Content.ReadFromJsonAsync<List<string>>(quick.Token) ?? new List<string>();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取忽略清单失败");
            return new List<string>();
        }
    }

    public async Task<(bool ok, string? error)> AddUplinkIgnoredAsync(string vaultId, string path)
    {
        try
        {
            using var quick = new CancellationTokenSource(QuickCallTimeout);
            var response = await _httpClient.PostAsync($"/api/vault-uplink/vaults/{Uri.EscapeDataString(vaultId)}/ignored",
                JsonContent.Create(new UplinkIgnoreRequestDto { Path = path }), quick.Token);
            if (response.IsSuccessStatusCode) return (true, null);
            var body = await response.Content.ReadAsStringAsync(quick.Token);
            return (false, ExtractError(body, response));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "忽略笔记失败");
            return (false, ex.Message);
        }
    }

    public async Task<(bool ok, string? error)> RemoveUplinkIgnoredAsync(string vaultId, string path)
    {
        try
        {
            using var quick = new CancellationTokenSource(QuickCallTimeout);
            var response = await _httpClient.DeleteAsync(
                $"/api/vault-uplink/vaults/{Uri.EscapeDataString(vaultId)}/ignored?path={Uri.EscapeDataString(path)}", quick.Token);
            if (response.IsSuccessStatusCode) return (true, null);
            var body = await response.Content.ReadAsStringAsync(quick.Token);
            return (false, ExtractError(body, response));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "取消忽略失败");
            return (false, ex.Message);
        }
    }

    private static string ExtractError(string body, HttpResponseMessage response)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
                return error.GetString() ?? $"HTTP {(int)response.StatusCode}";
        }
        catch
        {
            // 非 JSON 响应
        }

        return string.IsNullOrWhiteSpace(body) ? $"HTTP {(int)response.StatusCode}" : body;
    }
}
