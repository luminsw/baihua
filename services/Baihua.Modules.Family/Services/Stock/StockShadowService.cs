using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Baihua.Modules.Family.Services.Stock;

/// <summary>
/// 影子模拟盘服务：虚拟组合的 CRUD + 行情合并 + 规则判定 + 快照。
/// 与真实账本完全隔离（独立表），仅在规则判定处复用
/// <see cref="StockPortfolioService.ApplyRules"/>（同一套阈值、同一套判定逻辑）。
///
/// 成交流水按真实费率扣费（<see cref="StockFeeMath"/>，板块感知：ETF/转债免印花税）：
/// 影子盘存在的意义是「零风险前向验证策略」，不扣费会让每个策略都跑赢真实账本，
/// 验证结论本身就是错的。买入费计入摊薄成本、卖出费从已实现盈亏里扣（成交表没有单独的 Fee 列）。
/// </summary>
public class StockShadowService
{
    private readonly IDbContextFactory<FamilyDbContext> _dbFactory;
    private readonly StockAdvisorService _market;
    private readonly ILogger<StockShadowService> _logger;
    private readonly StockFeeSettingsService? _fees;

    public StockShadowService(
        IDbContextFactory<FamilyDbContext> dbFactory,
        StockAdvisorService market,
        ILogger<StockShadowService> logger,
        StockFeeSettingsService? fees = null)
    {
        _dbFactory = dbFactory;
        _market = market;
        _logger = logger;
        _fees = fees;
    }

    #region 配置

