using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 行情与持仓分析报告存储：AI 分析完把 md / html 全文存进来，人和其它 AI 回读。
///
/// 报告是**纯记录型数据**，不参与组合计算、不驱动任何规则结论，所以保存不需要 confirm；
/// 删除是唯一破坏性操作，confirm 门槛放在 MCP 工具层。
/// 一次保存 = 一条独立快照，不做原地修改（修订就新增一条），避免「上次那份分析被覆盖」。
/// </summary>
public class StockAnalysisReportService
{
    public const int MaxContentLength = 500_000;
    public const int MaxListLimit = 100;
    public const int DefaultListLimit = 20;

    private const int MaxTitleLength = 200;
    private const int MaxSummaryLength = 1000;
    private const int MaxAuthorLength = 100;
    private const int MaxCodesLength = 500;
    private const int MaxTagsLength = 300;
    private const int MaxSourceToolsLength = 500;

    private static readonly char[] CsvSeparators = { ',', '，', ';', '；' };

    private readonly IDbContextFactory<FamilyDbContext> _dbFactory;
    private readonly ILogger<StockAnalysisReportService> _logger;

    public StockAnalysisReportService(
        IDbContextFactory<FamilyDbContext> dbFactory,
        ILogger<StockAnalysisReportService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    /// <summary>
    /// 保存校验。公开静态是为了让 MCP 的预览与真正保存走同一套规则——
    /// 各写一份迟早会出现「预览放行、保存被拒」。
    /// </summary>
    public static List<string> Validate(StockReportSaveRequest r)
    {
        var problems = new List<string>();
        var title = (r.Title ?? "").Trim();
        if (title.Length == 0) problems.Add("标题不能为空");
        else if (title.Length > MaxTitleLength) problems.Add($"标题最长 {MaxTitleLength} 字");

        var format = (r.Format ?? "").Trim().ToLowerInvariant();
        if (format is not ("md" or "html")) problems.Add("格式只能是 md 或 html");

        var content = r.Content ?? "";
        if (string.IsNullOrWhiteSpace(content)) problems.Add("正文不能为空");
        else if (content.Length > MaxContentLength) problems.Add($"正文最长 {MaxContentLength} 字符");

        if ((r.Summary ?? "").Length > MaxSummaryLength) problems.Add($"摘要最长 {MaxSummaryLength} 字");
        if ((r.Author ?? "").Length > MaxAuthorLength) problems.Add($"作者最长 {MaxAuthorLength} 字");
        if ((r.Tags ?? "").Length > MaxTagsLength) problems.Add($"标签最长 {MaxTagsLength} 字");
        if ((r.SourceTools ?? "").Length > MaxSourceToolsLength) problems.Add($"来源工具最长 {MaxSourceToolsLength} 字");
        if (r.AsOf is { } d && (d.Year < 2000 || d.Year > 2100))
            problems.Add("行情时点年份须在 2000–2100");

        return problems;
    }

    /// <summary>保存一条报告；校验不通过时带原因返回，不抛异常、不落库</summary>
    public async Task<StockReportResult> SaveAsync(StockReportSaveRequest request, CancellationToken ct = default)
    {
        var problems = Validate(request);
        if (problems.Count > 0)
            return new StockReportResult { Ok = false, Error = string.Join("；", problems) };

        var content = request.Content ?? "";
        var row = new StockAnalysisReport
        {
            Title = (request.Title ?? "").Trim(),
            Format = (request.Format ?? "").Trim().ToLowerInvariant(),
            Content = content,
            Summary = (request.Summary ?? "").Trim(),
            Author = (request.Author ?? "").Trim(),
            Codes = NormalizeCodes(request.Codes),
            AsOf = request.AsOf,
            Tags = NormalizeCsv(request.Tags, MaxTagsLength),
            SourceTools = NormalizeCsv(request.SourceTools, MaxSourceToolsLength),
            ContentLength = content.Length,
            CreatedAt = DateTime.Now
        };

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.StockAnalysisReports.Add(row);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("分析报告已保存：{Id} {Title}（{Format}，{Length} 字符）",
            row.Id, row.Title, row.Format, row.ContentLength);

        return new StockReportResult { Ok = true, Report = ToListItem(row) };
    }

    /// <summary>
    /// 列举（只回元数据、不含正文），按写入时间倒序、同毫秒时按 id 倒序。
    /// code / tag 的逗号分隔精确匹配在内存里做：报告量很小，且避开各 EF 提供程序
    /// 对字符串函数翻译的差异。
    /// </summary>
    public async Task<StockReportListDto> ListAsync(int limit = DefaultListLimit,
        string? format = null, string? code = null, string? tag = null, CancellationToken ct = default)
    {
        var take = Math.Clamp(limit, 1, MaxListLimit);
        var fmt = (format ?? "").Trim().ToLowerInvariant();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        IQueryable<StockAnalysisReport> query = db.StockAnalysisReports.AsNoTracking();
        if (fmt.Length > 0) query = query.Where(r => r.Format == fmt);

        var rows = await query
            .OrderByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .ToListAsync(ct);

        IEnumerable<StockAnalysisReport> filtered = rows;
        var wantCode = (code ?? "").Trim();
        var wantTag = (tag ?? "").Trim();
        if (wantCode.Length > 0)
            filtered = filtered.Where(r => SplitCsv(r.Codes).Contains(wantCode, StringComparer.Ordinal));
        if (wantTag.Length > 0)
            filtered = filtered.Where(r => SplitCsv(r.Tags).Contains(wantTag, StringComparer.OrdinalIgnoreCase));

        var matched = filtered.ToList();
        return new StockReportListDto
        {
            Total = matched.Count,
            Returned = Math.Min(take, matched.Count),
            Truncated = matched.Count > take,
            Items = matched.Take(take).Select(ToListItem).ToList()
        };
    }

    /// <summary>按 id 读全文；不存在返回 null</summary>
    public async Task<StockReportDto?> GetAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockAnalysisReports.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id, ct);
        if (row == null) return null;

