using Baihua.Contracts.Stock;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.AspNetCore.Mvc;

namespace Baihua.Modules.Family.Controllers.Stock;

/// <summary>
/// 股票账本 API（P1）：持仓录入 / 修改 / 卖出登记 / 组合总览。
/// 与 StockAdvisorController（AI 建议）分开：这里全部是规则计算结果。
/// </summary>
[ApiController]
[Route("api/stock")]
[ServiceFilter(typeof(StockTimingFilter))]
public class StockPortfolioController : ControllerBase
{
    private readonly StockPortfolioService _portfolio;
    private readonly StockFeeSettingsService _fees;
    private readonly StockLedgerBackupService _backup;
    private readonly StockValuationService _valuation;
    private readonly StockAllocationService _allocation;
    private readonly StockBacktestService _backtest;
    private readonly StockBenchmarkService _benchmark;
    private readonly ILogger<StockPortfolioController> _logger;

    public StockPortfolioController(
        StockPortfolioService portfolio,
        StockFeeSettingsService fees,
        StockLedgerBackupService backup,
        StockValuationService valuation,
        StockAllocationService allocation,
        StockBacktestService backtest,
        StockBenchmarkService benchmark,
        ILogger<StockPortfolioController> logger)
    {
        _portfolio = portfolio;
        _fees = fees;
        _backup = backup;
        _valuation = valuation;
        _allocation = allocation;
        _backtest = backtest;
        _benchmark = benchmark;
        _logger = logger;
    }

