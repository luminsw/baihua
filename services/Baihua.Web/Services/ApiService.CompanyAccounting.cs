using System.Globalization;
using System.Net.Http.Json;
using Baihua.Contracts.CompanyAccounting;

namespace Baihua.Web.Services;

/// <summary>公司记账（一人公司）API 客户端：全部走 /api/company-accounting。</summary>
public partial class ApiService
{
    public async Task<CompanyBookResponse> GetCompanyBookAsync(CancellationToken cancellationToken = default)
        => await GetCompanyJsonAsync<CompanyBookResponse>("/api/company-accounting/book", cancellationToken);

    public async Task<CompanyBookDto> UpdateCompanyBookAsync(CompanyBookUpdateRequest request, CancellationToken cancellationToken = default)
        => await PutCompanyJsonAsync<CompanyBookDto>("/api/company-accounting/book", request, cancellationToken);

    public async Task<List<CompanyBookDto>> GetCompanyBooksAsync(CancellationToken cancellationToken = default)
        => await GetCompanyJsonAsync<List<CompanyBookDto>>("/api/company-accounting/books", cancellationToken);

    public async Task<CompanyBookDto> CreateCompanyBookAsync(CompanyBookCreateRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/company-accounting/books", JsonContent.Create(request), linked.Token);
        return await ReadCompanyJsonAsync<CompanyBookDto>(response, linked.Token);
    }

