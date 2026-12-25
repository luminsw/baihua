using System.Reflection;
using System.Text.Json;
using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Modules.Family.Services.Mcp;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using Xunit;

namespace Baihua.Family.Tests.Services.Mcp;

/// <summary>
/// 行情与持仓分析报告存储：Service 与 MCP 工具。
/// 内存 SQLite + EnsureCreated（与 BaihuaStockMcpToolsTests 同款），不触网、不碰真实库。
/// 重点防三件事：列举把全文喂给模型、html 正文被转义/截断、删除预览误落库。
/// </summary>
public class BaihuaStockReportTests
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

    private static StockAnalysisReportService NewService(PooledDbContextFactory<FamilyDbContext> factory)
        => new(factory, NullLogger<StockAnalysisReportService>.Instance);

    private static BaihuaStockTools NewTools(PooledDbContextFactory<FamilyDbContext> factory)
    {
        var portfolio = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        var reports = NewService(factory);
        return new BaihuaStockTools(portfolio, reports: reports);
    }

    private static StockReportSaveRequest NewRequest(string title = "持仓体检", string format = "md", string content = "# 结论\n现金太多")
        => new() { Title = title, Format = format, Content = content };

    private static JsonElement ParseOk(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement.Clone();
        Assert.True(root.GetProperty("ok").GetBoolean(), root.ToString());
        return root;
    }

    [Fact]
    public void 四个报告工具都挂在McpServerToolType上()
    {
        var type = typeof(BaihuaStockTools);
        Assert.NotNull(type.GetCustomAttribute<McpServerToolTypeAttribute>());

        var names = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(m => m.GetCustomAttributes<McpServerToolAttribute>())
            .Select(a => a.Name)
            .ToList();

        foreach (var expected in new[]
                 {
                     "baihua_stock_report_save", "baihua_stock_report_list",
                     "baihua_stock_report_get", "baihua_stock_report_delete"
                 })
            Assert.Contains(expected, names);
    }

    [Fact]
    public async Task 保存md后能按id读回全文与元数据()
    {
        var service = NewService(await NewDbAsync());
        var req = NewRequest();
        req.Summary = "现金超配";
        req.Author = "WorkBuddy";
        req.Codes = "510300,000333";
        req.Tags = "持仓体检";
        req.SourceTools = "baihua_stock_portfolio,baihua_stock_allocation";
        req.AsOf = new DateTime(2026, 12, 25, 11, 12, 0);

        var saved = await service.SaveAsync(req);
        Assert.True(saved.Ok, saved.Error);
        Assert.NotNull(saved.Report);
        var id = saved.Report!.Id;
        Assert.True(id > 0);

        var got = await service.GetAsync(id);
        Assert.NotNull(got);
        Assert.Equal("持仓体检", got!.Title);
        Assert.Equal("md", got.Format);
        Assert.Equal("# 结论\n现金太多", got.Content);
        Assert.Equal("现金超配", got.Summary);
        Assert.Equal("WorkBuddy", got.Author);
        Assert.Equal("510300,000333", got.Codes);
        Assert.Equal("持仓体检", got.Tags);
        Assert.Equal("baihua_stock_portfolio,baihua_stock_allocation", got.SourceTools);
        Assert.Equal(req.AsOf, got.AsOf);
        Assert.Equal(req.Content.Length, got.ContentLength);
    }

    [Fact]
    public async Task html正文不被转义也不被截断()
    {
        var service = NewService(await NewDbAsync());
        var html = "<!DOCTYPE html><html><body><script>var a = 1 < 2;</script><h1>涨 & 跌</h1></body></html>";
        var saved = await service.SaveAsync(NewRequest("行情研报", "html", html));

        var got = await service.GetAsync(saved.Report!.Id);
        Assert.Equal("html", got!.Format);
        Assert.Equal(html, got.Content);
        Assert.Equal(html.Length, got.ContentLength);
    }

    [Fact]
    public async Task 格式大小写归一_非法格式拒绝且不落库()
    {
        var service = NewService(await NewDbAsync());

        var upper = await service.SaveAsync(NewRequest(format: "HTML"));
        Assert.True(upper.Ok);
        Assert.Equal("html", (await service.GetAsync(upper.Report!.Id))!.Format);

        var bad = await service.SaveAsync(NewRequest(format: "pdf"));
        Assert.False(bad.Ok);
        Assert.Contains("格式", bad.Error ?? "");
        Assert.Equal(1, (await service.ListAsync()).Total);
    }

    [Theory]
    [InlineData("", "md", "# 正文")]
    [InlineData("标题", "md", "")]
    public async Task 空标题或空正文被拒且不落库(string title, string format, string content)
    {
        var service = NewService(await NewDbAsync());
        var result = await service.SaveAsync(NewRequest(title, format, content));
        Assert.False(result.Ok);
        Assert.Equal(0, (await service.ListAsync()).Total);
    }

    [Fact]
    public async Task 超长正文被拒且不落库()
    {
        var service = NewService(await NewDbAsync());
        var result = await service.SaveAsync(NewRequest(content: new string('x', 500_001)));
        Assert.False(result.Ok);
        Assert.Equal(0, (await service.ListAsync()).Total);
    }

    [Fact]
    public async Task 列举不含全文_按时间倒序_limit与truncated正确()
    {
        var service = NewService(await NewDbAsync());
        for (var i = 0; i < 3; i++)
            await service.SaveAsync(NewRequest($"报告{i}", content: $"正文{i}"));

        var all = await service.ListAsync();
        Assert.Equal(3, all.Total);
        Assert.Equal(3, all.Returned);
        Assert.False(all.Truncated);
        Assert.Equal("报告2", all.Items[0].Title);
        Assert.DoesNotContain("Content", all.Items[0].GetType().GetProperties().Select(p => p.Name));

        var limited = await service.ListAsync(limit: 2);
        Assert.Equal(2, limited.Returned);
        Assert.Equal(3, limited.Total);
        Assert.True(limited.Truncated);
    }

    [Fact]
    public async Task 按code_tag_format过滤且代码归一()
    {
        var service = NewService(await NewDbAsync());
        var a = NewRequest("A", "md", "A 正文");
        a.Codes = "510300，000333";   // 中文逗号
        a.Tags = "持仓体检,每日简报";
        await service.SaveAsync(a);
        var b = NewRequest("B", "html", "B 正文");
        b.Codes = "159915";
        b.Tags = "每日简报";
        await service.SaveAsync(b);

        Assert.Equal("510300,000333", (await service.ListAsync(code: "510300")).Items[0].Codes);
        Assert.Single((await service.ListAsync(code: "000333")).Items);
        Assert.Empty((await service.ListAsync(code: "999999")).Items);
        Assert.Equal(2, (await service.ListAsync(tag: "每日简报")).Total);
        Assert.Single((await service.ListAsync(format: "HTML")).Items);
        Assert.Equal("html", (await service.ListAsync(format: "HTML")).Items[0].Format);
    }

    [Fact]
    public async Task 删除预览不落库_confirm后才删()
    {
        var tools = NewTools(await NewDbAsync());
        var saved = ParseOk(await tools.ReportSave("待删", "md", "正文"));
        var id = saved.GetProperty("report").GetProperty("id").GetInt32();

        var preview = ParseOk(await tools.ReportDelete(id));
        Assert.True(preview.GetProperty("dryRun").GetBoolean());
        Assert.Equal(id, preview.GetProperty("change").GetProperty("id").GetInt32());
        Assert.Equal("待删", ParseOk(await tools.ReportGet(id))
            .GetProperty("report").GetProperty("title").GetString());

        var applied = ParseOk(await tools.ReportDelete(id, confirm: true));
        Assert.True(applied.GetProperty("removed").GetBoolean());
        using var doc = JsonDocument.Parse(await tools.ReportGet(id));
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task 服务未配置时四个工具都报错而不是抛异常()
    {
        var factory = await NewDbAsync();
        var portfolio = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
        var tools = new BaihuaStockTools(portfolio);

        foreach (var json in new[]
                 {
                     await tools.ReportSave("t", "md", "c"),
                     await tools.ReportList(),
                     await tools.ReportGet(1),
                     await tools.ReportDelete(1, confirm: true)
                 })
        {
            using var doc = JsonDocument.Parse(json);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("报告服务未配置", doc.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task MCP端到端_save_list_get_delete()
    {
        var tools = NewTools(await NewDbAsync());
        var saved = ParseOk(await tools.ReportSave(
            "2026-12-25 持仓体检", "html", "<h1>现金 77.8%</h1>",
            summary: "配置缺口是主要矛盾", codes: "510300,159915",
            tags: "持仓体检", sourceTools: "baihua_stock_portfolio"));
        var id = saved.GetProperty("report").GetProperty("id").GetInt32();
        Assert.True(id > 0);

        var list = ParseOk(await tools.ReportList(code: "510300"));
        var reports = list.GetProperty("reports");
        Assert.Equal(1, reports.GetProperty("total").GetInt32());
        Assert.False(reports.GetProperty("items")[0].TryGetProperty("content", out _));

        var got = ParseOk(await tools.ReportGet(id));
        Assert.Equal("<h1>现金 77.8%</h1>", got.GetProperty("report").GetProperty("content").GetString());
        Assert.Equal("html", got.GetProperty("report").GetProperty("format").GetString());

        Assert.True(ParseOk(await tools.ReportDelete(id, confirm: true)).GetProperty("removed").GetBoolean());
    }
}
