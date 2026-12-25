using System.Net;
using System.Text.Json;
using Baihua.Contracts.Stock;
using Baihua.Family.Tests.TestDoubles;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Baihua.Family.Tests.Routing;

/// <summary>
/// 分析报告只读 HTTP 端点回归：走完整 TestServer 路由与中间件，
/// 确认 html 原文不被转义、ContentType 正确、列举不含全文、不存在返回 404。
/// 写面只经 MCP，这里故意不测写路由（不该存在）。
/// </summary>
[Collection("Routing")]
public class StockReportRoutesTests
{
    [Fact]
    public async Task 报告端点_返回原文与ContentType_列举不含全文_不存在返回404()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), "baihua-report-routes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHome);
        var oldHome = Environment.GetEnvironmentVariable("BAIHUA_HOME");
        Environment.SetEnvironmentVariable("BAIHUA_HOME", tempHome);
        Baihua.Contracts.BaihuaPaths.Reset();

        try
        {
            using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("BAIHUA_SKIP_MUTEX", "true");
                    builder.UseSetting("BAIHUA_SKIP_ACCESS_CONTROL", "true");
                    builder.ConfigureServices(services =>
                    {
                        var dbPath = Path.Combine(tempHome, "baihua.db");
                        TestSqliteDb.ConfigureSqlite(services, dbPath, dbPath);
                    });
                });

            using var client = factory.CreateClient();
            var reports = factory.Services.GetRequiredService<StockAnalysisReportService>();

            const string html = "<!DOCTYPE html><html><body><h1>现金 77.8%</h1><script>var a=1<2;</script></body></html>";
            var saved = await reports.SaveAsync(new StockReportSaveRequest
            {
                Title = "持仓体检", Format = "html", Content = html
            });
            Assert.True(saved.Ok, saved.Error);
            var id = saved.Report!.Id;

            var htmlResp = await client.GetAsync($"/api/stock/reports/{id}");
            Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
            Assert.Contains("text/html", htmlResp.Content.Headers.ContentType!.ToString());
            Assert.Equal(html, await htmlResp.Content.ReadAsStringAsync());

            var mdSaved = await reports.SaveAsync(new StockReportSaveRequest
            {
                Title = "每日简报", Format = "md", Content = "# 结论\n现金太多"
            });
            var mdResp = await client.GetAsync($"/api/stock/reports/{mdSaved.Report!.Id}");
            Assert.Equal(HttpStatusCode.OK, mdResp.StatusCode);
            Assert.Contains("text/markdown", mdResp.Content.Headers.ContentType!.ToString());
            Assert.Equal("# 结论\n现金太多", await mdResp.Content.ReadAsStringAsync());

            var listResp = await client.GetAsync("/api/stock/reports");
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            using var doc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync());
            var items = doc.RootElement.GetProperty("items");
            Assert.Equal(2, items.GetArrayLength());
            Assert.False(items[0].TryGetProperty("content", out _));

            var missing = await client.GetAsync("/api/stock/reports/999999");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAIHUA_HOME", oldHome);
            Baihua.Contracts.BaihuaPaths.Reset();
            try { Directory.Delete(tempHome, recursive: true); } catch { }
        }
    }
}
