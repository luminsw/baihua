using Baihua.Contracts.Stock;
using Baihua.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 投资政策单：存三个输入（本金 / 期限 / 可承受回撤）与一个可选的手动比例覆盖。
///
/// 目标比例不存库，每次读的时候用 <see cref="StockAllocationRules"/> 现算——
/// 规则改了以后，所有人的政策自动跟着变，不会出现「库里存的 60% 是旧规则算的」这种两套真相。
/// </summary>
public class StockAllocationService
{
    /// <summary>单行表的固定主键</summary>
    public const int PolicyId = 1;

    private readonly IDbContextFactory<FamilyDbContext> _dbFactory;
    private readonly ILogger<StockAllocationService> _logger;

    public StockAllocationService(
        IDbContextFactory<FamilyDbContext> dbFactory,
        ILogger<StockAllocationService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    /// <summary>读政策；没填过时返回「按 3 年 / 20% 回撤」的草稿，HasPolicy=false</summary>
    public async Task<StockAllocationPolicyDto> GetAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockAllocationPolicies.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == PolicyId, ct);
        return ToDto(row);
    }

    /// <summary>保存政策（校验不通过时把原因带回界面，不抛异常）</summary>
    public async Task<StockAllocationSaveResult> SaveAsync(StockAllocationSaveRequest request, CancellationToken ct = default)
    {
        var problems = Validate(request);
        if (problems.Count > 0)
        {
            return new StockAllocationSaveResult
            {
                Success = false,
                Message = string.Join("；", problems)
            };
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockAllocationPolicies.FirstOrDefaultAsync(p => p.Id == PolicyId, ct);
        if (row == null)
        {
            row = new Data.Entities.StockAllocationPolicy { Id = PolicyId };
            db.StockAllocationPolicies.Add(row);
        }

        row.Principal = request.Principal;
        row.TermYears = request.TermYears;
        row.MaxDrawdownPct = request.MaxDrawdownPct;
        row.StockPct = request.StockPct;
        row.BondPct = request.BondPct;
        row.CashPct = request.CashPct;
        row.Note = (request.Note ?? "").Trim();
        row.UpdatedAt = DateTime.Now;

        await db.SaveChangesAsync(ct);
        _logger.LogInformation(
            "投资政策单已保存：本金 {Principal}，期限 {Term} 年，回撤 {Drawdown}%，手动={Manual}",
            row.Principal, row.TermYears, row.MaxDrawdownPct, row.StockPct.HasValue);

        return new StockAllocationSaveResult
        {
            Success = true,
            Message = "政策已保存",
            Policy = ToDto(row)
        };
    }

    /// <summary>
    /// 校验政策单输入。公开是为了让 MCP 的「预览」和真正的保存走同一套规则——
    /// 预览若自己写一份校验，迟早会出现「预览放行、保存被拒」。
    /// </summary>
    public static List<string> Validate(StockAllocationSaveRequest r)
    {
        var problems = new List<string>();
        if (r.Principal < 0m) problems.Add("本金不能是负数");
        if (r.Principal > 100_000_000m) problems.Add("本金超出合理范围（上限 1 亿）");
        if (r.TermYears < 0m || r.TermYears > 60m) problems.Add("投资年限要在 0–60 年之间");
        if (r.MaxDrawdownPct < 0m || r.MaxDrawdownPct > 100m) problems.Add("可承受回撤要在 0–100% 之间");

        var manual = new[] { r.StockPct, r.BondPct, r.CashPct };
        var filled = manual.Count(v => v.HasValue);
        if (filled is > 0 and < 3)
        {
            problems.Add("手动比例要么三项都填，要么都不填");
        }
        else if (filled == 3)
        {
            if (manual.Any(v => v!.Value < 0m || v.Value > 100m))
            {
                problems.Add("手动比例要在 0–100% 之间");
            }
            var sum = r.StockPct!.Value + r.BondPct!.Value + r.CashPct!.Value;
            if (Math.Abs(sum - 100m) > 0.5m)
            {
                problems.Add($"手动比例合计 {sum:N1}%，要等于 100%");
            }
        }

        return problems;
    }

    private static StockAllocationPolicyDto ToDto(Data.Entities.StockAllocationPolicy? row)
    {
        if (row == null)
        {
            var draft = StockAllocationRules.Resolve(
                StockAllocationRules.DefaultTermYears, 20m, null, null, null);
            return new StockAllocationPolicyDto
            {
                HasPolicy = false,
                Principal = 0m,
                TermYears = StockAllocationRules.DefaultTermYears,
                MaxDrawdownPct = 20m,
                StockTargetPct = draft.StockPct,
                BondTargetPct = draft.BondPct,
                CashTargetPct = draft.CashPct,
                Risk = StockAllocationRules.RiskKey(draft.Risk),
                Manual = false,
                Notes = new List<string> { "还没填过政策，下面是按「3 年 / 可忍 20% 回撤」算的草稿" }
                    .Concat(draft.Notes).ToList()
            };
        }

        var targets = StockAllocationRules.Resolve(
            row.TermYears, row.MaxDrawdownPct, row.StockPct, row.BondPct, row.CashPct);

        return new StockAllocationPolicyDto
        {
            HasPolicy = true,
            Principal = row.Principal,
            TermYears = row.TermYears,
            MaxDrawdownPct = row.MaxDrawdownPct,
            StockPct = row.StockPct,
            BondPct = row.BondPct,
            CashPct = row.CashPct,
            Note = row.Note,
            UpdatedAt = row.UpdatedAt,
            StockTargetPct = targets.StockPct,
            BondTargetPct = targets.BondPct,
            CashTargetPct = targets.CashPct,
            Risk = StockAllocationRules.RiskKey(targets.Risk),
            Manual = targets.Manual,
            Notes = targets.Notes.ToList()
        };
    }
}
