using System.ComponentModel;
using System.Text.Json;
using Baihua.Contracts.Stock;
using Baihua.Modules.Family.Services.Stock;
using ModelContextProtocol.Server;

namespace Baihua.Modules.Family.Services.Mcp;

/// <summary>
/// 百花 MCP 工具：股票持仓读写能力。
/// 供 DSH / Claude Desktop / Cursor 等 MCP 客户端查询和更新个人股票投资数据。
/// 所有数据走 <see cref="StockPortfolioService"/>，与 WebUI 共用同一套业务逻辑。
/// 写操作带 confirm 确认机制：confirm=false（默认）只返回预览，confirm=true 才真正写入。
/// </summary>
[McpServerToolType]
public sealed class BaihuaStockTools
{
    /// <summary>AI 复盘单次回给模型的建议条数上限（按时间倒序取最近的）</summary>
    private const int MaxReviewItems = 100;

    /// <summary>体检/对账条目上限（正常账本远小于此，截断只为防异常账本撑爆结果）</summary>
    private const int MaxDiagnosticItems = 50;
    private const int MaxReconciliationItems = 100;

    /// <summary>回测逐笔成交 / 影子盘成交与净值的回给上限</summary>
    private const int MaxBacktestTrades = 30;
    private const int MaxShadowTrades = 50;
    private const int MaxShadowNav = 60;

    private readonly StockPortfolioService _stock;
    private readonly StockValuationService? _valuation;
    private readonly StockBacktestService? _backtest;
    private readonly StockShadowService? _shadow;
    private readonly StockAllocationService? _allocation;
    private readonly StockAnalysisReportService? _reports;
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptions.Web;

    public BaihuaStockTools(
        StockPortfolioService stock,
        StockValuationService? valuation = null,
        StockBacktestService? backtest = null,
        StockShadowService? shadow = null,
        StockAllocationService? allocation = null,
        StockAnalysisReportService? reports = null)
    {
        _stock = stock;
        _valuation = valuation;
        _backtest = backtest;
        _shadow = shadow;
        _allocation = allocation;
        _reports = reports;
    }

