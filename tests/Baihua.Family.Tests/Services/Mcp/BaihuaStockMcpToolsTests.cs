using System.Text.Json;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services.Mcp;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Baihua.Family.Tests.Services.Mcp;

/// <summary>
/// 百花 MCP 股票「只读分析」工具测试（计划见 docs/STOCK_MCP_ENHANCEMENT_PLAN.md 第 3/4 节）：
/// trade_plan / ai_review / diagnostics / backtest / shadow / allocation / reconciliation。
/// 空库路径必须返回 ok=true + 说明，而不是抛异常或回 0 冒充结论；
/// 回测结果必须裁剪掉 Nav / Signals 大数组（只回计数）。
/// 构造时 StockAdvisorService 传 null：空库路径不会走到行情，用于隔离外部网络。
/// </summary>
public class BaihuaStockMcpToolsTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        return factory;
    }

    private static StockPortfolioService NewPortfolio(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, null!, NullLogger<StockPortfolioService>.Instance);

    private static BaihuaStockTools NewTools(PooledDbContextFactory<FamilyDbContext> factory)
    {
        var portfolio = NewPortfolio(factory);
        var shadow = new StockShadowService(factory, null!, NullLogger<StockShadowService>.Instance);
        var allocation = new StockAllocationService(factory, NullLogger<StockAllocationService>.Instance);
        var backtest = new StockBacktestService(factory, portfolio, null!, NullLogger<StockBacktestService>.Instance);
        return new BaihuaStockTools(portfolio, null, backtest, shadow, allocation);
    }

    private static JsonElement ParseOk(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement.Clone();
        Assert.True(root.GetProperty("ok").GetBoolean(), root.ToString());
        return root;
    }

    [Fact]
    public async Task TradePlan_没有代码_返回说明而不是报错()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var root = ParseOk(await tools.TradePlan(""));
        var plan = root.GetProperty("plan");
        var notes = plan.GetProperty("notes").EnumerateArray().Select(n => n.GetString()).ToList();

        Assert.Contains(notes, n => n != null && n.Contains("没有给股票代码"));
        Assert.Equal(0, plan.GetProperty("plans").GetArrayLength());
    }

    [Fact]
    public async Task TradePlan_null代码_同样返回说明()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var root = ParseOk(await tools.TradePlan(null!));
        var notes = root.GetProperty("plan").GetProperty("notes").EnumerateArray().Select(n => n.GetString()).ToList();

        Assert.Contains(notes, n => n != null && n.Contains("没有给股票代码"));
    }

    [Fact]
    public async Task SetRuleThresholds_默认只预览_confirm后才落库()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        // 预览：不回写
        var preview = ParseOk(await tools.SetRuleThresholds("stoploss", 0.80m));
        Assert.True(preview.GetProperty("dryRun").GetBoolean());
        Assert.Equal("85%", preview.GetProperty("change").GetProperty("current").GetString());
        Assert.Equal("80%", preview.GetProperty("change").GetProperty("next").GetString());
        Assert.Equal(0.85m, (await NewPortfolio(factory).GetRuleSettingsAsync()).StopLossRatio);

        // 确认：落库并回显生效值
        var applied = ParseOk(await tools.SetRuleThresholds("stoploss", 0.80m, confirm: true));
        Assert.Equal("80%", applied.GetProperty("effective").GetString());
        Assert.Equal(0.80m, (await NewPortfolio(factory).GetRuleSettingsAsync()).StopLossRatio);
    }

    [Fact]
    public async Task SetRuleThresholds_越界被服务端拒绝_不改库()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        // 止损线合理区间是 60%~95%，10% 属于「看不懂的数字」，应拒绝而不是夹到边界
        using var doc = JsonDocument.Parse(await tools.SetRuleThresholds("stoploss", 0.10m, confirm: true));
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(0.85m, (await NewPortfolio(factory).GetRuleSettingsAsync()).StopLossRatio);
    }

    [Fact]
    public async Task SetRuleThresholds_不传value即恢复默认()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        await tools.SetRuleThresholds("stoploss", 0.80m, confirm: true);
        var restored = ParseOk(await tools.SetRuleThresholds("stoploss", null, confirm: true));

        Assert.Equal("85%", restored.GetProperty("effective").GetString());
        Assert.Equal(0.85m, (await NewPortfolio(factory).GetRuleSettingsAsync()).StopLossRatio);
    }

    [Fact]
    public async Task UpdateHoldingPlan_预览不写_确认后写入_三项全空即删除()
    {
        var factory = await NewDbAsync();
        using (var db = factory.CreateDbContext())
        {
            db.StockHoldings.Add(new StockHolding
            {
                Code = "600036", Name = "招商银行", Shares = 100m, CostPrice = 10m,
                OpenDate = DateTime.Today, Account = "", Note = "",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var tools = NewTools(factory);
        var planDate = DateTime.Today.AddMonths(6);

        // 预览：不动库
        var preview = ParseOk(await tools.UpdateHoldingPlan("600036", planDate, 12m, "跌破 9.2 清仓"));
        Assert.True(preview.GetProperty("dryRun").GetBoolean());
        var before = (await NewPortfolio(factory).GetPortfolioAsync()).Holdings.Single();
        Assert.Null(before.PlanTargetPrice);

        // 确认：写入
        ParseOk(await tools.UpdateHoldingPlan("600036", planDate, 12m, "跌破 9.2 清仓", confirm: true));
        var after = (await NewPortfolio(factory).GetPortfolioAsync()).Holdings.Single();
        Assert.Equal(12m, after.PlanTargetPrice);
        Assert.Equal("跌破 9.2 清仓", after.PlanExitNote);
        Assert.Equal(100m, after.Shares);        // 只动计划，不动股数
        Assert.Equal(10m, after.CostPrice);      // 也不动成本价

        // 三项全空 = 删除计划
        ParseOk(await tools.UpdateHoldingPlan("600036", null, null, null, confirm: true));
        var cleared = (await NewPortfolio(factory).GetPortfolioAsync()).Holdings.Single();
        Assert.Null(cleared.PlanTargetPrice);
        Assert.Null(cleared.PlanExitNote);
    }

    [Fact]
    public async Task UpdateHoldingPlan_代码不在持仓时给出可执行提示()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        using var doc = JsonDocument.Parse(await tools.UpdateHoldingPlan("600519", null, 100m, "x"));
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("不在持仓中", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task AiReview_空库_返回notes而不是0命中率()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var root = ParseOk(await tools.AiReview());
        var review = root.GetProperty("review");
        var notes = review.GetProperty("notes").EnumerateArray().Select(n => n.GetString()).ToList();

        Assert.Contains(notes, n => n != null && n.Contains("还没有 AI 建议记录"));
        // 无样本时不能给出任何汇总行（0% 会被读成「一条都没猜对」）
        Assert.Equal(0, review.GetProperty("summary").GetArrayLength());
        Assert.Equal(0, review.GetProperty("items").GetArrayLength());
        Assert.False(review.GetProperty("itemsTruncated").GetBoolean());
    }

    [Fact]
    public async Task Diagnostics_空库_ok且零持仓()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var root = ParseOk(await tools.Diagnostics());
        var diagnostics = root.GetProperty("diagnostics");

        Assert.Equal(0, diagnostics.GetProperty("holdingCount").GetInt32());
        Assert.Equal(0, diagnostics.GetProperty("tradeCount").GetInt32());
        Assert.True(diagnostics.TryGetProperty("warnCount", out _));
        Assert.True(diagnostics.TryGetProperty("items", out _));
    }

    [Fact]
    public async Task Backtest_空库_返回notes且不含逐日大数组()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var root = ParseOk(await tools.Backtest());
        var backtest = root.GetProperty("backtest");
        var notes = backtest.GetProperty("notes").EnumerateArray().Select(n => n.GetString()).ToList();

        Assert.Contains(notes, n => n != null && n.Contains("没有可回测"));
        // 裁剪契约：Nav / Signals 只回计数，不回列表
        Assert.False(backtest.TryGetProperty("nav", out _));
        Assert.False(backtest.TryGetProperty("signals", out _));
        Assert.True(backtest.TryGetProperty("navPointCount", out _));
        Assert.True(backtest.TryGetProperty("signalCount", out _));
        Assert.Equal(0, backtest.GetProperty("tradeCount").GetInt32());
    }

    [Fact]
    public async Task Shadow_空库_ok且默认不带成交与净值()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var root = ParseOk(await tools.Shadow());
        var portfolio = root.GetProperty("portfolio");

        Assert.Equal(0, portfolio.GetProperty("holdingCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("trades").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("nav").ValueKind);
    }

    [Fact]
    public async Task Allocation_空库_返回草稿且三档合计100()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var root = ParseOk(await tools.Allocation());
        var policy = root.GetProperty("policy");

        Assert.False(policy.GetProperty("hasPolicy").GetBoolean());
        Assert.Equal("steady", policy.GetProperty("risk").GetString());
        var sum = policy.GetProperty("stockTargetPct").GetDecimal()
                  + policy.GetProperty("bondTargetPct").GetDecimal()
                  + policy.GetProperty("cashTargetPct").GetDecimal();
        Assert.Equal(100m, sum);
        Assert.NotEmpty(policy.GetProperty("notes").EnumerateArray());
    }

    [Fact]
    public async Task Reconciliation_空库_两套账一致()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var root = ParseOk(await tools.Reconciliation());
        var reconciliation = root.GetProperty("reconciliation");

        Assert.Equal(0, reconciliation.GetProperty("diffCount").GetInt32());
        Assert.Equal(0, reconciliation.GetProperty("checkedCount").GetInt32());
        Assert.False(reconciliation.GetProperty("itemsTruncated").GetBoolean());
    }

    [Fact]
    public async Task Shadow_带成交与净值_成交最近在前且净值保持升序()
    {
        var factory = await NewDbAsync();
        await using (var db = factory.CreateDbContext())
        {
            db.StockShadowConfigs.Add(new StockShadowConfig
            {
                Id = 1, InitialCapital = 100_000m, Cash = 90_000m,
                StartedAt = DateTime.Today.AddDays(-10), UpdatedAt = DateTime.UtcNow
            });
            db.StockShadowTrades.Add(new StockShadowTrade
            {
                Code = "600036", Name = "招行", Side = "buy", Shares = 100m, Price = 40m,
                TradeDate = DateTime.Today.AddDays(-3), CreatedAt = DateTime.UtcNow
            });
            db.StockShadowTrades.Add(new StockShadowTrade
            {
                Code = "600036", Name = "招行", Side = "sell", Shares = 100m, Price = 45m, RealizedPnl = 500m,
                TradeDate = DateTime.Today.AddDays(-1), CreatedAt = DateTime.UtcNow
            });
            db.StockShadowSnapshots.Add(new StockShadowSnapshot
            {
                SnapshotDate = DateTime.Today.AddDays(-2), Equity = 100_000m, CreatedAt = DateTime.UtcNow
            });
            db.StockShadowSnapshots.Add(new StockShadowSnapshot
            {
                SnapshotDate = DateTime.Today.AddDays(-1), Equity = 101_000m, CreatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var tools = NewTools(factory);

        var root = ParseOk(await tools.Shadow(includeTrades: true, includeNav: true));

        var trades = root.GetProperty("trades").EnumerateArray().ToList();
        Assert.Equal(2, trades.Count);
        // 最近的成交在前（模型先看最新一笔）
        Assert.Equal("sell", trades[0].GetProperty("side").GetString());
        Assert.Equal(2, root.GetProperty("tradeCount").GetInt32());

        var nav = root.GetProperty("nav").EnumerateArray().ToList();
        Assert.Equal(2, nav.Count);
        // 净值保持升序，便于直接画曲线
        Assert.True(nav[0].GetProperty("snapshotDate").GetDateTime()
                    < nav[1].GetProperty("snapshotDate").GetDateTime());
        Assert.Equal(2, root.GetProperty("navCount").GetInt32());
    }

    [Fact]
    public async Task 未注册可选服务时_三个工具各自返回未配置()
    {
        var factory = await NewDbAsync();
        var tools = new BaihuaStockTools(NewPortfolio(factory));

        foreach (var json in new[]
                 {
                     await tools.Backtest(),
                     await tools.Shadow(),
                     await tools.Allocation()
                 })
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.False(root.GetProperty("ok").GetBoolean());
            Assert.Contains("服务未配置", root.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task ShadowTrade_预览时现金不足直接拒绝()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        // 新旧本金都是 10 万：100 股 × 1500 元 = 15 万，确认前就该拦下，而不是预览 ok、写入才报错
        var json = await tools.ShadowTrade("600519", "buy", 100m, 1500m);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Contains("现金不足", root.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ShadowTrade_预览时持仓不足直接拒绝()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var json = await tools.ShadowTrade("600519", "sell", 100m, 1500m);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Contains("持仓不足", root.GetProperty("error").GetString());
    }

    [Fact]
    public async Task AddHolding_预览时按板块校验股数()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        // 贵州茅台是主板：150 股不是 100 的整数倍，预览就该拒绝
        var json = await tools.AddHolding("600519", 150m, 1500m);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Contains("100", root.GetProperty("error").GetString());
    }

    [Fact]
    public async Task RecordCapital_预览时金额必须为正()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var json = await tools.RecordCapital("deposit", 0m);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Contains("大于 0", root.GetProperty("error").GetString());
    }
}