        return new StockReportDto
        {
            Id = row.Id,
            Title = row.Title,
            Format = row.Format,
            Content = row.Content,
            Summary = row.Summary,
            Author = row.Author,
            Codes = row.Codes,
            AsOf = row.AsOf,
            Tags = row.Tags,
            SourceTools = row.SourceTools,
            ContentLength = row.ContentLength,
            CreatedAt = row.CreatedAt
        };
    }

    /// <summary>删除；不存在返回 false</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockAnalysisReports.FindAsync(new object[] { id }, ct);
        if (row == null) return false;

        db.StockAnalysisReports.Remove(row);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("分析报告已删除：{Id} {Title}", row.Id, row.Title);
        return true;
    }

    /// <summary>预览删除时要显示的「即将删掉什么」</summary>
    public async Task<StockReportListItemDto?> GetMetaAsync(int id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockAnalysisReports.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id, ct);
        return row == null ? null : ToListItem(row);
    }

    private static StockReportListItemDto ToListItem(StockAnalysisReport r) => new()
    {
        Id = r.Id,
        Title = r.Title,
        Format = r.Format,
        Summary = r.Summary,
        Author = r.Author,
        Codes = r.Codes,
        AsOf = r.AsOf,
        Tags = r.Tags,
        SourceTools = r.SourceTools,
        ContentLength = r.ContentLength,
        CreatedAt = r.CreatedAt
    };

    /// <summary>代码归一：只留 6 位数字，非法项直接丢弃而不是让整条报告保存失败</summary>
    private static string NormalizeCodes(string? codes)
    {
        var valid = StockCodeInput.Parse(codes)
            .Where(c => c.Length == 6 && c.All(char.IsDigit))
            .ToList();
        return Truncate(string.Join(",", valid), MaxCodesLength);
    }

    private static string NormalizeCsv(string? value, int maxLength)
    {
        var items = (value ?? "")
            .Split(CsvSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return Truncate(string.Join(",", items), maxLength);
    }

    private static string[] SplitCsv(string value)
        => value.Split(CsvSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];
}