    /// <summary>持仓组合总览（含实时行情、盈亏、权重、规则提示）</summary>
    [HttpGet("portfolio")]
    [ProducesResponseType(typeof(StockPortfolioResponse), 200)]
    public async Task<IActionResult> GetPortfolio(CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetPortfolioAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取持仓失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// 估值分位：一批代码（逗号分隔）的 PE/PB/PS 当期值与 5 年 / 3 年分位。
    /// 单只失败在各自条目里给 Error，不影响整批；空 codes 返回空列表（不报错）。
    /// </summary>
    [HttpGet("valuation")]
    [ProducesResponseType(typeof(StockValuationResponse), 200)]
    public async Task<IActionResult> GetValuation([FromQuery] string? codes, CancellationToken ct)
    {
        try
        {
            var list = StockCodeInput.Parse(codes);
            return Ok(await _valuation.GetAsync(list, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取估值分位失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// 投资政策单：本金 / 期限 / 可承受回撤 → 股债现金目标比例。
    /// 与「我的持仓」分开：这条回答的是「该配多少」，持仓回答的是「现在配了多少」。
    /// </summary>
    [HttpGet("allocation")]
    public async Task<IActionResult> GetAllocationPolicy(CancellationToken ct)
    {
        try
        {
            return Ok(await _allocation.GetAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取投资政策单失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>保存投资政策单；校验不过返回 400 + 原因（界面直接显示那句话，不弹异常）</summary>
    [HttpPost("allocation")]
    public async Task<IActionResult> SaveAllocationPolicy(
        [FromBody] StockAllocationSaveRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _allocation.SaveAsync(request, ct);
            return result.Success ? Ok(result) : BadRequest(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存投资政策单失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>已有账户名（录入/导入下拉用）</summary>
    [HttpGet("portfolio/accounts")]
    public async Task<IActionResult> GetAccounts(CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetAccountsAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取账户列表失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>各账户可用现金（权重分母需要它才算得出总资产）</summary>
    [HttpGet("portfolio/cash")]
    public async Task<IActionResult> GetCashes(CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetCashesAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取账户现金失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>设置账户可用现金（传 0 清除）</summary>
    [HttpPost("portfolio/cash")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> SetCash([FromBody] StockCashRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.SetCashAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "设置账户现金失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>记一笔现金分红（写流水 + 计入账户可用现金）</summary>
    [HttpPost("portfolio/dividend")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> RecordDividend([FromBody] StockDividendRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.RecordDividendAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "记录分红失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>登记送股 / 转增 / 配股（股数增加、成本价重算；配股按配股价从现金扣款）</summary>
    [HttpPost("portfolio/bonus")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> RecordBonus([FromBody] StockBonusRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.RecordBonusAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "登记送股/配股失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>出入金记录（分页；决定本金与真实收益）</summary>
    [HttpGet("portfolio/capital")]
    [ProducesResponseType(typeof(StockCapitalFlowPageDto), 200)]
    public async Task<IActionResult> GetCapitalFlows([FromQuery] StockCapitalFlowQuery query, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetCapitalFlowsPageAsync(query, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取出入金失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>记一笔入金/出金</summary>
    [HttpPost("portfolio/capital")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> RecordCapitalFlow([FromBody] StockCapitalFlowRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.RecordCapitalFlowAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "记录出入金失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>账户间资金调拨（内部转账，不改本金）</summary>
    [HttpPost("portfolio/capital/transfer")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> TransferCapital([FromBody] StockCapitalTransferRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.TransferCapitalAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "账户调拨失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>删除出入金记录（现金反向冲回）</summary>
    [HttpDelete("portfolio/capital/{id}")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> DeleteCapitalFlow(int id, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.DeleteCapitalFlowAsync(id, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除出入金失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>快照序列（净值曲线/区间收益）</summary>
    [HttpGet("portfolio/snapshots")]
    [ProducesResponseType(typeof(StockSnapshotSeriesDto), 200)]
    public async Task<IActionResult> GetSnapshots([FromQuery] int days, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetSnapshotsAsync(days <= 0 ? 180 : days, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取快照失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>立刻记一天快照（定时任务每天收盘后自动记，这里是手动补记）</summary>
    [HttpPost("portfolio/snapshots")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> TakeSnapshot(CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.TakeSnapshotAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "记录快照失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>补录历史某一天的快照（按该日收盘价与流水倒推，只接受今天之前；dryRun 只预览）</summary>
    [HttpPost("portfolio/snapshots/backfill")]
    [ProducesResponseType(typeof(StockSnapshotBackfillResult), 200)]
    public async Task<IActionResult> BackfillSnapshot(
        [FromBody] StockSnapshotBackfillRequest req, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.BackfillSnapshotAsync(req, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "补录历史快照失败: {Date}", req.Date);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// 回填基准指数历史收盘（沪深300 / 创业板指），只补空缺、不覆盖已有行。
    /// 基准表是后加的，建表之前的历史快照没有对得上的基准点，靠它补齐才能做「组合 vs 大盘」对比。
    /// </summary>
    [HttpPost("portfolio/benchmarks/backfill")]
    public async Task<IActionResult> BackfillBenchmarks(
        [FromBody] StockBenchmarkBackfillRequest req, CancellationToken ct)
    {
        try
        {
            var days = req.Days <= 0 ? 180 : Math.Min(req.Days, StockBenchmarkService.MaxBackfillDays);
            var to = DateTime.Today;
            var result = await _benchmark.BackfillAsync(to.AddDays(-days), to, ct);
            return Ok(new { ok = true, days, result.Captured, result.Notes });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "回填基准历史失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>删除某一天快照（yyyy-MM-dd）</summary>
    [HttpDelete("portfolio/snapshots/{date}")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> DeleteSnapshot(string date, CancellationToken ct)
    {
        try
        {
            if (!DateTime.TryParse(date, out var parsed)) return BadRequest(new { error = "日期格式应为 yyyy-MM-dd" });
            return Ok(await _portfolio.DeleteSnapshotAsync(parsed, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除快照失败: {Date}", date);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>区间收益（7/30/90/180 日 + 全部，已剔除期间净入金）</summary>
    [HttpGet("portfolio/performance")]
    [ProducesResponseType(typeof(StockPerformanceDto), 200)]
    public async Task<IActionResult> GetPerformance(CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetPerformanceAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "计算区间收益失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>规则有效性复盘（信号后 5/20 个交易日真实涨跌）</summary>
    [HttpGet("portfolio/rule-review")]
    [ProducesResponseType(typeof(StockRuleReviewDto), 200)]
    public async Task<IActionResult> GetRuleReview([FromQuery] int days, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetRuleReviewAsync(days <= 0 ? 60 : days, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "规则复盘失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// 策略回测：历史日 K 上重演规则（与实盘共用 ApplyRules），输出逐规则证据
    /// （触发段数 / 信号后 5·20 日涨跌 / 后 20 日下跌占比）与「跟信号机械执行 vs 买入持有」净值对比。
    /// codes 留空 = 用当前持仓代码；阈值五项可选覆盖，不传用库里当前生效设置。
    /// S3 估值过热规则不纳入（历史分位不可得，属未来函数）——见响应 Notes。
    /// </summary>
    [HttpGet("portfolio/backtest")]
    [ProducesResponseType(typeof(StockBacktestResultDto), 200)]
    public async Task<IActionResult> GetBacktest([FromQuery] StockBacktestRequestDto request, CancellationToken ct)
    {
        try
        {
            return Ok(await _backtest.RunAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "策略回测失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// AI 建议复盘：历史推荐之后 5/20 个交易日的真实涨跌与方向命中率。
    /// 样本只来自真实的模型调用（缓存命中不落库），所以条数 = 实际跑过几次推荐 × 每次最多 10 条。
    /// </summary>
    [HttpGet("portfolio/ai-review")]
    [ProducesResponseType(typeof(StockAiReviewDto), 200)]
    public async Task<IActionResult> GetAiReview([FromQuery] int days, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetAiReviewAsync(days <= 0 ? 90 : days, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AI 建议复盘失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// 买入交易计划：按日 K 波动（ATR14）与组合总资产，算入场区间、建议股数、止损位与风险敞口。
    /// <paramref name="codes"/> 用逗号分隔（如 600519,000001）；<paramref name="maxPositionPct"/> 是单票上限（占 %，默认 10）。
    /// 这里只做仓位算术，不判断标的优劣；理由与方向仍来自 AI 推荐和规则引擎。
    /// </summary>
    [HttpGet("trade-plan")]
    [ProducesResponseType(typeof(StockTradePlanResponse), 200)]
    public async Task<IActionResult> GetTradePlan(
        [FromQuery] string? codes, [FromQuery] decimal maxPositionPct, CancellationToken ct)
    {
        try
        {
            var list = StockCodeInput.Parse(codes);
            return Ok(await _portfolio.GetTradePlansAsync(list, maxPositionPct, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "生成交易计划失败: {Codes}", codes);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>逐日回放：用成交流水把每个交易日的持仓重演一遍，给阈值调参补样本</summary>
    [HttpGet("portfolio/trade-replay")]
    [ProducesResponseType(typeof(StockTradeReplayDto), 200)]
    public async Task<IActionResult> GetTradeReplay(
        [FromQuery] int days = 120, [FromQuery] decimal threshold = 0.40m,
        [FromQuery] string? windowAnchor = null, CancellationToken ct = default)
    {
        try
        {
            return Ok(await _portfolio.GetTradeReplayAsync(days, threshold, windowAnchor, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "逐日回放失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>立即把整本账本备份成 JSON（收盘调度也会自动做一份）</summary>
    [HttpPost("portfolio/backup")]
    [ProducesResponseType(typeof(StockBackupResultDto), 200)]
    public async Task<IActionResult> CreateBackup(CancellationToken ct)
    {
        try
        {
            return Ok(await _backup.CreateAsync("manual", ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "手动备份账本失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>列出已有的账本备份文件（新的在前）</summary>
    [HttpGet("portfolio/backups")]
    [ProducesResponseType(typeof(StockBackupListDto), 200)]
    public IActionResult ListBackups()
    {
        try
        {
            return Ok(new StockBackupListDto
            {
                Directory = _backup.Directory,
                Keep = _backup.Keep,
                Enabled = _backup.Enabled,
                Files = _backup.ListFiles(),
                Layout = _backup.DescribeStorage()
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "列出账本备份失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// 导出账本（七张表 + 费率）。不带参数是整本；带 since 得到增量档（只能 merge 恢复）。
    /// 直接写响应流：取数与序列化同一趟流式完成，不在内存里拼一整份 DTO + JSON 字符串。
    /// </summary>
    [HttpGet("portfolio/export")]
    public async Task GetExport([FromQuery] DateTime? since, CancellationToken ct)
    {
        try
        {
            Response.ContentType = "application/json; charset=utf-8";
            // 让前端不用反序列化整份 JSON 就能知道档位（文件名和提示文案要用）。
            // 响应体是流式写出的，头部必须在第一次写入之前定下来，所以按 since 是否为空判断。
            Response.Headers["X-Export-Mode"] = since.HasValue ? ExportModes.Incremental : ExportModes.Full;
            await _portfolio.WriteExportAsync(Response.Body, StockLedgerExportStyle.Api, since, ct);
        }
        catch (Exception ex) when (!Response.HasStarted)
        {
            _logger.LogError(ex, "导出账本失败");
            Response.StatusCode = StatusCodes.Status500InternalServerError;
            await Response.WriteAsJsonAsync(new { error = ex.Message }, ct);
        }
        catch (Exception ex)
        {
            // 已经开始写了，改不了状态码；记日志让调用方看到的是「文件不完整」而不是假的 200
            _logger.LogError(ex, "导出账本中途失败，响应可能不完整");
            throw;
        }
    }

    /// <summary>从备份整本恢复（Confirm=false 只预检，不改数据）</summary>
    [HttpPost("portfolio/restore")]
    [ProducesResponseType(typeof(StockLedgerRestoreResult), 200)]
    public async Task<IActionResult> Restore([FromBody] StockLedgerRestoreRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _portfolio.RestoreAsync(request, ct);
            // 校验不通过用 400，但 body 仍带结构化原因，前端可直接展示
            return result.Success ? Ok(result) : BadRequest(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "恢复账本失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>数据体检：未记现金/本金、成本异常、无买入流水、快照太稀等录入缺口</summary>
    [HttpGet("portfolio/diagnostics")]
    [ProducesResponseType(typeof(StockDiagnosticsDto), 200)]
    public async Task<IActionResult> GetDiagnostics(CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetDiagnosticsAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "数据体检失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>收益归因：把真实收益拆成浮动/已实现/分红三处，并报差额</summary>
    [HttpGet("portfolio/pnl-attribution")]
    [ProducesResponseType(typeof(StockPnlAttributionDto), 200)]
    public async Task<IActionResult> GetPnlAttribution(CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetPnlAttributionAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "收益归因失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>持仓 ⇄ 流水对账：逐笔重放流水，与持仓台账比对股数与成本</summary>
    [HttpGet("portfolio/reconciliation")]
    [ProducesResponseType(typeof(StockReconciliationDto), 200)]
    public async Task<IActionResult> GetReconciliation(CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetReconciliationAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "流水对账失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>成交明细导入：粘贴券商「成交」列表，按笔落流水并同步持仓与现金（支持 DryRun 预览）</summary>
    [HttpPost("portfolio/trades/import")]
    [ProducesResponseType(typeof(StockTradeImportResult), 200)]
    public async Task<IActionResult> ImportTrades([FromBody] StockTradeImportRequest req, CancellationToken ct)
    {
        try
        {
            var result = await _portfolio.ImportTradesAsync(req, ct);
            return result.Success ? Ok(result) : BadRequest(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入成交明细失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>集中度阈值敏感性：换不同阈值各会点名多少、被点名的标的后市如何</summary>
    [HttpGet("portfolio/rule-tuning")]
    [ProducesResponseType(typeof(StockRuleTuningDto), 200)]
    public async Task<IActionResult> GetRuleTuning(
        [FromQuery] int days,
        [FromQuery] string? thresholds,
        [FromQuery] int minHoldings,
        CancellationToken ct)
    {
        try
        {
            List<decimal>? list = null;
            if (!string.IsNullOrWhiteSpace(thresholds))
            {
                list = new List<decimal>();
                foreach (var piece in thresholds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!decimal.TryParse(piece, out var v)) continue;
                    // 允许写 0.4 或 40（>1 视为百分数）
                    if (v > 1m) v /= 100m;
                    list.Add(v);
                }
                if (list.Count == 0) list = null;
            }

            return Ok(await _portfolio.GetRuleTuningAsync(days <= 0 ? 180 : days, list, minHoldings <= 0 ? 0 : minHoldings, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "阈值调参失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>当前生效的规则阈值（库里的覆盖项 + 代码默认；带 CustomRules 标出改过哪几项）</summary>
    [HttpGet("portfolio/rule-settings")]
    [ProducesResponseType(typeof(StockRuleSettingsDto), 200)]
    public async Task<IActionResult> GetRuleSettings(CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetRuleSettingsAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取规则阈值失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// 采纳某一档阈值（调参表里点「采用」）或恢复默认。
    /// 校验不过返回 400 + 原因；Rule=all 时全部恢复默认。
    /// </summary>
    [HttpPost("portfolio/rule-thresholds")]
    [ProducesResponseType(typeof(StockRuleThresholdUpdateResult), 200)]
    public async Task<IActionResult> SaveRuleThreshold(
        [FromBody] StockRuleThresholdUpdateRequest request, CancellationToken ct)
    {
        try
        {
            var result = await _portfolio.SaveRuleThresholdAsync(request, ct);
            return result.Success ? Ok(result) : BadRequest(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存规则阈值失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>当前费率口径</summary>
    [HttpGet("portfolio/fees")]
    [ProducesResponseType(typeof(StockFeeSettings), 200)]
    public IActionResult GetFees() => Ok(_fees.Get());

    /// <summary>保存费率口径（免 5 券商 / ETF 免印花税等）</summary>
    [HttpPost("portfolio/fees")]
    [ProducesResponseType(typeof(StockFeeSettings), 200)]
    public IActionResult SaveFees([FromBody] StockFeeSettings request) => Ok(_fees.Save(request));

    /// <summary>恢复默认费率（万 2.5 + 最低 5 元）</summary>
    [HttpPost("portfolio/fees/reset")]
    [ProducesResponseType(typeof(StockFeeSettings), 200)]
    public IActionResult ResetFees() => Ok(_fees.Reset());

    /// <summary>交易流水（分页 + 代码/账户/起止日期过滤；汇总按过滤后的全量算）</summary>
    [HttpGet("portfolio/trades")]
    [ProducesResponseType(typeof(StockTradePageDto), 200)]
    public async Task<IActionResult> GetTrades([FromQuery] StockTradeQuery query, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.GetTradesPageAsync(query, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "读取交易流水失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>录入持仓（同代码按加权成本合并）</summary>
    [HttpPost("portfolio/holdings")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> AddHolding([FromBody] StockHoldingRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.AddAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "录入持仓失败: {Code}", request.Code);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>修改持仓（数量/成本/账户/备注）</summary>
    [HttpPost("portfolio/holdings/{id:int}")]
    public async Task<IActionResult> UpdateHolding(int id, [FromBody] StockHoldingRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.UpdateAsync(id, request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "修改持仓失败: {Id}", id);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>删除持仓</summary>
    [HttpDelete("portfolio/holdings/{id:int}")]
    public async Task<IActionResult> DeleteHolding(int id, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.DeleteAsync(id, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "删除持仓失败: {Id}", id);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>粘贴导入持仓（券商客户端「资金股票」列表整块复制）</summary>
    [HttpPost("portfolio/import")]
    [ProducesResponseType(typeof(StockImportResult), 200)]
    public async Task<IActionResult> Import([FromBody] StockImportRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.ImportAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "导入持仓失败");
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>卖出登记（减仓/清仓，返回本次已实现盈亏）</summary>
    [HttpPost("portfolio/sell")]
    [ProducesResponseType(typeof(StockMutationResult), 200)]
    public async Task<IActionResult> Sell([FromBody] StockSellRequest request, CancellationToken ct)
    {
        try
        {
            return Ok(await _portfolio.SellAsync(request, ct));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "卖出登记失败: {Code}", request.Code);
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