    public async Task<CompanyBookResponse> ActivateCompanyBookAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync($"/api/company-accounting/books/{id}/activate", null, linked.Token);
        return await ReadCompanyJsonAsync<CompanyBookResponse>(response, linked.Token);
    }

    public async Task<List<CompanyAccountDto>> GetCompanyAccountsAsync(bool includeArchived = false, CancellationToken cancellationToken = default)
        => await GetCompanyJsonAsync<List<CompanyAccountDto>>(
            "/api/company-accounting/accounts" + (includeArchived ? "?includeArchived=true" : ""), cancellationToken);

    public async Task<CompanyAccountDto> CreateCompanyAccountAsync(CompanyAccountRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/company-accounting/accounts", JsonContent.Create(request), linked.Token);
        return await ReadCompanyJsonAsync<CompanyAccountDto>(response, linked.Token);
    }

    public async Task<CompanyAccountDto> UpdateCompanyAccountAsync(Guid id, CompanyAccountRequest request, CancellationToken cancellationToken = default)
        => await PutCompanyJsonAsync<CompanyAccountDto>($"/api/company-accounting/accounts/{id}", request, cancellationToken);

    public async Task DeleteCompanyAccountAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await DeleteWithMetricsAsync($"/api/company-accounting/accounts/{id}", linked.Token);
        await EnsureCompanySuccessAsync(response);
    }

    public async Task<List<CompanyTransactionDto>> GetCompanyTransactionsAsync(
        int? year = null, int? month = null, string? type = null,
        Guid? accountId = null, string? keyword = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (year.HasValue) query.Add($"year={year.Value}");
        if (month.HasValue) query.Add($"month={month.Value}");
        if (!string.IsNullOrWhiteSpace(type)) query.Add($"type={Uri.EscapeDataString(type.Trim())}");
        if (accountId.HasValue) query.Add($"accountId={accountId.Value}");
        if (!string.IsNullOrWhiteSpace(keyword)) query.Add($"keyword={Uri.EscapeDataString(keyword.Trim())}");
        if (limit.HasValue) query.Add($"limit={limit.Value}");
        var endpoint = "/api/company-accounting/transactions" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        return await GetCompanyJsonAsync<List<CompanyTransactionDto>>(endpoint, cancellationToken);
    }

    public async Task<CompanyTransactionDto> CreateCompanyTransactionAsync(CompanyTransactionRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/company-accounting/transactions", JsonContent.Create(request), linked.Token);
        return await ReadCompanyJsonAsync<CompanyTransactionDto>(response, linked.Token);
    }

    public async Task<CompanyTransactionDto> UpdateCompanyTransactionAsync(Guid id, CompanyTransactionRequest request, CancellationToken cancellationToken = default)
        => await PutCompanyJsonAsync<CompanyTransactionDto>($"/api/company-accounting/transactions/{id}", request, cancellationToken);

    public async Task DeleteCompanyTransactionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await DeleteWithMetricsAsync($"/api/company-accounting/transactions/{id}", linked.Token);
        await EnsureCompanySuccessAsync(response);
    }

    public async Task<CompanySummaryDto> GetCompanySummaryAsync(
        int? year = null, int? month = null, int? quarter = null, CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (year.HasValue) query.Add($"year={year.Value}");
        if (month.HasValue) query.Add($"month={month.Value}");
        if (quarter.HasValue) query.Add($"quarter={quarter.Value}");
        var endpoint = "/api/company-accounting/summary" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        return await GetCompanyJsonAsync<CompanySummaryDto>(endpoint, cancellationToken);
    }

    public async Task<List<CompanyInvoiceDto>> GetCompanyInvoicesAsync(
        int? year = null, int? quarter = null, string? direction = null, string? status = null,
        string? keyword = null, CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (year.HasValue) query.Add($"year={year.Value}");
        if (quarter.HasValue) query.Add($"quarter={quarter.Value}");
        if (!string.IsNullOrWhiteSpace(direction)) query.Add($"direction={Uri.EscapeDataString(direction.Trim())}");
        if (!string.IsNullOrWhiteSpace(status)) query.Add($"status={Uri.EscapeDataString(status.Trim())}");
        if (!string.IsNullOrWhiteSpace(keyword)) query.Add($"keyword={Uri.EscapeDataString(keyword.Trim())}");
        var endpoint = "/api/company-accounting/invoices" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        return await GetCompanyJsonAsync<List<CompanyInvoiceDto>>(endpoint, cancellationToken);
    }

    public async Task<CompanyInvoiceDto> CreateCompanyInvoiceAsync(CompanyInvoiceRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync("/api/company-accounting/invoices", JsonContent.Create(request), linked.Token);
        return await ReadCompanyJsonAsync<CompanyInvoiceDto>(response, linked.Token);
    }

    public async Task<CompanyInvoiceDto> UpdateCompanyInvoiceAsync(Guid id, CompanyInvoiceRequest request, CancellationToken cancellationToken = default)
        => await PutCompanyJsonAsync<CompanyInvoiceDto>($"/api/company-accounting/invoices/{id}", request, cancellationToken);

    public async Task DeleteCompanyInvoiceAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await DeleteWithMetricsAsync($"/api/company-accounting/invoices/{id}", linked.Token);
        await EnsureCompanySuccessAsync(response);
    }

    public async Task<CompanyInvoiceOcrResultDto> RecognizeCompanyInvoiceAsync(
        CompanyInvoiceOcrRequest request, CancellationToken cancellationToken = default)
    {
        // 本机视觉模型识别可能要几十秒到几分钟，走长超时客户端（5 分钟），不用 QuickCallTimeout
        var response = await PostWithMetricsAsync(
            "/api/company-accounting/invoices/ocr", JsonContent.Create(request), cancellationToken, _longHttpClient);
        return await ReadCompanyJsonAsync<CompanyInvoiceOcrResultDto>(response, cancellationToken);
    }

    public async Task<CompanyInvoiceDto> UploadCompanyInvoiceAttachmentAsync(
        Guid id, CompanyInvoiceAttachmentRequest request, CancellationToken cancellationToken = default)
    {
        // 原件最大 20 MB（Base64 传输），走长超时客户端
        var response = await PostWithMetricsAsync(
            $"/api/company-accounting/invoices/{id}/attachment", JsonContent.Create(request),
            cancellationToken, _longHttpClient);
        return await ReadCompanyJsonAsync<CompanyInvoiceDto>(response, cancellationToken);
    }

    public async Task<CompanyInvoiceAttachmentDownload> GetCompanyInvoiceAttachmentAsync(
        Guid id, CancellationToken cancellationToken = default)
    {
        var response = await GetWithMetricsAsync(
            $"/api/company-accounting/invoices/{id}/attachment", cancellationToken, _longHttpClient);
        if (!response.IsSuccessStatusCode)
        {
            var error = await TryGetErrorMessageAsync(response);
            throw new InvalidOperationException(error ?? $"读取发票原件失败（HTTP {(int)response.StatusCode}）");
        }
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        var disposition = response.Content.Headers.ContentDisposition;
        var fileName = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "invoice-attachment";
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        return new CompanyInvoiceAttachmentDownload(bytes, fileName, contentType);
    }

    public async Task<CompanyInvoiceDto> DeleteCompanyInvoiceAttachmentAsync(
        Guid id, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await DeleteWithMetricsAsync($"/api/company-accounting/invoices/{id}/attachment", linked.Token);
        return await ReadCompanyJsonAsync<CompanyInvoiceDto>(response, linked.Token);
    }

    public async Task<List<CompanyInvoiceTransactionSuggestionDto>> GetCompanyInvoiceTransactionSuggestionsAsync(
        Guid id, CancellationToken cancellationToken = default)
        => await GetCompanyJsonAsync<List<CompanyInvoiceTransactionSuggestionDto>>(
            $"/api/company-accounting/invoices/{id}/transaction-suggestions", cancellationToken);

    public async Task<CompanyInvoiceConvertResultDto> ConvertCompanyInvoiceToTransactionAsync(
        Guid id, CompanyInvoiceConvertRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync(
            $"/api/company-accounting/invoices/{id}/convert-to-transaction",
            JsonContent.Create(request), linked.Token);
        return await ReadCompanyJsonAsync<CompanyInvoiceConvertResultDto>(response, linked.Token);
    }

    public async Task<CompanyPendingInvoicesDto> GetCompanyPendingInvoicesAsync(CancellationToken cancellationToken = default)
        => await GetCompanyJsonAsync<CompanyPendingInvoicesDto>("/api/company-accounting/pending-invoices", cancellationToken);

    public async Task<CompanyTaxEstimateDto> GetCompanyTaxEstimateAsync(
        int? year = null, int? quarter = null, CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (year.HasValue) query.Add($"year={year.Value}");
        if (quarter.HasValue) query.Add($"quarter={quarter.Value}");
        var endpoint = "/api/company-accounting/tax-estimate" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        return await GetCompanyJsonAsync<CompanyTaxEstimateDto>(endpoint, cancellationToken);
    }

    public async Task<CompanyTaxSettingDto> UpdateCompanyTaxSettingsAsync(
        CompanyTaxSettingUpdateRequest request, CancellationToken cancellationToken = default)
        => await PutCompanyJsonAsync<CompanyTaxSettingDto>("/api/company-accounting/tax-settings", request, cancellationToken);

    public async Task<CompanyCsvDownload> DownloadCompanyTransactionsCsvAsync(
        int? year = null, int? quarter = null, DateTime? from = null, DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (year.HasValue) query.Add($"year={year.Value}");
        if (quarter.HasValue) query.Add($"quarter={quarter.Value}");
        if (from.HasValue) query.Add($"from={from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (to.HasValue) query.Add($"to={to.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        var endpoint = "/api/company-accounting/export/transactions.csv"
                       + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        return await DownloadCompanyCsvAsync(endpoint, "company-transactions.csv", cancellationToken);
    }

    public async Task<CompanyCsvDownload> DownloadCompanyInvoicesCsvAsync(
        int? year = null, int? quarter = null, DateTime? from = null, DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (year.HasValue) query.Add($"year={year.Value}");
        if (quarter.HasValue) query.Add($"quarter={quarter.Value}");
        if (from.HasValue) query.Add($"from={from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        if (to.HasValue) query.Add($"to={to.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
        var endpoint = "/api/company-accounting/export/invoices.csv"
                       + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        return await DownloadCompanyCsvAsync(endpoint, "company-invoices.csv", cancellationToken);
    }

    public async Task<CompanyBankImportPreviewDto> PreviewCompanyBankImportAsync(
        CompanyBankImportPreviewRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync(
            "/api/company-accounting/import/bank-csv/preview", JsonContent.Create(request), linked.Token);
        return await ReadCompanyJsonAsync<CompanyBankImportPreviewDto>(response, linked.Token);
    }

    public async Task<CompanyBankImportResultDto> CommitCompanyBankImportAsync(
        CompanyBankImportCommitRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync(
            "/api/company-accounting/import/bank-csv/commit", JsonContent.Create(request), linked.Token);
        return await ReadCompanyJsonAsync<CompanyBankImportResultDto>(response, linked.Token);
    }

    public async Task<CompanyCategoryListDto> GetCompanyCategoriesAsync(CancellationToken cancellationToken = default)
        => await GetCompanyJsonAsync<CompanyCategoryListDto>("/api/company-accounting/categories", cancellationToken);

    public async Task<CompanyCategoryDto> CreateCompanyCategoryAsync(
        CompanyCategoryRequest request, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await PostWithMetricsAsync(
            "/api/company-accounting/categories", JsonContent.Create(request), linked.Token);
        return await ReadCompanyJsonAsync<CompanyCategoryDto>(response, linked.Token);
    }

    public async Task DeleteCompanyCategoryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await DeleteWithMetricsAsync($"/api/company-accounting/categories/{id}", linked.Token);
        await EnsureCompanySuccessAsync(response);
    }

    private async Task<CompanyCsvDownload> DownloadCompanyCsvAsync(
        string endpoint, string fallbackName, CancellationToken cancellationToken)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync(endpoint, linked.Token);
        if (!response.IsSuccessStatusCode)
        {
            var error = await TryGetErrorMessageAsync(response);
            throw new InvalidOperationException(error ?? $"导出失败（HTTP {(int)response.StatusCode}）");
        }
        var bytes = await response.Content.ReadAsByteArrayAsync(linked.Token);
        var disposition = response.Content.Headers.ContentDisposition;
        var fileName = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(fileName)) fileName = fallbackName;
        return new CompanyCsvDownload(bytes, fileName);
    }

    private async Task<T> GetCompanyJsonAsync<T>(string endpoint, CancellationToken cancellationToken)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        var response = await GetWithMetricsAsync(endpoint, linked.Token);
        return await ReadCompanyJsonAsync<T>(response, linked.Token);
    }

    private async Task<T> PutCompanyJsonAsync<T>(string endpoint, object request, CancellationToken cancellationToken)
    {
        using var quick = new CancellationTokenSource(QuickCallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, quick.Token);
        EnsurePrimaryBaseAddress();
        var response = await _httpClient.PutAsync(endpoint, JsonContent.Create(request), linked.Token);
        return await ReadCompanyJsonAsync<T>(response, linked.Token);
    }

    private static async Task<T> ReadCompanyJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            var error = await TryGetErrorMessageAsync(response);
            throw new InvalidOperationException(error ?? $"请求失败（HTTP {(int)response.StatusCode}）");
        }
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken)
               ?? throw new InvalidOperationException("服务端返回了空响应");
    }

    private static async Task EnsureCompanySuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var error = await TryGetErrorMessageAsync(response);
        throw new InvalidOperationException(error ?? $"请求失败（HTTP {(int)response.StatusCode}）");
    }
}

/// <summary>公司记账 CSV 下载结果（字节 + 服务端文件名）。</summary>
public sealed record CompanyCsvDownload(byte[] Bytes, string FileName);

/// <summary>公司记账发票原件下载/预览结果。</summary>
public sealed record CompanyInvoiceAttachmentDownload(byte[] Bytes, string FileName, string ContentType);
