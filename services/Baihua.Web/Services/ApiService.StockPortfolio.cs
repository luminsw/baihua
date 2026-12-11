using System.Net.Http.Json;
using Baihua.Contracts.Stock;

namespace Baihua.Web.Services;

/// <summary>股票账本（持仓）接口实现：全部走规则计算，不调模型。</summary>
public partial class ApiService
{
    public async Task<StockPortfolioResponse> GetStockPortfolioAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockPortfolioResponse>(linked.Token)
               ?? new StockPortfolioResponse();
    }

    public async Task<List<string>> GetStockAccountsAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio/accounts", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<string>>(linked.Token) ?? new List<string>();
    }

    public async Task<List<StockCashDto>> GetStockCashesAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio/cash", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<StockCashDto>>(linked.Token) ?? new List<StockCashDto>();
    }

    public async Task<StockMutationResult> SetStockCashAsync(StockCashRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/cash", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockMutationResult> RecordStockDividendAsync(StockDividendRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/dividend", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    /// <summary>登记送股 / 转增 / 配股（股数增加、成本价重算）</summary>
    public async Task<StockMutationResult> RecordStockBonusAsync(StockBonusRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/bonus", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockCapitalFlowPageDto> GetStockCapitalFlowsAsync(StockCapitalFlowQuery? query = null, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var q = query ?? new StockCapitalFlowQuery();
        // 只带非空条件：空参数会让后端收到 from=&to= 这类垃圾值，绑定失败就整页 400
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(q.Account)) parts.Add($"account={Uri.EscapeDataString(q.Account.Trim())}");
        if (!string.IsNullOrWhiteSpace(q.Type)) parts.Add($"type={Uri.EscapeDataString(q.Type.Trim())}");
        if (q.From is { } from) parts.Add($"from={from:yyyy-MM-dd}");
        if (q.To is { } to) parts.Add($"to={to:yyyy-MM-dd}");
        if (q.Page > 0) parts.Add($"page={q.Page}");
        if (q.PageSize > 0) parts.Add($"pageSize={q.PageSize}");
        var url = "/api/stock/portfolio/capital" + (parts.Count == 0 ? "" : "?" + string.Join("&", parts));

        var response = await GetWithMetricsAsync(url, linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockCapitalFlowPageDto>(linked.Token)
               ?? new StockCapitalFlowPageDto();
    }

    public async Task<StockMutationResult> RecordStockCapitalFlowAsync(StockCapitalFlowRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/capital", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockMutationResult> DeleteStockCapitalFlowAsync(int id, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await DeleteWithMetricsAsync($"/api/stock/portfolio/capital/{id}", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockSnapshotSeriesDto> GetStockSnapshotsAsync(int days = 180, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync($"/api/stock/portfolio/snapshots?days={days}", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockSnapshotSeriesDto>(linked.Token)
               ?? new StockSnapshotSeriesDto();
    }

    public async Task<StockMutationResult> TakeStockSnapshotAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/snapshots", JsonContent.Create(new { }), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockMutationResult> TransferStockCapitalAsync(
        StockCapitalTransferRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/capital/transfer",
            JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockSnapshotBackfillResult> BackfillStockSnapshotAsync(
        StockSnapshotBackfillRequest request, CancellationToken cancellationToken = default)
    {
        // 补录要逐只拉历史 K 线，给足时间（与回放同档）
        using var slow = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, slow.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/snapshots/backfill",
            JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockSnapshotBackfillResult>(linked.Token)
               ?? new StockSnapshotBackfillResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockPerformanceDto> GetStockPerformanceAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio/performance", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockPerformanceDto>(linked.Token) ?? new StockPerformanceDto();
    }

    public async Task<StockRuleReviewDto> GetStockRuleReviewAsync(int days = 60, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync($"/api/stock/portfolio/rule-review?days={days}", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockRuleReviewDto>(linked.Token) ?? new StockRuleReviewDto();
    }

    /// <summary>AI 建议复盘：历史推荐之后 5/20 日涨跌与方向命中率（K 线最多 40 个代码，超时给足 90 秒）</summary>
    public async Task<StockAiReviewDto> GetStockAiReviewAsync(int days = 90, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync($"/api/stock/portfolio/ai-review?days={days}", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockAiReviewDto>(linked.Token) ?? new StockAiReviewDto();
    }

    /// <summary>策略回测：历史日 K 重演规则（与实盘共用 ApplyRules），拉 K 线慢，超时给足 90 秒</summary>
    public async Task<StockBacktestResultDto> GetStockBacktestAsync(int days = 365, string? codes = null, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var qs = $"days={days}";
        if (!string.IsNullOrWhiteSpace(codes))
        {
            qs += $"&codes={Uri.EscapeDataString(codes)}";
        }
        var response = await GetWithMetricsAsync($"/api/stock/portfolio/backtest?{qs}", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockBacktestResultDto>(linked.Token) ?? new StockBacktestResultDto();
    }

    // ── 影子模拟盘 ────────────────────────────────────────────────

    public async Task<StockShadowPortfolioDto> GetStockShadowPortfolioAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/shadow/portfolio", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockShadowPortfolioDto>(linked.Token) ?? new StockShadowPortfolioDto();
    }

    public async Task<StockShadowResult> RecordStockShadowTradeAsync(StockShadowTradeRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/shadow/trade", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockShadowResult>(linked.Token) ?? new StockShadowResult();
    }

    public async Task<StockShadowResult> TakeStockShadowSnapshotAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/shadow/snapshot", null, linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockShadowResult>(linked.Token) ?? new StockShadowResult();
    }

    public async Task<List<StockShadowSnapshotDto>> GetStockShadowNavAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/shadow/nav", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<StockShadowSnapshotDto>>(linked.Token) ?? new List<StockShadowSnapshotDto>();
    }

    public async Task<List<StockShadowTradeDto>> GetStockShadowTradesAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/shadow/trades", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<StockShadowTradeDto>>(linked.Token) ?? new List<StockShadowTradeDto>();
    }

    public async Task<StockShadowConfigDto> GetStockShadowConfigAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/shadow/config", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockShadowConfigDto>(linked.Token) ?? new StockShadowConfigDto();
    }

    public async Task<StockShadowResult> UpdateStockShadowConfigAsync(StockShadowConfigDto request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        EnsurePrimaryBaseAddress();
        var response = await _httpClient.PutAsync("/api/stock/shadow/config", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockShadowResult>(linked.Token) ?? new StockShadowResult();
    }

    public async Task<StockTradePlanResponse> GetStockTradePlansAsync(IEnumerable<string> codes, decimal maxPositionPct = 0m, CancellationToken cancellationToken = default)
    {
        var list = string.Join(',', codes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()));
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        // 逗号是保留字符，代码里只可能是数字与字母，但统一编码一次免得将来代码带点（如 00700.HK）
        var url = $"/api/stock/trade-plan?codes={Uri.EscapeDataString(list)}";
        if (maxPositionPct > 0) url += $"&maxPositionPct={maxPositionPct.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        var response = await GetWithMetricsAsync(url, linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockTradePlanResponse>(linked.Token) ?? new StockTradePlanResponse();
    }

    public async Task<StockRuleTuningDto> GetStockRuleTuningAsync(int days = 180, string? thresholds = null, int minHoldings = 0, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var url = $"/api/stock/portfolio/rule-tuning?days={days}";
        if (!string.IsNullOrWhiteSpace(thresholds)) url += $"&thresholds={Uri.EscapeDataString(thresholds)}";
        if (minHoldings > 0) url += $"&minHoldings={minHoldings}";
        var response = await GetWithMetricsAsync(url, linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockRuleTuningDto>(linked.Token) ?? new StockRuleTuningDto();
    }

    public async Task<StockDiagnosticsDto> GetStockDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio/diagnostics", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockDiagnosticsDto>(linked.Token) ?? new StockDiagnosticsDto();
    }

    /// <summary>
    /// 估值分位：一只票要拉 1400 行日度估值，服务端按 4 路并发，40 只最坏十几秒。
    /// 给 60 秒上限而不是无限等——面板宁可显示「取数超时，重试」，也别让整页跟着转圈。
    /// </summary>
    public async Task<StockValuationResponse> GetStockValuationsAsync(IEnumerable<string> codes, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var list = string.Join(',', codes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => Uri.EscapeDataString(c.Trim())));
        var response = await GetWithMetricsAsync($"/api/stock/valuation?codes={list}", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockValuationResponse>(linked.Token) ?? new StockValuationResponse();
    }

    public async Task<StockTradeImportResult> ImportStockTradesAsync(StockTradeImportRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/trades/import", JsonContent.Create(request), linked.Token);
        // 400 也带结构化结果（全部被拒时），所以先读 body 再判状态码
        var result = await response.Content.ReadFromJsonAsync<StockTradeImportResult>(linked.Token)
                     ?? new StockTradeImportResult { Success = false, Message = "服务端无响应" };
        if (!response.IsSuccessStatusCode) result.Success = false;
        return result;
    }

    public async Task<StockPnlAttributionDto> GetStockPnlAttributionAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio/pnl-attribution", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockPnlAttributionDto>(linked.Token) ?? new StockPnlAttributionDto();
    }

    public async Task<StockReconciliationDto> GetStockReconciliationAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio/reconciliation", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockReconciliationDto>(linked.Token) ?? new StockReconciliationDto();
    }

    /// <summary>
    /// 导出账本，直接把原始字节交给调用方（不在这里反序列化）。
    ///
    /// 为什么要绕开 DTO：后端 <c>WriteExportAsync</c> 是流式的，但前端若先
    /// <c>ReadFromJsonAsync&lt;StockLedgerExportDto&gt;</c>、再 <c>Serialize</c> 成字符串、
    /// 再 <c>Uri.EscapeDataString</c> 塞进 <c>data:</c> URL，内存会「整份对象 + 整份字符串 + 转义串」
    /// 三连翻倍，且 <c>data:</c> URL 有长度上限（大账本下浏览器会静默截断或直接失败）。
    /// 这里只把流读成字节，下载走 <c>URL.createObjectURL(blob)</c>，前端内存与文件大小同量级。
    /// </summary>
    public async Task<StockLedgerDownload> DownloadStockLedgerAsync(DateTime? sinceUtc = null, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var path = "/api/stock/portfolio/export";
        if (sinceUtc.HasValue)
        {
            // 后端按 UTC 过滤 CreatedAt；带 Z 的 ISO 串能被 [FromQuery] DateTime? 绑成 Kind=Utc。
            // 用 Uri.EscapeDataString 而不是手拼：Kestrel 会拒绝含空格/未编码冒号的请求目标。
            var utc = sinceUtc.Value.Kind == DateTimeKind.Utc
                ? sinceUtc.Value
                : sinceUtc.Value.ToUniversalTime();
            path += "?since=" + Uri.EscapeDataString(
                utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture));
        }
        var response = await GetWithMetricsAsync(path, linked.Token);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(linked.Token);
        // 档位由响应头带过来（后端流式写出，体里读档位要先反序列化整份 JSON）
        var mode = response.Headers.TryGetValues("X-Export-Mode", out var values)
            ? values.FirstOrDefault()
            : null;
        return new StockLedgerDownload(bytes, mode);
    }

    public async Task<StockLedgerRestoreResult> RestoreStockLedgerAsync(StockLedgerRestoreRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/restore", JsonContent.Create(request), linked.Token);
        // 400 也带结构化原因（不是本系统备份 / 版本不认识），先读 body 再判状态码
        var result = await response.Content.ReadFromJsonAsync<StockLedgerRestoreResult>(linked.Token)
                     ?? new StockLedgerRestoreResult { Success = false, Message = "服务端无响应" };
        if (!response.IsSuccessStatusCode) result.Success = false;
        return result;
    }

    public async Task<StockBackupResultDto> CreateStockBackupAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/backup", JsonContent.Create(new { }), linked.Token);
        var result = await response.Content.ReadFromJsonAsync<StockBackupResultDto>(linked.Token)
                     ?? new StockBackupResultDto { Success = false, Message = "服务端无响应" };
        if (!response.IsSuccessStatusCode) result.Success = false;
        return result;
    }

    public async Task<StockBackupListDto> GetStockBackupsAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio/backups", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockBackupListDto>(linked.Token) ?? new StockBackupListDto();
    }

    public async Task<StockTradeReplayDto> GetStockTradeReplayAsync(int days = 120, decimal threshold = 0.40m, string? windowAnchor = null, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var url = $"/api/stock/portfolio/trade-replay?days={days}&threshold={threshold.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                  + (string.IsNullOrWhiteSpace(windowAnchor) ? "" : $"&windowAnchor={Uri.EscapeDataString(windowAnchor)}");
        var response = await GetWithMetricsAsync(url, linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockTradeReplayDto>(linked.Token) ?? new StockTradeReplayDto();
    }

    /// <summary>投资政策单：一行数据，快调用即可（超时档位与费率一致）</summary>
    public async Task<StockAllocationPolicyDto> GetStockAllocationAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/allocation", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockAllocationPolicyDto>(linked.Token)
               ?? new StockAllocationPolicyDto();
    }

    /// <summary>
    /// 保存政策：400 也带结构化结果（校验原因在 Message 里），所以先读 body 再判状态码，
    /// 否则界面只能显示「保存失败」而说不出哪里不对。
    /// </summary>
    public async Task<StockAllocationSaveResult> SaveStockAllocationAsync(
        StockAllocationSaveRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/allocation", JsonContent.Create(request), linked.Token);
        var result = await response.Content.ReadFromJsonAsync<StockAllocationSaveResult>(linked.Token)
                     ?? new StockAllocationSaveResult { Success = false, Message = "服务端无响应" };
        if (!response.IsSuccessStatusCode) result.Success = false;
        return result;
    }

    /// <summary>规则阈值（库里的覆盖项 + 代码默认）：快调用即可，一行数据</summary>
    public async Task<StockRuleSettingsDto> GetStockRuleSettingsAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio/rule-settings", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockRuleSettingsDto>(linked.Token)
               ?? new StockRuleSettingsDto();
    }

    /// <summary>
    /// 采纳某一档阈值（调参表里点「采用」）或恢复默认。
    /// 400 也带结构化结果（校验原因在 Message 里），所以先读 body 再判状态码，
    /// 否则界面只能显示「保存失败」而说不出哪里不对。
    /// </summary>
    public async Task<StockRuleThresholdUpdateResult> SaveStockRuleThresholdAsync(
        StockRuleThresholdUpdateRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/rule-thresholds", JsonContent.Create(request), linked.Token);
        var result = await response.Content.ReadFromJsonAsync<StockRuleThresholdUpdateResult>(linked.Token)
                     ?? new StockRuleThresholdUpdateResult { Success = false, Message = "服务端无响应" };
        if (!response.IsSuccessStatusCode) result.Success = false;
        return result;
    }

    public async Task<StockFeeSettings> GetStockFeesAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync("/api/stock/portfolio/fees", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockFeeSettings>(linked.Token) ?? new StockFeeSettings();
    }

    public async Task<StockFeeSettings> SaveStockFeesAsync(StockFeeSettings settings, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/fees", JsonContent.Create(settings), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockFeeSettings>(linked.Token) ?? new StockFeeSettings();
    }

    public async Task<StockFeeSettings> ResetStockFeesAsync(CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/fees/reset", JsonContent.Create(new { }), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockFeeSettings>(linked.Token) ?? new StockFeeSettings();
    }

    public async Task<StockTradePageDto> GetStockTradesAsync(StockTradeQuery? query = null, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var q = query ?? new StockTradeQuery();
        // 只带非空条件：空参数会让后端收到 from=&to= 这类垃圾值，绑定失败就整页 400
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(q.Code)) parts.Add($"code={Uri.EscapeDataString(q.Code.Trim())}");
        if (!string.IsNullOrWhiteSpace(q.Account)) parts.Add($"account={Uri.EscapeDataString(q.Account.Trim())}");
        if (q.From is { } from) parts.Add($"from={from:yyyy-MM-dd}");
        if (q.To is { } to) parts.Add($"to={to:yyyy-MM-dd}");
        if (q.Page > 0) parts.Add($"page={q.Page}");
        if (q.PageSize > 0) parts.Add($"pageSize={q.PageSize}");
        var url = "/api/stock/portfolio/trades" + (parts.Count == 0 ? "" : "?" + string.Join("&", parts));

        var response = await GetWithMetricsAsync(url, linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockTradePageDto>(linked.Token)
               ?? new StockTradePageDto();
    }

    public async Task<StockMutationResult> AddStockHoldingAsync(StockHoldingRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/holdings", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockMutationResult> UpdateStockHoldingAsync(int id, StockHoldingRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync($"/api/stock/portfolio/holdings/{id}", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockMutationResult> DeleteStockHoldingAsync(int id, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await DeleteWithMetricsAsync($"/api/stock/portfolio/holdings/{id}", linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = true, Message = "已删除" };
    }

    public async Task<StockMutationResult> SellStockAsync(StockSellRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/sell", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockMutationResult>(linked.Token)
               ?? new StockMutationResult { Success = false, Message = "服务端无响应" };
    }

    public async Task<StockImportResult> ImportStockHoldingsAsync(StockImportRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/stock/portfolio/import", JsonContent.Create(request), linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StockImportResult>(linked.Token)
               ?? new StockImportResult { Success = false, Message = "服务端无响应" };
    }
}

/// <summary>
/// 导出下载的载荷：原始 JSON 字节 + 档位（<see cref="ExportModes"/>，取自响应头，可能为 null）。
/// 前端拿到字节后走 blob 下载，不再拼字符串、不再用 data URL。
/// </summary>
/// <param name="Bytes">完整 JSON 文件内容</param>
/// <param name="Mode">"full" / "incremental"；老后端没有该响应头时为 null</param>
public sealed record StockLedgerDownload(byte[] Bytes, string? Mode)
{
    /// <summary>增量档只能合并恢复（整本替换会丢历史），提示文案要用</summary>
    public bool IsIncremental =>
        string.Equals(Mode, ExportModes.Incremental, StringComparison.OrdinalIgnoreCase);
}
