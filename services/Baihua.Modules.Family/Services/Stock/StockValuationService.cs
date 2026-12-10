using Baihua.Contracts.Stock;
using System.Diagnostics;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 估值分位取数：一批代码 → 每只的 PE/PB/PS 当期值与 5 年 / 3 年分位。
///
/// 单只走「缓存 → 东财估值分析 → 解析 → 计算」；单只失败只影响它自己（<see cref="StockValuationDto.Error"/>），
/// 不抛给整批——面板上少一行会被当成「这只没持仓」，而显示「取不到，原因是…」才看得见。
/// 并发上限 4：持仓通常个位数，串行会把面板拖到几秒，全部并发又等于对东财发起小压测。
/// </summary>
public sealed class StockValuationService
{
    /// <summary>一次最多算多少只。超过的截断——持仓不会有 40 只以上，多了多半是调用方传错</summary>
    public const int MaxCodes = 40;

    /// <summary>同时打外部接口的并发上限</summary>
    private const int MaxParallel = 4;

    private static readonly HttpClient Http = CreateHttp();

    private readonly StockValuationCache _cache;
    private readonly StockMetricsService? _metrics;
    private readonly ILogger<StockValuationService> _logger;
    private readonly Func<DateTime> _clock;

    public StockValuationService(
        StockValuationCache cache,
        ILogger<StockValuationService> logger,
        StockMetricsService? metrics = null,
        Func<DateTime>? clock = null)
    {
        _cache = cache;
        _logger = logger;
        _metrics = metrics;
        _clock = clock ?? (() => DateTime.Now);
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        // 东财对无 UA 的请求也返回数据，但带上更稳：部分镜像/WAF 会按 UA 挑
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) baihua/1.0");
        http.DefaultRequestHeaders.Referrer = new Uri("https://data.eastmoney.com/");
        return http;
    }

    /// <summary>
    /// 批量取估值分位。空输入直接返回空（不打外部接口）。
    /// 不能规整成 6 位 A 股代码的入参不会被静默丢掉，而是以 <see cref="StockValuationDto.Error"/> 的形式出现在末尾。
    /// </summary>
    public async Task<StockValuationResponse> GetAsync(IEnumerable<string?>? codes, CancellationToken ct = default)
    {
        var inputs = codes?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim()).ToList()
                     ?? new List<string>();
        var accepted = StockValuationSources.NormalizeCodes(inputs, MaxCodes);

        var response = new StockValuationResponse { FetchedAt = _clock() };
        if (inputs.Count == 0) return response;

        using var gate = new SemaphoreSlim(MaxParallel);
        var tasks = accepted.Select(code => FetchOneAsync(code, gate, ct)).ToList();
        response.Items.AddRange(await Task.WhenAll(tasks));

        // 被跳过的入参单列一行：界面上「少了一行」看不出原因，写出来才知道是代码不合规还是超了上限
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in inputs)
        {
            var code = StockValuationSources.NormalizeCode(raw);
            if (code != null && accepted.Contains(code)) continue;
            if (!seen.Add(raw)) continue;
            response.Items.Add(new StockValuationDto
            {
                Code = raw,
                Error = accepted.Count >= MaxCodes
                    ? $"超过 {MaxCodes} 只，本次只算了前 {MaxCodes} 只"
                    : "不是 6 位 A 股代码，估值分位暂不支持"
            });
        }
        return response;
    }

    private async Task<StockValuationDto> FetchOneAsync(string code, SemaphoreSlim gate, CancellationToken ct)
    {
        if (_cache.TryGet(code, out var cached))
        {
            _metrics?.RecordCache("valuation", hit: true);
            return cached;
        }
        _metrics?.RecordCache("valuation", hit: false);

        await gate.WaitAsync(ct);
        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await Http.GetAsync(StockValuationSources.BuildUrl(code), ct);
            if (!resp.IsSuccessStatusCode)
            {
                sw.Stop();
                _metrics?.RecordQuote("东财估值", "failure", sw.Elapsed.TotalMilliseconds, 0);
                _logger.LogWarning("估值接口 HTTP {Status}: {Code}", (int)resp.StatusCode, code);
                return new StockValuationDto { Code = code, Error = $"估值接口返回 HTTP {(int)resp.StatusCode}" };
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            var (points, name, error) = StockValuationSources.Parse(json);
            sw.Stop();
            if (error != null)
            {
                // 「接口成功但这只票没有数据」不是故障，别刷 Warn（停牌/新股/代码不存在都走这里）
                _metrics?.RecordQuote("东财估值", "nodata", sw.Elapsed.TotalMilliseconds, 0);
                _logger.LogInformation("估值数据取不到 {Code}：{Error}", code, error);
                return new StockValuationDto { Code = code, Error = error };
            }

            var dto = StockValuationSources.Build(code, name, points);
            _metrics?.RecordQuote("东财估值", "success", sw.Elapsed.TotalMilliseconds, points.Count);
            _cache.Set(code, dto);
            return dto;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _metrics?.RecordQuote("东财估值", "failure", sw.Elapsed.TotalMilliseconds, 0);
            _logger.LogWarning(ex, "估值数据拉取失败: {Code}", code);
            return new StockValuationDto { Code = code, Error = ex.Message };
        }
        finally
        {
            gate.Release();
        }
    }
}