    [McpServerTool(Name = "baihua_stock_portfolio"), Description("查看百花股票组合总览：持仓明细（代码/名称/股数/成本价/现价/浮动盈亏/权重/规则结论/提示/持有计划）、总资产/本金/真实收益/仓位占比、各账户汇总、跨账户敞口、组合级警告。")]
    public async Task<string> Portfolio(CancellationToken ct = default)
    {
        try
        {
            var p = await _stock.GetPortfolioAsync(ct);
            return JsonSerializer.Serialize(new { ok = true, portfolio = p }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_advisor"), Description("查看百花股票规则建议：每只持仓的动作（hold/review/reduce）与触发提示（止损线/集中度/移动止损/分批止盈/时间止损），组合级警告，以及持有计划（持到/目标价/退出条件/是否到期）。只看结论不看原始数字，适合 AI 快速判断。")]
    public async Task<string> Advisor(CancellationToken ct = default)
    {
        try
        {
            var p = await _stock.GetPortfolioAsync(ct);
            var signals = p.Holdings.Select(h => new
            {
                h.Code,
                h.Name,
                h.Action,
                h.Alerts,
                h.Weight,
                h.PlanHoldUntil,
                h.PlanTargetPrice,
                h.PlanExitNote,
                h.PlanDue
            }).ToList();
            return JsonSerializer.Serialize(new { ok = true, signals, warnings = p.Warnings }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_performance"), Description("查看百花股票区间收益：累计收益率、本金、真实收益、各阶段表现。")]
    public async Task<string> Performance(CancellationToken ct = default)
    {
        try
        {
            var perf = await _stock.GetPerformanceAsync(ct);
            return JsonSerializer.Serialize(new { ok = true, performance = perf }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_rule_settings"), Description("查看百花股票规则阈值配置：止损线/集中度上限/移动止损回撤/分批止盈线/时间止损天数/最小持仓数/减仓目标权重等当前生效值。")]
    public async Task<string> RuleSettings(CancellationToken ct = default)
    {
        try
        {
            var s = await _stock.GetRuleSettingsAsync(ct);
            return JsonSerializer.Serialize(new { ok = true, settings = s }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    // ---- 写操作（带 confirm 确认机制）----

    [McpServerTool(Name = "baihua_stock_add_holding"), Description("录入持仓（买入）。confirm=false（默认）只返回预览，confirm=true 才真正写入。code 为 6 位证券代码，shares 为股数（按板块校验：主板 100 股整数倍，科创板 200 股起、1 股递增，北交所 100 股起），costPrice 为摊薄成本价，account 可选（多账户时必填），note 可选备注。同代码已有持仓时按加权成本合并。")]
    public async Task<string> AddHolding(string code, decimal shares, decimal costPrice, bool confirm = false, string? name = null, string? account = null, string? note = null, CancellationToken ct = default)
    {
        try
        {
            var wantCode = (code ?? "").Trim();
            if (wantCode.Length != 6 || !wantCode.All(char.IsDigit))
                return JsonSerializer.Serialize(new { ok = false, error = "code 必须是 6 位数字" }, JsonOpts);
            if (shares <= 0)
                return JsonSerializer.Serialize(new { ok = false, error = "shares 必须大于 0" }, JsonOpts);
            var lotError = StockTradingUnit.Validate(shares, wantCode);
            if (lotError != null)
                return JsonSerializer.Serialize(new { ok = false, error = lotError }, JsonOpts);
            if (costPrice <= 0)
                return JsonSerializer.Serialize(new { ok = false, error = "costPrice 必须大于 0" }, JsonOpts);

            var req = new StockHoldingRequest
            {
                Code = (code ?? "").Trim(), Name = name ?? "", Shares = shares, CostPrice = costPrice,
                Account = account ?? "", Note = note ?? "", UpdatePlan = false
            };
            if (!confirm)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true,
                    message = $"将录入持仓：{code} {name} {shares} 股 × {costPrice} 元",
                    hint = "确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);
            }
            var result = await _stock.AddAsync(req, ct);
            return JsonSerializer.Serialize(new { ok = result.Success, result }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_sell"), Description("卖出登记。confirm=false（默认）只返回预览，confirm=true 才真正写入。code 为证券代码，shares 为卖出股数，price 为成交价，account 可选（多账户时必填），fee 可选（不传自动估算），note 可选。")]
    public async Task<string> Sell(string code, decimal shares, decimal price, bool confirm = false, decimal? fee = null, string? account = null, string? note = null, CancellationToken ct = default)
    {
        try
        {
            if (shares <= 0)
                return JsonSerializer.Serialize(new { ok = false, error = "shares 必须大于 0" }, JsonOpts);
            if (price <= 0)
                return JsonSerializer.Serialize(new { ok = false, error = "price 必须大于 0" }, JsonOpts);
            if (fee is < 0)
                return JsonSerializer.Serialize(new { ok = false, error = "fee 不能为负数" }, JsonOpts);

            var req = new StockSellRequest
            {
                Code = code, Shares = shares, Price = price,
                Fee = fee, Account = account, Note = note
            };
            if (!confirm)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true,
                    message = $"将卖出：{code} {shares} 股 × {price} 元 ≈ {shares * price:N0} 元",
                    hint = "确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);
            }
            var result = await _stock.SellAsync(req, ct);
            return JsonSerializer.Serialize(new { ok = result.Success, result }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_set_cash"), Description("设置账户可用现金（覆盖式，不是增减）。confirm=false（默认）只返回预览，confirm=true 才真正写入。account 可选（留空为默认账户），cash 为现金余额（元）。")]
    public async Task<string> SetCash(decimal cash, bool confirm = false, string? account = null, CancellationToken ct = default)
    {
        try
        {
            if (cash < 0)
                return JsonSerializer.Serialize(new { ok = false, error = "cash 不能为负数" }, JsonOpts);

            var req = new StockCashRequest { Account = account, Cash = cash };
            if (!confirm)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true,
                    message = $"将设置账户「{account ?? "默认"}」现金为 {cash:N0} 元",
                    hint = "确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);
            }
            var result = await _stock.SetCashAsync(req, ct);
            return JsonSerializer.Serialize(new { ok = result.Success, result }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_record_capital"), Description("记入金/出金。confirm=false（默认）只返回预览，confirm=true 才真正写入。type 为 deposit（入金）或 withdraw（出金），amount 为金额（恒为正），account 可选，note 可选。")]
    public async Task<string> RecordCapital(string type, decimal amount, bool confirm = false, string? account = null, string? note = null, CancellationToken ct = default)
    {
        try
        {
            if (type is not ("deposit" or "withdraw"))
                return JsonSerializer.Serialize(new { ok = false, error = "type 只能是 deposit 或 withdraw" }, JsonOpts);
            if (amount <= 0)
                return JsonSerializer.Serialize(new { ok = false, error = "amount 必须大于 0" }, JsonOpts);

            var req = new StockCapitalFlowRequest
            {
                Type = type, Amount = amount, Account = account, Note = note
            };
            if (!confirm)
            {
                var label = type == "deposit" ? "入金" : "出金";
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true,
                    message = $"将记录{label}：{amount:N0} 元（账户：{account ?? "默认"}）",
                    hint = "确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);
            }
            var result = await _stock.RecordCapitalFlowAsync(req, ct);
            return JsonSerializer.Serialize(new { ok = result.Success, result }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_valuation"), Description("查询一批 A 股代码的估值分位：PE/PB/PS 当期值与 5 年 / 3 年分位（「贵不贵」）。分位 0~100、越低越便宜，>80 视为贵。codes 为逗号分隔的 6 位代码（最多 40 只）。分位只说明贵贱的历史位置，不构成买卖理由。")]
    public async Task<string> Valuation(string codes, CancellationToken ct = default)
    {
        try
        {
            if (_valuation == null)
                return JsonSerializer.Serialize(new { ok = false, error = "估值服务未配置" }, JsonOpts);

            var list = StockCodeInput.Parse(codes);
            var resp = await _valuation.GetAsync(list, ct);
            return JsonSerializer.Serialize(new { ok = true, items = resp.Items, fetchedAt = resp.FetchedAt }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    // ---- 只读分析工具：交易计划 / AI 复盘 / 数据体检 / 回测 / 影子盘 / 政策单 / 对账 ----
    // 全部转调现有 Service，本类只做参数解析与输出裁剪；不扩大账本写面。

    [McpServerTool(Name = "baihua_stock_trade_plan"),
     Description("生成买入交易计划：入场区间（现价 -0.5~+0.3 ATR）、止损、2R 机械目标、单票预算、整手股数、预估费用、止损亏损占总资产比例。codes 为逗号分隔的 6 位代码（最多 10 只）；maxPositionPct 为单票上限（%，0=用默认 10%）。只做仓位算术，不判断标的优劣。")]
    public async Task<string> TradePlan(string codes, decimal maxPositionPct = 0m, CancellationToken ct = default)
    {
        try
        {
            var list = StockCodeInput.Parse(codes);
            var plan = await _stock.GetTradePlansAsync(list, maxPositionPct, ct);
            return JsonSerializer.Serialize(new { ok = true, plan }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_ai_review"),
     Description("AI 建议复盘：回看最近 N 天真实模型调用留下的推荐样本，按 buy/sell/hold 统计 5/20 日平均涨跌与方向命中率；无样本返回 null 而不是 0。days 默认 90，范围 5~365；建议条数超过 100 时截断并标 itemsTruncated。")]
    public async Task<string> AiReview(int days = 90, CancellationToken ct = default)
    {
        try
        {
            var r = await _stock.GetAiReviewAsync(days, ct);
            var review = new
            {
                r.Summary,
                r.Batches,
                items = r.Items.Take(MaxReviewItems).ToList(),
                r.Notes,
                r.Truncated,
                r.Days,
                r.GeneratedAt,
                itemsTruncated = r.Items.Count > MaxReviewItems
            };
            return JsonSerializer.Serialize(new { ok = true, review }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_diagnostics"),
     Description("账本数据体检：列出会让结论算错的录入缺口（缺现金/缺本金/成本异常/无买入流水/快照太稀/负现金），warn 级别会直接影响权重与集中度；只读，不做买卖建议。")]
    public async Task<string> Diagnostics(CancellationToken ct = default)
    {
        try
        {
            var d = await _stock.GetDiagnosticsAsync(ct);
            var diagnostics = new
            {
                d.GeneratedAt,
                items = d.Items.Take(MaxDiagnosticItems).ToList(),
                d.WarnCount,
                d.AccountCount,
                d.HoldingCount,
                d.TradeCount,
                d.SnapshotDays,
                itemsTruncated = d.Items.Count > MaxDiagnosticItems
            };
            return JsonSerializer.Serialize(new { ok = true, diagnostics }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_backtest"),
     Description("策略回测：历史日 K 上重演止损/移动止损/止盈/时间止损/集中度规则，输出每条规则的触发段数、信号后 5/20 日涨跌、后 20 日下跌占比，以及机械执行 vs 买入持有的收益/回撤。codes 留空=当前持仓；days 默认 365（30~1095）；initialCapital 默认 10 万；阈值五项可选覆盖。计算较慢，首次调用可能需要数秒。逐日净值与信号明细只回计数（navPointCount / signalCount），逐笔成交只回前 30 条。")]
    public async Task<string> Backtest(
        string? codes = null, int days = 365, decimal initialCapital = 100_000m,
        decimal? maxSingleWeight = null, decimal? stopLossRatio = null,
        decimal? trailingStopRatio = null, decimal? takeProfitRatio = null,
        int? minHoldingsForConcentration = null, CancellationToken ct = default)
    {
        try
        {
            if (_backtest == null)
                return JsonSerializer.Serialize(new { ok = false, error = "回测服务未配置" }, JsonOpts);

            var req = new StockBacktestRequestDto
            {
                Codes = codes, Days = days, InitialCapital = initialCapital,
                MaxSingleWeight = maxSingleWeight, StopLossRatio = stopLossRatio,
                TrailingStopRatio = trailingStopRatio, TakeProfitRatio = takeProfitRatio,
                MinHoldingsForConcentration = minHoldingsForConcentration
            };
            var r = await _backtest.RunAsync(req, ct);

            // 361 天的 Nav 有 361 个点，直接回给模型会撑爆结果：只回计数。
            var backtest = new
            {
                r.GeneratedAt,
                r.Codes,
                r.StartDate,
                r.EndDate,
                r.TradingDays,
                r.InitialCapital,
                r.Thresholds,
                r.Rules,
                r.Strategy,
                r.Baseline,
                trades = r.Trades.Take(MaxBacktestTrades).ToList(),
                tradeCount = r.Trades.Count,
                tradesTruncated = r.TradesTruncated || r.Trades.Count > MaxBacktestTrades,
                signalCount = r.Signals.Count,
                signalsTruncated = r.SignalsTruncated,
                navPointCount = r.Nav.Count,
                r.BaselineAvgForward5Pct,
                r.BaselineAvgForward20Pct,
                r.Notes
            };
            return JsonSerializer.Serialize(new { ok = true, backtest }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_shadow"),
     Description("影子模拟盘：独立虚拟组合（与真实账本隔离）的配置、持仓、总资产/收益/规则动作；可选带最近成交与净值快照。includeTrades/includeNav 默认 false。")]
    public async Task<string> Shadow(bool includeTrades = false, bool includeNav = false, CancellationToken ct = default)
    {
        try
        {
            if (_shadow == null)
                return JsonSerializer.Serialize(new { ok = false, error = "影子盘服务未配置" }, JsonOpts);

            var config = await _shadow.GetConfigAsync(ct);
            var portfolio = await _shadow.GetPortfolioAsync(ct);

            List<StockShadowTradeDto>? trades = null;
            int? tradeCount = null;
            bool tradesTruncated = false;
            if (includeTrades)
            {
                // Service 已按成交日倒序（最近的在前）
                var all = await _shadow.GetTradesAsync(ct);
                tradeCount = all.Count;
                tradesTruncated = all.Count > MaxShadowTrades;
                trades = all.Take(MaxShadowTrades).ToList();
            }

            List<StockShadowSnapshotDto>? nav = null;
            int? navCount = null;
            bool navTruncated = false;
            if (includeNav)
            {
                // Service 按快照日升序返回；这里只留最近 N 个点，并保持升序（便于直接画净值曲线）
                var all = await _shadow.GetNavAsync(ct);
                navCount = all.Count;
                navTruncated = all.Count > MaxShadowNav;
                nav = all.Skip(Math.Max(0, all.Count - MaxShadowNav)).ToList();
            }

            return JsonSerializer.Serialize(new
            {
                ok = true, config, portfolio,
                trades, tradeCount, tradesTruncated,
                nav, navCount, navTruncated
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_shadow_trade"),
     Description("影子模拟盘记一笔成交（与真实账本完全隔离，只动影子盘自己的表）。side=buy/sell，shares 为股数（买入按板块校验申报数量，卖出零股放行），price 为成交价，note 可选。confirm=false（默认）只返回预览，confirm=true 才写入。费用按实盘费率扣：买入费计入摊薄成本，卖出费从已实现盈亏里扣。")]
    public async Task<string> ShadowTrade(string code, string side, decimal shares, decimal price,
        bool confirm = false, string? note = null, CancellationToken ct = default)
    {
        try
        {
            if (_shadow == null)
                return JsonSerializer.Serialize(new { ok = false, error = "影子盘服务未配置" }, JsonOpts);

            var wantSide = (side ?? "").Trim().ToLowerInvariant();
            if (wantSide is not ("buy" or "sell"))
                return JsonSerializer.Serialize(new { ok = false, error = "side 只能是 buy 或 sell" }, JsonOpts);

            var wantCode = (code ?? "").Trim();

            // 预览也要跑一遍硬校验：以前传 100 股 × 1500 元、账户只有 10 万现金，
            // 预览仍返回 ok，用户确认后才报「现金不足」，预览等于没有信息量。
            if (wantCode.Length != 6 || !wantCode.All(char.IsDigit))
                return JsonSerializer.Serialize(new { ok = false, error = "code 必须是 6 位数字" }, JsonOpts);
            if (shares <= 0)
                return JsonSerializer.Serialize(new { ok = false, error = "shares 必须大于 0" }, JsonOpts);
            if (price <= 0)
                return JsonSerializer.Serialize(new { ok = false, error = "price 必须大于 0" }, JsonOpts);
            if (wantSide == "buy")
            {
                var lotError = StockTradingUnit.Validate(shares, wantCode);
                if (lotError != null)
                    return JsonSerializer.Serialize(new { ok = false, error = lotError }, JsonOpts);
            }

            if (!confirm)
            {
                var preview = await _shadow.GetPortfolioAsync(ct);
                var amount = shares * price;
                if (wantSide == "buy" && amount > preview.TotalCash)
                    return JsonSerializer.Serialize(new
                    {
                        ok = false,
                        error = $"影子盘现金不足：本次成交金额 {amount:N0} 元，可用 {preview.TotalCash:N0} 元（未计费用）"
                    }, JsonOpts);
                if (wantSide == "sell")
                {
                    var held = preview.Holdings.Where(h => h.Code == wantCode).Sum(h => h.Shares);
                    if (held < shares)
                        return JsonSerializer.Serialize(new
                        {
                            ok = false,
                            error = $"影子盘 {wantCode} 持仓不足：持有 {held:N0} 股，本次要卖 {shares:N0} 股"
                        }, JsonOpts);
                }

                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true,
                    message = $"将在影子盘{(wantSide == "buy" ? "买入" : "卖出")}：{wantCode} {shares} 股 × {price} 元 ≈ {shares * price:N0} 元",
                    hint = "确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);
            }

            var result = await _shadow.RecordTradeAsync(new StockShadowTradeRequest
            {
                Code = wantCode, Side = wantSide, Shares = shares, Price = price, Note = note
            }, ct);
            return JsonSerializer.Serialize(new { ok = result.Ok, error = result.Ok ? null : result.Error }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_shadow_snapshot"),
     Description("给影子盘记一条今日净值快照（同日重记会覆盖当天旧值），并把各持仓的峰值价推到最新（移动止损的输入）。confirm=false（默认）只返回预览。")]
    public async Task<string> ShadowSnapshot(bool confirm = false, CancellationToken ct = default)
    {
        try
        {
            if (_shadow == null)
                return JsonSerializer.Serialize(new { ok = false, error = "影子盘服务未配置" }, JsonOpts);

            if (!confirm)
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true,
                    message = $"将记录影子盘 {DateTime.Today:yyyy-MM-dd} 的净值快照（覆盖同日旧快照）并更新各持仓峰值价",
                    hint = "确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);

            var result = await _shadow.TakeSnapshotAsync(ct);
            return JsonSerializer.Serialize(new { ok = result.Ok, error = result.Ok ? null : result.Error }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_shadow_set_capital"),
     Description("设置影子盘初始本金（元）。有持仓时不能改（会把盈亏算乱）；从未成交过时现金跟着对齐到新本金，清仓后改则保留现金里的已实现盈亏。confirm=false（默认）只返回预览。")]
    public async Task<string> ShadowSetCapital(decimal initialCapital, bool confirm = false, CancellationToken ct = default)
    {
        try
        {
            if (_shadow == null)
                return JsonSerializer.Serialize(new { ok = false, error = "影子盘服务未配置" }, JsonOpts);

            var config = await _shadow.GetConfigAsync(ct);
            if (!confirm)
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true,
                    currentInitialCapital = config.InitialCapital,
                    message = $"将把影子盘本金从 {config.InitialCapital:N0} 元改为 {initialCapital:N0} 元",
                    hint = "确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);

            var result = await _shadow.UpdateConfigAsync(initialCapital, ct);
            return JsonSerializer.Serialize(new { ok = result.Ok, error = result.Ok ? null : result.Error }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_allocation"),
     Description("投资政策单：读本金/期限/可承受回撤与推导出的股票/债券/现金目标比例（风险档位 conservative/steady/balanced/aggressive）；没填过时返回按 3 年/20% 回撤的草稿。")]
    public async Task<string> Allocation(CancellationToken ct = default)
    {
        try
        {
            if (_allocation == null)
                return JsonSerializer.Serialize(new { ok = false, error = "投资政策服务未配置" }, JsonOpts);

            var policy = await _allocation.GetAsync(ct);
            return JsonSerializer.Serialize(new { ok = true, policy }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_set_allocation"),
     Description("保存投资政策单（本金/投资年限/可承受回撤 → 股票/债券/现金目标比例）。confirm=false（默认）只回显「当前 → 新值」与重算后的目标比例，confirm=true 才真正写入。principal 本金（元）；termYears 投资年限（年，0=按默认 3 年）；maxDrawdownPct 可承受回撤（%，正数）；stockPct/bondPct/cashPct 为手动比例（%），要么三项都填且合计 100%，要么都不填（不填则按期限与回撤推导）；note 可选备注。校验规则与 WebUI 完全一致。")]
    public async Task<string> SetAllocation(decimal principal, decimal termYears, decimal maxDrawdownPct,
        decimal? stockPct = null, decimal? bondPct = null, decimal? cashPct = null,
        string? note = null, bool confirm = false, CancellationToken ct = default)
    {
        try
        {
            if (_allocation == null)
                return JsonSerializer.Serialize(new { ok = false, error = "投资政策服务未配置" }, JsonOpts);

            var request = new StockAllocationSaveRequest
            {
                Principal = principal,
                TermYears = termYears,
                MaxDrawdownPct = maxDrawdownPct,
                StockPct = stockPct,
                BondPct = bondPct,
                CashPct = cashPct,
                Note = note ?? ""
            };

            // 预览与保存共用同一份校验，避免「预览放行、保存被拒」
            var problems = StockAllocationService.Validate(request);
            var targets = StockAllocationRules.Resolve(
                termYears, maxDrawdownPct, stockPct, bondPct, cashPct);
            var before = await _allocation.GetAsync(ct);

            var change = new
            {
                before = new
                {
                    before.HasPolicy, before.Principal, before.TermYears, before.MaxDrawdownPct,
                    before.StockTargetPct, before.BondTargetPct, before.CashTargetPct, before.Risk
                },
                after = new
                {
                    principal, termYears, maxDrawdownPct,
                    stockTargetPct = targets.StockPct,
                    bondTargetPct = targets.BondPct,
                    cashTargetPct = targets.CashPct,
                    risk = StockAllocationRules.RiskKey(targets.Risk),
                    manual = targets.Manual
                },
                notes = targets.Notes
            };

            if (problems.Count > 0)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false, dryRun = true,
                    error = string.Join("；", problems), change
                }, JsonOpts);
            }

            if (!confirm)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true, change,
                    hint = "确认无误后以 confirm=true 重新调用"
                }, JsonOpts);
            }

            var result = await _allocation.SaveAsync(request, ct);
            var after = await _allocation.GetAsync(ct);
            return JsonSerializer.Serialize(new
            {
                ok = result.Success, result, change,
                effective = new
                {
                    after.StockTargetPct, after.BondTargetPct, after.CashTargetPct, after.Risk
                }
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_reconciliation"),
     Description("持仓 ⇄ 流水对账：按 (账户,代码) 重放流水，列出股数/成本价/成本总额差异及修法；diffCount=0 表示两套账一致。")]
    public async Task<string> Reconciliation(CancellationToken ct = default)
    {
        try
        {
            var r = await _stock.GetReconciliationAsync(ct);
            var reconciliation = new
            {
                r.GeneratedAt,
                r.CheckedCount,
                r.DiffCount,
                r.Summary,
                items = r.Items.Take(MaxReconciliationItems).ToList(),
                itemsTruncated = r.Items.Count > MaxReconciliationItems
            };
            return JsonSerializer.Serialize(new { ok = true, reconciliation }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    // ---- 追加写操作：规则阈值 / 持有计划（同样 confirm 门槛，绝不替用户拍板）----

    /// <summary>规则项 → 当前生效值的可读形式，用于 confirm 预览</summary>
    private static decimal? CurrentThreshold(StockRuleSettingsDto s, string rule) => rule switch
    {
        "concentration" => s.MaxSingleWeight,
        "stoploss" => s.StopLossRatio,
        "trailing" => s.TrailingStopRatio,
        "takeprofit" => s.TakeProfitRatio,
        "minholdings" => s.MinHoldingsForConcentration,
        "reducetarget" => s.ReduceTargetWeight,
        _ => null
    };

    private static string FormatThreshold(string rule, decimal? v)
        => v is not { } x ? "(默认)" : rule == "minholdings" ? $"{x:F0} 只" : $"{x * 100m:0.##}%";

    [McpServerTool(Name = "baihua_stock_set_rule_thresholds"),
     Description("调整规则阈值。rule=concentration/stoploss/trailing/takeprofit/minholdings/reducetarget（减仓目标权重，默认 1/3），value 为小数（0.25=25%）；value 省略=该项恢复默认；rule=all 全部恢复默认。越界由服务端拒绝。confirm=false 只回显「当前 → 新值」。")]
    public async Task<string> SetRuleThresholds(string rule, decimal? value = null, bool confirm = false,
        CancellationToken ct = default)
    {
        try
        {
            var key = (rule ?? "").Trim().ToLowerInvariant();
            var settings = await _stock.GetRuleSettingsAsync(ct);
            var current = CurrentThreshold(settings, key);
            var preview = new
            {
                rule = key,
                current = FormatThreshold(key, current),
                next = key == "all" ? "全部恢复代码默认" : FormatThreshold(key, value)
            };

            if (!confirm)
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true, change = preview,
                    hint = "确认无误后以 confirm=true 重新调用"
                }, JsonOpts);

            var result = await _stock.SaveRuleThresholdAsync(
                new StockRuleThresholdUpdateRequest { Rule = key, Value = value }, ct);
            var after = await _stock.GetRuleSettingsAsync(ct);
            return JsonSerializer.Serialize(new { ok = result.Success, result, change = preview,
                effective = key == "all" ? null : FormatThreshold(key, CurrentThreshold(after, key)),
                customRules = after.CustomRules }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_update_holding_plan"),
     Description("写/改持有计划（持到日期、目标价、退出条件）。按 code(+account) 定位持仓，只改计划、不动股数与成本。三项都省略=删除该计划。confirm=false 只回显新旧计划。")]
    public async Task<string> UpdateHoldingPlan(string code, DateTime? holdUntil = null, decimal? targetPrice = null,
        string? exitNote = null, string? account = null, bool confirm = false, CancellationToken ct = default)
    {
        try
        {
            var wantCode = (code ?? "").Trim();
            var wantAccount = (account ?? "").Trim();
            var portfolio = await _stock.GetPortfolioAsync(ct);
            var matches = portfolio.Holdings
                .Where(h => string.Equals(h.Code, wantCode, StringComparison.Ordinal))
                .Where(h => wantAccount.Length == 0 || string.Equals((h.Account ?? "").Trim(), wantAccount, StringComparison.Ordinal))
                .ToList();

            if (matches.Count == 0)
            {
                var held = string.Join("、", portfolio.Holdings.Select(h => h.Code).Distinct());
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = wantCode.Length == 0 ? "code 不能为空" : $"{wantCode} 不在持仓中（当前持有：{held}）"
                }, JsonOpts);
            }
            if (matches.Count > 1)
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = $"{wantCode} 在多个账户持有，请用 account 指定：{string.Join("、", matches.Select(h => h.Account))}"
                }, JsonOpts);

            var holding = matches[0];
            var clearing = !holdUntil.HasValue && !targetPrice.HasValue && string.IsNullOrWhiteSpace(exitNote);
            var change = new
            {
                code = holding.Code,
                account = holding.Account ?? "",
                before = new
                {
                    holdUntil = holding.PlanHoldUntil?.ToString("yyyy-MM-dd"),
                    targetPrice = holding.PlanTargetPrice,
                    exitNote = holding.PlanExitNote
                },
                after = clearing
                    ? null
                    : new
                    {
                        holdUntil = holdUntil?.ToString("yyyy-MM-dd"),
                        targetPrice,
                        exitNote = (exitNote ?? "").Trim()
                    }
            };

            if (!confirm)
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true, change,
                    hint = clearing
                        ? "三项都为空 = 删除该持仓的持有计划；确认请以 confirm=true 重新调用"
                        : "确认无误后以 confirm=true 重新调用"
                }, JsonOpts);

            var result = await _stock.UpdateAsync(holding.Id, new StockHoldingRequest
            {
                Code = holding.Code,
                Name = holding.Name,
                Shares = holding.Shares,
                CostPrice = holding.CostPrice,
                Account = holding.Account,
                Note = holding.Note,
                UpdatePlan = true,
                PlanHoldUntil = holdUntil,
                PlanTargetPrice = targetPrice,
                PlanExitNote = exitNote
            }, ct);
            return JsonSerializer.Serialize(new { ok = result.Success, result, change }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    // ---- 行情与持仓分析报告：AI 分析完写入，人和其它 AI 回读 ----
    // 纯记录型数据，不参与账本计算，所以保存不加 confirm；删除保留 confirm 门槛。

    private static string ReportsNotConfigured()
        => JsonSerializer.Serialize(new { ok = false, error = "报告服务未配置" }, JsonOpts);

    [McpServerTool(Name = "baihua_stock_report_save"),
     Description("保存一份行情/持仓分析报告（md 或 html 全文），供人和其它 AI 回看。title 标题必填；format 为 md/html（大小写不敏感）；content 为正文全文，服务端原样保存、不转义（上限 50 万字符，超限拒绝）。可选：summary 一句话结论、author 产出者（模型/agent/人名）、codes 关联标的（逗号分隔 6 位代码）、asOf 报告所依据行情时点、tags 逗号分隔标签、sourceTools 本次调用过的 MCP 工具名。返回带 id 的报告元数据；修订请另存一条，不做覆盖。")]
    public async Task<string> ReportSave(string title, string format, string content,
        string? summary = null, string? author = null, string? codes = null, DateTime? asOf = null,
        string? tags = null, string? sourceTools = null, CancellationToken ct = default)
    {
        try
        {
            if (_reports == null) return ReportsNotConfigured();

            var result = await _reports.SaveAsync(new StockReportSaveRequest
            {
                Title = title, Format = format, Content = content,
                Summary = summary, Author = author, Codes = codes, AsOf = asOf,
                Tags = tags, SourceTools = sourceTools
            }, ct);
            return JsonSerializer.Serialize(new { ok = result.Ok, error = result.Error, report = result.Report }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_report_list"),
     Description("列举已保存的行情/持仓分析报告（只回元数据、不含正文，按时间倒序）。limit 默认 20（1~100）；format 可选 md/html；code 可选按关联标的精确筛选；tag 可选按标签筛选。返回 total/returned/truncated 与 items；要读全文请用 baihua_stock_report_get。")]
    public async Task<string> ReportList(int limit = 20, string? format = null, string? code = null,
        string? tag = null, CancellationToken ct = default)
    {
        try
        {
            if (_reports == null) return ReportsNotConfigured();
            var reports = await _reports.ListAsync(limit, format, code, tag, ct);
            return JsonSerializer.Serialize(new { ok = true, reports }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_report_get"),
     Description("按 id 读取一份行情/持仓分析报告的全文（md 或 html 原样返回），含标题、摘要、作者、关联标的、行情时点、标签、来源工具。先用 baihua_stock_report_list 取 id。人也可以直接用浏览器打开 /api/stock/reports/{id}。")]
    public async Task<string> ReportGet(int id, CancellationToken ct = default)
    {
        try
        {
            if (_reports == null) return ReportsNotConfigured();
            var report = await _reports.GetAsync(id, ct);
            if (report == null)
                return JsonSerializer.Serialize(new { ok = false, error = $"报告 {id} 不存在" }, JsonOpts);
            return JsonSerializer.Serialize(new { ok = true, report }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_report_delete"),
     Description("删除一份行情/持仓分析报告。confirm=false（默认）只回显即将删除的报告元数据，confirm=true 才真正删除。")]
    public async Task<string> ReportDelete(int id, bool confirm = false, CancellationToken ct = default)
    {
        try
        {
            if (_reports == null) return ReportsNotConfigured();
            var meta = await _reports.GetMetaAsync(id, ct);
            if (meta == null)
                return JsonSerializer.Serialize(new { ok = false, error = $"报告 {id} 不存在" }, JsonOpts);

            var change = new { id = meta.Id, title = meta.Title, format = meta.Format, createdAt = meta.CreatedAt };
            if (!confirm)
                return JsonSerializer.Serialize(new
                {
                    ok = true, dryRun = true, change,
                    hint = "确认无误后以 confirm=true 重新调用"
                }, JsonOpts);

            var removed = await _reports.DeleteAsync(id, ct);
            return JsonSerializer.Serialize(new
            {
                ok = removed, removed, change,
                error = removed ? null : $"报告 {id} 已不存在"
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }
}