    public async Task<StockShadowConfigDto> GetConfigAsync(CancellationToken ct = default)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockShadowConfigs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (row == null)
        {
            // 首次访问自动初始化
            row = new StockShadowConfig { Id = 1, InitialCapital = 100_000m, Cash = 100_000m, StartedAt = DateTime.Today, UpdatedAt = DateTime.UtcNow };
            db.StockShadowConfigs.Add(row);
            await db.SaveChangesAsync(ct);
        }
        return new StockShadowConfigDto { InitialCapital = row.InitialCapital, Cash = row.Cash, StartedAt = row.StartedAt };
    }

    public async Task<StockShadowResult> UpdateConfigAsync(decimal initialCapital, CancellationToken ct = default)
    {
        if (initialCapital <= 0) return new StockShadowResult { Error = "本金必须大于 0" };

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.StockShadowConfigs.FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (row == null)
        {
            row = new StockShadowConfig { Id = 1 };
            db.StockShadowConfigs.Add(row);
        }

        // 已有持仓时不允许改本金（会把盈亏算乱）
        var hasHoldings = await db.StockShadowHoldings.AnyAsync(ct);
        if (hasHoldings && row.InitialCapital != initialCapital)
            return new StockShadowResult { Error = "已有持仓，不能修改本金（清仓后可改）" };

        row.InitialCapital = initialCapital;
        // 只有从未成交过才把现金对齐到新本金：清仓后的现金里含已实现盈亏，
        // 重置成新本金等于把历史盈亏抹掉、NAV 曲线当场断掉
        if (!hasHoldings && !await db.StockShadowTrades.AnyAsync(ct)) row.Cash = initialCapital;
        row.StartedAt = row.StartedAt == default ? DateTime.Today : row.StartedAt;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new StockShadowResult { Ok = true };
    }

    #endregion

    #region 交易

    public async Task<StockShadowResult> RecordTradeAsync(StockShadowTradeRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Code)) return new StockShadowResult { Error = "代码不能为空" };
        if (request.Shares <= 0) return new StockShadowResult { Error = "股数必须大于 0" };
        if (request.Price <= 0) return new StockShadowResult { Error = "价格必须大于 0" };

        var code = request.Code.Trim();
        var side = request.Side?.ToLowerInvariant() == "sell" ? "sell" : "buy";
        // 买入按板块校验申报数量（卖出不限：零股必须能卖掉），与实盘录入同一套规则
        if (side == "buy")
        {
            var lotError = StockTradingUnit.Validate(request.Shares, code);
            if (lotError != null) return new StockShadowResult { Error = lotError };
        }
        var amount = request.Shares * request.Price;
        // 费率按代码识别板块：ETF/LOF 免印花税与过户费，可转债免印花税，其余走 A 股口径
        var feeSettings = _fees?.Get() ?? new StockFeeSettings();

        using var db = await _dbFactory.CreateDbContextAsync(ct);
        var config = await db.StockShadowConfigs.FirstOrDefaultAsync(x => x.Id == 1, ct);
        if (config == null)
        {
            config = new StockShadowConfig { Id = 1, InitialCapital = 100_000m, Cash = 100_000m, StartedAt = DateTime.Today, UpdatedAt = DateTime.UtcNow };
            db.StockShadowConfigs.Add(config);
            await db.SaveChangesAsync(ct);
        }

        // 查名称
        var name = "";
        try
        {
            var quotes = await _market.FetchQuotesAsync(new[] { code }, ct);
            name = quotes.FirstOrDefault(q => q.Code == code)?.Name ?? "";
        }
        catch { /* 离线时允许手填 */ }

        if (side == "buy")
        {
            var buyFee = StockFeeMath.BuyFee(feeSettings, amount, code);
            if (amount + buyFee > config.Cash)
                return new StockShadowResult
                {
                    Error = $"现金不足：需要 {amount + buyFee:N0}（含费用 {buyFee:N0}），可用 {config.Cash:N0}"
                };

            config.Cash -= amount + buyFee;

            // 摊薄成本含买入费（实盘的 CostPrice 就是券商口径的含费摊薄成本）：
            // 只从现金里扣费、不进货价的话，影子盘浮盈会系统性比真实账本乐观
            var costAmount = amount + buyFee;

            var holding = await db.StockShadowHoldings.FirstOrDefaultAsync(h => h.Code == code, ct);
            if (holding == null)
            {
                db.StockShadowHoldings.Add(new StockShadowHolding
                {
                    Code = code,
                    Name = name,
                    Shares = request.Shares,
                    CostPrice = costAmount / request.Shares,
                    OpenDate = DateTime.Today,
                    PeakPrice = request.Price,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
            }
            else
            {
                // 加权成本合并
                var totalShares = holding.Shares + request.Shares;
                holding.CostPrice = (holding.CostPrice * holding.Shares + costAmount) / totalShares;
                holding.Shares = totalShares;
                if (string.IsNullOrEmpty(holding.Name) && !string.IsNullOrEmpty(name)) holding.Name = name;
                holding.UpdatedAt = DateTime.UtcNow;
            }
        }
        else // sell
        {
            var holding = await db.StockShadowHoldings.FirstOrDefaultAsync(h => h.Code == code, ct);
            if (holding == null) return new StockShadowResult { Error = $"没有 {code} 的持仓" };
            if (holding.Shares < request.Shares) return new StockShadowResult { Error = $"持股不足：持有 {holding.Shares}，要卖 {request.Shares}" };

            var sellFee = StockFeeMath.SellFee(feeSettings, amount, code);
            var realizedPnl = (request.Price - holding.CostPrice) * request.Shares - sellFee;
            config.Cash += amount - sellFee;
            holding.Shares -= request.Shares;

            if (holding.Shares <= 0)
                db.StockShadowHoldings.Remove(holding);
            else
                holding.UpdatedAt = DateTime.UtcNow;

            db.StockShadowTrades.Add(new StockShadowTrade
            {
                Code = code,
                Name = holding.Name,
                Side = "sell",
                Shares = request.Shares,
                Price = request.Price,
                RealizedPnl = realizedPnl,
                TradeDate = DateTime.Today,
                Note = request.Note ?? "",
                CreatedAt = DateTime.UtcNow
            });
            config.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return new StockShadowResult { Ok = true };
        }

        db.StockShadowTrades.Add(new StockShadowTrade
        {
            Code = code,
            Name = name,
            Side = "buy",
            Shares = request.Shares,
            Price = request.Price,
            TradeDate = DateTime.Today,
            Note = request.Note ?? "",
            CreatedAt = DateTime.UtcNow
        });
        config.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new StockShadowResult { Ok = true };
    }

    #endregion

    #region 组合

    public async Task<StockShadowPortfolioDto> GetPortfolioAsync(CancellationToken ct = default)
    {
        var response = new StockShadowPortfolioDto { GeneratedAt = DateTime.Now };

        List<StockShadowHolding> holdings;
        StockShadowConfig? config;
        StockRuleSetting? ruleRow;
        StockRuleKnobSetting? knobRow;
        using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            holdings = await db.StockShadowHoldings.AsNoTracking().OrderBy(h => h.Id).ToListAsync(ct);
            config = await db.StockShadowConfigs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct);
            ruleRow = await db.StockRuleSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == StockPortfolioService.RuleSettingId, ct);
            knobRow = await db.StockRuleKnobSettings.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == StockPortfolioService.RuleSettingId, ct);
        }

        // 还没落过 config 行时按「新开影子盘」处理：本金 10 万、现金 10 万。
        // 不能把现金落成 0——首屏会显示「总资产 0」，而 GetConfigAsync 又会建一条 10 万的记录。
        var initialCapital = config?.InitialCapital ?? 100_000m;
        response.InitialCapital = initialCapital;
        response.TotalCash = config?.Cash ?? initialCapital;
        if (holdings.Count == 0)
        {
            // 空仓（刚建影子盘 / 清仓后）也是有效组合：总资产 = 现金，收益 = 现金 − 本金。
            // 以前这里直接 return，TotalEquity 留在默认 0，快照会把「10 万现金」记成 0 资产，
            // NAV 曲线随后从 0 跳到 10 万，收益与回撤全部失真。
            response.TotalMarketValue = 0m;
            response.TotalEquity = response.TotalCash;
            response.TotalPnl = response.TotalEquity - response.InitialCapital;
            response.TotalPnlPct = response.InitialCapital > 0
                ? response.TotalPnl / response.InitialCapital * 100m
                : 0m;
            return response;
        }

        // 阈值与费率都取当前生效值：影子盘验证的是「用户现在这套规则」，
        // 沿用代码默认会让改了阈值之后的影子盘信号与实盘对不上
        var limits = StockPortfolioService.ToRuleSettings(ruleRow, knobRow).ToThresholds();
        var fees = _fees?.Get() ?? new StockFeeSettings();

        // 拉实时行情
        var quotes = new Dictionary<string, StockQuote>(StringComparer.Ordinal);
        try
        {
            foreach (var q in await _market.FetchQuotesAsync(holdings.Select(h => h.Code), ct))
                if (!string.IsNullOrWhiteSpace(q.Code)) quotes[q.Code] = q;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "影子盘拉行情失败，按成本价显示");
        }

        // 移动止损峰值：从影子盘快照明细（简化：用 PeakPrice 字段，每次拍快照更新）
        foreach (var h in holdings)
        {
            var hasQuote = quotes.TryGetValue(h.Code, out var q) && q.Price > 0;
            var price = hasQuote ? q!.Price : h.CostPrice;

            var dto = new StockShadowHoldingDto
            {
                Id = h.Id,
                Code = h.Code,
                Name = string.IsNullOrEmpty(h.Name) && hasQuote ? q!.Name : h.Name,
                Shares = h.Shares,
                CostPrice = h.CostPrice,
                OpenDate = h.OpenDate,
                PeakPrice = Math.Max(h.PeakPrice, price),
                Price = price,
                HasQuote = hasQuote,
                MarketValue = h.Shares * price,
                Pnl = h.Shares * (price - h.CostPrice),
                PnlPct = h.CostPrice > 0 ? (price / h.CostPrice - 1m) * 100m : 0m
            };
            response.Holdings.Add(dto);
            response.TotalCost += h.Shares * h.CostPrice;
            response.TotalMarketValue += dto.MarketValue;
        }

        response.HoldingCount = response.Holdings.Count;
        response.TotalEquity = response.TotalMarketValue + response.TotalCash;
        response.TotalPnl = response.TotalEquity - response.InitialCapital;
        response.TotalPnlPct = response.InitialCapital > 0 ? response.TotalPnl / response.InitialCapital * 100m : 0m;

        // 权重
        foreach (var dto in response.Holdings)
            dto.Weight = response.TotalEquity > 0 ? dto.MarketValue / response.TotalEquity : 0m;

        // 规则判定（复用实盘 ApplyRules——需要 StockHoldingDto，做一层适配）
        var cashRecorded = config != null;
        foreach (var dto in response.Holdings)
        {
            var adapter = new StockHoldingDto
            {
                Id = dto.Id,
                Code = dto.Code,
                Name = dto.Name,
                Shares = dto.Shares,
                CostPrice = dto.CostPrice,
                CostValue = dto.Shares * dto.CostPrice,
                Price = dto.Price,
                MarketValue = dto.MarketValue,
                Pnl = dto.Pnl,
                PnlPct = dto.PnlPct,
                Weight = dto.Weight,
                HasQuote = dto.HasQuote
            };
            StockPortfolioService.ApplyRules(adapter, response.HoldingCount, cashRecorded,
                fees.MinTicketValue, StockFeeMath.Effective(fees, dto.Code).MinCommission,
                peakPrice: dto.PeakPrice, thresholds: limits);
            dto.Action = adapter.Action;
            dto.Alert = string.Join("；", adapter.Alerts);
        }

        return response;
    }

    #endregion

    #region 快照 / NAV

    public async Task<StockShadowResult> TakeSnapshotAsync(CancellationToken ct = default)
    {
        var portfolio = await GetPortfolioAsync(ct);
        var date = DateTime.Today;

        using var db = await _dbFactory.CreateDbContextAsync(ct);

        // 同日重记：删旧插新
        var old = await db.StockShadowSnapshots.Where(s => s.SnapshotDate == date).ToListAsync(ct);
        if (old.Count > 0) db.StockShadowSnapshots.RemoveRange(old);

        db.StockShadowSnapshots.Add(new StockShadowSnapshot
        {
            SnapshotDate = date,
            HoldingCount = portfolio.HoldingCount,
            CostValue = portfolio.TotalCost,
            MarketValue = portfolio.TotalMarketValue,
            Cash = portfolio.TotalCash,
            Equity = portfolio.TotalEquity,
            RealProfit = portfolio.TotalPnl,
            CreatedAt = DateTime.UtcNow
        });

        // 更新峰值（移动止损用）
        foreach (var h in portfolio.Holdings)
        {
            var row = await db.StockShadowHoldings.FirstOrDefaultAsync(x => x.Id == h.Id, ct);
            if (row != null && h.PeakPrice > row.PeakPrice) row.PeakPrice = h.PeakPrice;
        }

        await db.SaveChangesAsync(ct);
        return new StockShadowResult { Ok = true };
    }

    public async Task<List<StockShadowSnapshotDto>> GetNavAsync(CancellationToken ct = default)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.StockShadowSnapshots.AsNoTracking()
            .OrderBy(s => s.SnapshotDate)
            .Select(s => new StockShadowSnapshotDto
            {
                SnapshotDate = s.SnapshotDate,
                HoldingCount = s.HoldingCount,
                MarketValue = s.MarketValue,
                Cash = s.Cash,
                Equity = s.Equity,
                RealProfit = s.RealProfit
            })
            .ToListAsync(ct);
    }

    #endregion

    #region 流水

    public async Task<List<StockShadowTradeDto>> GetTradesAsync(CancellationToken ct = default)
    {
        using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.StockShadowTrades.AsNoTracking()
            .OrderByDescending(t => t.TradeDate).ThenByDescending(t => t.Id)
            .Select(t => new StockShadowTradeDto
            {
                Id = t.Id,
                Code = t.Code,
                Name = t.Name,
                Side = t.Side,
                Shares = t.Shares,
                Price = t.Price,
                RealizedPnl = t.RealizedPnl,
                TradeDate = t.TradeDate,
                Note = t.Note
            })
            .ToListAsync(ct);
    }

    #endregion
}
