using Baihua.Contracts.Stock;
using Baihua.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 策略回测取数层：解析代码清单、合成阈值、拉历史日 K，然后交给纯函数引擎
/// <see cref="StockBacktestEngine"/>。本身不含任何规则判定与统计逻辑。
///
/// 代码清单来源：请求里带 codes 用 codes；不带则用当前持仓的代码（空账本时明确报「没票可测」，
/// 不静默选个默认篮子——回测的标的必须是用户有意选的）。阈值：请求里给哪项覆盖哪项，
/// 没给的回落到库里当前生效设置（与实盘判定同一份配置）。
/// </summary>
public sealed class StockBacktestService
{
    /// <summary>单次回测的代码上限（每个代码一次外部 K 线请求）</summary>
    public const int MaxCodes = 20;

    private readonly IDbContextFactory<FamilyDbContext> _dbFactory;
    private readonly StockPortfolioService _portfolio;
    private readonly StockAdvisorService _market;
    private readonly ILogger<StockBacktestService> _logger;

    public StockBacktestService(
        IDbContextFactory<FamilyDbContext> dbFactory,
        StockPortfolioService portfolio,
        StockAdvisorService market,
        ILogger<StockBacktestService> logger)
    {
        _dbFactory = dbFactory;
        _portfolio = portfolio;
        _market = market;
        _logger = logger;
    }

    public async Task<StockBacktestResultDto> RunAsync(StockBacktestRequestDto request, CancellationToken ct = default)
    {
        var days = Math.Clamp(request.Days, 30, 1095);
        var endDate = DateTime.Today;
        var startDate = endDate.AddDays(-days);

        // 1) 代码清单
        var codes = ParseCodes(request.Codes);
        if (codes.Count == 0)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            // 排序必须放到内存里：EF 的 SQLite provider 翻译不了带 StringComparer 的 OrderBy，
            // 写成 OrderBy(c => c, StringComparer.Ordinal) 会让整条查询抛「could not be translated」
            // ——表现为「不带 codes 的回测（WebUI 回测面板、MCP trade plan 之后的第一步）直接失败」。
            var heldCodes = await db.StockHoldings.AsNoTracking()
                .Select(h => h.Code)
                .Distinct()
                .ToListAsync(ct);
            codes = heldCodes.OrderBy(c => c, StringComparer.Ordinal).ToList();
        }
        if (codes.Count == 0)
        {
            return Empty("账本里没有持仓、请求也没给 codes——没有可回测的标的（回测篮子必须是有意选的）");
        }
        if (codes.Count > MaxCodes)
        {
            return Empty($"代码 {codes.Count} 个超过上限 {MaxCodes}（每个代码都要打一次行情接口），请分批回测");
        }

        // 2) 阈值：请求覆盖项 + 库里当前生效设置（与实盘同一份配置）
        var settings = await _portfolio.GetRuleSettingsAsync(ct);
        var thresholds = new StockRuleThresholds(
            MaxSingleWeight: request.MaxSingleWeight ?? settings.MaxSingleWeight,
            StopLossRatio: request.StopLossRatio ?? settings.StopLossRatio,
            TrailingStopRatio: request.TrailingStopRatio ?? settings.TrailingStopRatio,
            TakeProfitRatio: request.TakeProfitRatio ?? settings.TakeProfitRatio,
            MinHoldingsForConcentration: request.MinHoldingsForConcentration ?? settings.MinHoldingsForConcentration);

        // 3) K 线：多要 60 根尾巴，让窗口末尾的信号也能算出前瞻收益（能算多少算多少）
        var klines = new Dictionary<string, List<(DateTime Date, decimal Close)>>(StringComparer.Ordinal);
        foreach (var code in codes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var raw = await _market.FetchKlineAsync(code, days + 60, ct);
                var parsed = StockBacktestEngine.ParseCloseRows(raw);
                if (parsed.Count > 1) klines[code] = parsed;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "回测拉取 K 线失败: {Code}", code);
            }
        }

        var result = StockBacktestEngine.Run(codes, klines, startDate, endDate,
            request.InitialCapital > 0 ? request.InitialCapital : 100_000m, thresholds);
        _logger.LogInformation(
            "回测完成: {Codes} 个代码 {Days} 个交易日，策略 {Strategy:F2} vs 基准 {Baseline:F2}（{S5}/{B5}）",
            result.Codes.Count, result.TradingDays,
            result.Strategy.FinalEquity, result.Baseline.FinalEquity,
            result.Strategy.ReturnPct, result.Baseline.ReturnPct);
        return result;
    }

    /// <summary>逗号/分号/空白分隔的代码串 → 去重列表（保持输入顺序）</summary>
    public static List<string> ParseCodes(string? raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        foreach (var part in raw.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!list.Contains(part, StringComparer.Ordinal)) list.Add(part);
        }
        return list;
    }

    private static StockBacktestResultDto Empty(string note) => new()
    {
        GeneratedAt = DateTime.Now,
        Notes = { note }
    };
}
