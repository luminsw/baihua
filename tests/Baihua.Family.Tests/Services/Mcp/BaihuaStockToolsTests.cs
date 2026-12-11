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
/// 百花 MCP 股票工具测试（挂在 /mcp 端点、供 AI Agent 查询个人持仓数据）：
/// ① baihua_stock_portfolio：返回 ok=true + 持仓明细与汇总
/// ② baihua_stock_advisor：只返回动作/提示/计划（不含原始数字），适合 Agent 快速判断
/// ③ baihua_stock_rule_settings：返回当前生效阈值
/// ④ 空库时返回空列表而非报错
/// </summary>
public class BaihuaStockToolsTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync(Action<FamilyDbContext>? seed = null)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        seed?.Invoke(db);
        await db.SaveChangesAsync();
        return factory;
    }

    private static BaihuaStockTools NewTools(PooledDbContextFactory<FamilyDbContext> factory)
    {
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        return new BaihuaStockTools(svc);
    }

    private static void SeedHolding(FamilyDbContext db, string code, decimal shares, decimal cost)
        => db.StockHoldings.Add(new StockHolding
        {
            Code = code, Name = "测试票", Shares = shares, CostPrice = cost,
            OpenDate = DateTime.Today.AddMonths(-1), Account = "招行",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });

    private static void SeedCash(FamilyDbContext db, decimal cash)
        => db.StockAccountCashes.Add(new StockAccountCash { Account = "招行", Cash = cash, UpdatedAt = DateTime.UtcNow });

    [Fact]
    public async Task Portfolio_ReturnsOkWithHoldings()
    {
        var factory = await NewDbAsync(db =>
        {
            SeedCash(db, 50_000m);
            SeedHolding(db, "600036", 300m, 40m);
        });
        var tools = NewTools(factory);

        var json = await tools.Portfolio();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        var portfolio = root.GetProperty("portfolio");
        var holdings = portfolio.GetProperty("holdings").EnumerateArray().ToList();
        Assert.Single(holdings);
        Assert.Equal("600036", holdings[0].GetProperty("code").GetString());
        Assert.True(portfolio.GetProperty("totalAssets").GetDecimal() > 0);
        Assert.True(portfolio.GetProperty("cashRecorded").GetBoolean());
    }

    [Fact]
    public async Task Advisor_ReturnsOnlyActionableFields()
    {
        var factory = await NewDbAsync(db =>
        {
            SeedCash(db, 50_000m);
            SeedHolding(db, "600036", 300m, 40m);
        });
        var tools = NewTools(factory);

        var json = await tools.Advisor();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        var signals = root.GetProperty("signals").EnumerateArray().ToList();
        Assert.Single(signals);
        var s = signals[0];
        Assert.Equal("600036", s.GetProperty("code").GetString());
        // 必须有 action 和 alerts 字段（Agent 靠这两个判断）
        Assert.True(s.TryGetProperty("action", out _));
        Assert.True(s.TryGetProperty("alerts", out _));
        // 不应包含原始数字字段（如 costPrice / price）——advisor 是结论视图
        Assert.False(s.TryGetProperty("costPrice", out _));
        Assert.False(s.TryGetProperty("price", out _));
        // warnings 字段存在
        Assert.True(root.TryGetProperty("warnings", out _));
    }

    [Fact]
    public async Task RuleSettings_ReturnsOkWithThresholds()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var json = await tools.RuleSettings();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        var settings = root.GetProperty("settings");
        // 阈值字段必须存在（Agent 靠这些理解规则边界）
        Assert.True(settings.TryGetProperty("stopLossRatio", out _));
        Assert.True(settings.TryGetProperty("maxSingleWeight", out _));
    }

    [Fact]
    public async Task Portfolio_EmptyDb_ReturnsEmptyHoldings()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var json = await tools.Portfolio();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        var holdings = root.GetProperty("portfolio").GetProperty("holdings").EnumerateArray().ToList();
        Assert.Empty(holdings);
    }

    [Fact]
    public async Task Performance_ReturnsOk()
    {
        var factory = await NewDbAsync(db => SeedCash(db, 100_000m));
        var tools = NewTools(factory);

        var json = await tools.Performance();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.True(root.TryGetProperty("performance", out _));
    }

    // ---- 写工具 confirm 机制 ----

    [Fact]
    public async Task AddHolding_DryRun_DoesNotWrite()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var json = await tools.AddHolding("600036", 300m, 40m);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.True(root.GetProperty("dryRun").GetBoolean());
        // 预览模式不应有 result 字段
        Assert.False(root.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task AddHolding_Confirm_WritesToDb()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var json = await tools.AddHolding("600036", 300m, 40m, confirm: true);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.False(root.TryGetProperty("dryRun", out _));
        // 验证真的写入了
        await using var db = factory.CreateDbContext();
        var holding = db.StockHoldings.FirstOrDefault(h => h.Code == "600036");
        Assert.NotNull(holding);
    }

    [Fact]
    public async Task Sell_DryRun_DoesNotWrite()
    {
        var factory = await NewDbAsync(db => SeedHolding(db, "600036", 300m, 40m));
        var tools = NewTools(factory);

        var json = await tools.Sell("600036", 100m, 45m);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.True(root.GetProperty("dryRun").GetBoolean());
    }

    [Fact]
    public async Task RecordCapital_RejectsInvalidType()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var json = await tools.RecordCapital("invalid", 1000m);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.False(root.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task SetCash_Confirm_WritesToDb()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var json = await tools.SetCash(50_000m, confirm: true, account: "招行");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        await using var db = factory.CreateDbContext();
        var cash = db.StockAccountCashes.FirstOrDefault(c => c.Account == "招行");
        Assert.NotNull(cash);
        Assert.Equal(50_000m, cash.Cash);
    }

    [Fact]
    public async Task Valuation_未配置估值服务时返回错误()
    {
        var factory = await NewDbAsync();
        var tools = NewTools(factory);

        var json = await tools.Valuation("600519");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Contains("估值服务未配置", root.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Valuation_非法代码返回错误行不打网络()
    {
        var factory = await NewDbAsync();
        var svc = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        var valuation = new StockValuationService(new StockValuationCache(), NullLogger<StockValuationService>.Instance);
        var tools = new BaihuaStockTools(svc, valuation);

        // 600519x 会被截成 600519 去打网络，这里只用纯非法代码验证「不打网络」路径
        var json = await tools.Valuation("abc,xyz");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        var items = root.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        foreach (var item in items.EnumerateArray())
            Assert.False(string.IsNullOrEmpty(item.GetProperty("error").GetString()));
    }
}
