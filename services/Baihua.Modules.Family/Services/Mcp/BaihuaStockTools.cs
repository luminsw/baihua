using System.ComponentModel;
using System.Text.Json;
using Baihua.Modules.Family.Services.Stock;
using ModelContextProtocol.Server;

namespace Baihua.Modules.Family.Services.Mcp;

/// <summary>
/// 百花 MCP 工具：股票持仓只读能力（组合总览 / 规则建议 / 区间收益 / 阈值配置）。
/// 供 DSH / Claude Desktop / Cursor 等 MCP 客户端查询个人股票投资数据。
/// 所有数据走 <see cref="StockPortfolioService"/>，与 WebUI 共用同一套业务逻辑。
/// 写操作（记成交 / 改持仓 / 出入金）有意不在此处暴露——涉及真实账本，等确认机制设计好再加。
/// </summary>
[McpServerToolType]
public sealed class BaihuaStockTools
{
    private readonly StockPortfolioService _stock;
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptions.Web;

    public BaihuaStockTools(StockPortfolioService stock)
    {
        _stock = stock;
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
}
