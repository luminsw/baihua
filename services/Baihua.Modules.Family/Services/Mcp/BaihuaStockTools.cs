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
    private readonly StockPortfolioService _stock;
    private readonly StockValuationService? _valuation;
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptions.Web;

    public BaihuaStockTools(StockPortfolioService stock, StockValuationService? valuation = null)
    {
        _stock = stock;
        _valuation = valuation;
    }

    [McpServerTool(Name = "baihua_stock_portfolio"), Description("查看百花股票组合总览：持仓明细（代码/名称/股数/成本价/现价/浮动盈亏/权重/规则结论/提示/持有计划）、总资产/本金/真实收益/仓位占比、各账户汇总、跨账户敞口、组合级警告。")]
    public async Task<string> Portfolio()
    {
        try
        {
            var p = await _stock.GetPortfolioAsync();
            return JsonSerializer.Serialize(new { ok = true, portfolio = p }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_advisor"), Description("查看百花股票规则建议：每只持仓的动作（hold/review/reduce）与触发提示（止损线/集中度/移动止损/分批止盈/时间止损），组合级警告，以及持有计划（持到/目标价/退出条件/是否到期）。只看结论不看原始数字，适合 AI 快速判断。")]
    public async Task<string> Advisor()
    {
        try
        {
            var p = await _stock.GetPortfolioAsync();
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
    public async Task<string> Performance()
    {
        try
        {
            var perf = await _stock.GetPerformanceAsync();
            return JsonSerializer.Serialize(new { ok = true, performance = perf }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_rule_settings"), Description("查看百花股票规则阈值配置：止损线/集中度上限/移动止损回撤/分批止盈线/时间止损天数/最小持仓数等当前生效值。")]
    public async Task<string> RuleSettings()
    {
        try
        {
            var s = await _stock.GetRuleSettingsAsync();
            return JsonSerializer.Serialize(new { ok = true, settings = s }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    // ---- 写操作（带 confirm 确认机制）----

    [McpServerTool(Name = "baihua_stock_add_holding"), Description("录入持仓（买入）。confirm=false（默认）只返回预览，confirm=true 才真正写入。code 为 6 位证券代码，shares 为股数（100 的整数倍），costPrice 为摊薄成本价，account 可选（多账户时必填），note 可选备注。同代码已有持仓时按加权成本合并。")]
    public async Task<string> AddHolding(string code, decimal shares, decimal costPrice, bool confirm = false, string? name = null, string? account = null, string? note = null)
    {
        try
        {
            var req = new StockHoldingRequest
            {
                Code = code, Name = name, Shares = shares, CostPrice = costPrice,
                Account = account, Note = note, UpdatePlan = false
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
            var result = await _stock.AddAsync(req);
            return JsonSerializer.Serialize(new { ok = true, result }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_sell"), Description("卖出登记。confirm=false（默认）只返回预览，confirm=true 才真正写入。code 为证券代码，shares 为卖出股数，price 为成交价，account 可选（多账户时必填），fee 可选（不传自动估算），note 可选。")]
    public async Task<string> Sell(string code, decimal shares, decimal price, bool confirm = false, decimal? fee = null, string? account = null, string? note = null)
    {
        try
        {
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
            var result = await _stock.SellAsync(req);
            return JsonSerializer.Serialize(new { ok = true, result }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_set_cash"), Description("设置账户可用现金（覆盖式，不是增减）。confirm=false（默认）只返回预览，confirm=true 才真正写入。account 可选（留空为默认账户），cash 为现金余额（元）。")]
    public async Task<string> SetCash(decimal cash, bool confirm = false, string? account = null)
    {
        try
        {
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
            var result = await _stock.SetCashAsync(req);
            return JsonSerializer.Serialize(new { ok = true, result }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_stock_record_capital"), Description("记入金/出金。confirm=false（默认）只返回预览，confirm=true 才真正写入。type 为 deposit（入金）或 withdraw（出金），amount 为金额（恒为正），account 可选，note 可选。")]
    public async Task<string> RecordCapital(string type, decimal amount, bool confirm = false, string? account = null, string? note = null)
    {
        try
        {
            if (type is not ("deposit" or "withdraw"))
                return JsonSerializer.Serialize(new { ok = false, error = "type 只能是 deposit 或 withdraw" }, JsonOpts);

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
            var result = await _stock.RecordCapitalFlowAsync(req);
            return JsonSerializer.Serialize(new { ok = true, result }, JsonOpts);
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

            var list = codes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var resp = await _valuation.GetAsync(list, ct);
            return JsonSerializer.Serialize(new { ok = true, items = resp.Items, fetchedAt = resp.FetchedAt }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }
}
