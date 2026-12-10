extern alias webui;

using System.Net;

using Baihua.Contracts.Stock;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using Xunit;

namespace Baihua.Family.Tests.Web;

/// <summary>
/// 持仓表里的「计划」一行。
///
/// 计划贴在名称下面而不是单开一列（多数持仓没有计划，加一列等于把表挤窄），
/// 所以这里要证明三件事：有计划的才渲染、到期要显眼、长退出条件要截断但不能丢全文。
/// </summary>
public class StockPortfolioTablePlanRenderTests
{
    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);
    }

    private static StockHoldingDto Holding(string code, string name, DateTime? holdUntil = null,
        decimal? target = null, string? exitNote = null, bool due = false) => new()
    {
        Id = code.GetHashCode(),
        Code = code,
        Name = name,
        Account = "招行",
        Shares = 100m,
        CostPrice = 10m,
        Weight = 1m,
        Action = due ? "review" : "hold",
        PlanHoldUntil = holdUntil,
        PlanTargetPrice = target,
        PlanExitNote = exitNote,
        PlanDue = due
    };

    [Fact]
    public async Task 有计划才渲染计划行_并带上持到期与退出条件()
    {
        var html = await RenderAsync(
            Holding("600036", "招商银行", new DateTime(2027, 6, 30), 45.5m, "季报转弱就走"),
            Holding("000001", "平安银行"));   // 没设计划

        Assert.Contains("计划 持到 2027-06-30", html);
        Assert.Contains("目标 45.50", html);
        Assert.Contains("季报转弱就走", html);
        // 只有一只有计划：第二行不该渲染一个空的「计划」
        Assert.Equal(1, CountOf(html, "计划 持到"));
    }

    [Fact]
    public async Task 到期时给出到期徽标且不改买卖结论()
    {
        var html = await RenderAsync(
            Holding("600036", "招商银行", DateTime.Today.AddDays(-1), null, "继续拿要写理由", due: true));

        Assert.Contains("到期", html);
        Assert.Contains("text-warning fw-bold", html);
        // 只是提醒复核：动作徽标仍是服务端给的 review（复核），不是减仓/卖出
        Assert.Contains("复核", html);
        Assert.DoesNotContain("减仓", html);
    }

    [Fact]
    public async Task 长退出条件截断显示_全文留在title里()
    {
        const string longNote = "季报毛利率连续两个季度下滑且经营现金流转负就清仓";
        var html = await RenderAsync(Holding("600036", "招商银行", null, null, longNote));

        Assert.Contains(longNote[..16] + "…", html);   // 表里截断
        Assert.Contains($"title=\"{longNote}\"", html); // 全文可悬停查看
        Assert.Equal(1, CountOf(html, longNote));       // 全文只出现在 title 里，正文不重复
    }

    private static int CountOf(string text, string needle)
    {
        var n = 0;
        var i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; }
        return n;
    }

    private static async Task<string> RenderAsync(params StockHoldingDto[] holdings)
    {
        var api = new Mock<webui::Baihua.Web.Services.IApiService>(MockBehavior.Loose);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        services.AddSingleton(api.Object);
        services.AddSingleton<IJSRuntime>(new NoopJsRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Holdings"] = holdings.ToList(),
            ["Exposures"] = new List<StockCodeExposureDto>()
        });

        var raw = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<
                webui::Baihua.Web.Components.Stock.StockPortfolioTable>(parameters);
            return output.ToHtmlString();
        });
        return WebUtility.HtmlDecode(raw);
    }
}
