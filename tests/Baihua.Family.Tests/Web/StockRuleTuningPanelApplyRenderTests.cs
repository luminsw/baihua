extern alias webui;

using System.Net;

using Baihua.Contracts.Stock;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Xunit;

namespace Baihua.Family.Tests.Web;

/// <summary>
/// 调参表里的「采用 / 恢复默认」。
///
/// 面板本身不发请求（规矩 5：纯展示），所以这里盯的是「按钮出现在该出现的地方」：
/// 当前值那一行不该有个点了没反应的「采用」；改过的项才给「恢复默认」；
/// 全默认时要明说「当前全部为默认值」，而不是留白让人以为坏了。
/// </summary>
public class StockRuleTuningPanelApplyRenderTests
{
    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);
    }

    private static StockRuleTuningDto Tuning(params string[] customRules)
    {
        var group = new StockRuleTuningGroupDto
        {
            Rule = "stoploss",
            Label = "止损线",
            CurrentValue = 0.85m,
            Reading = "超额为负 = 这条线确实躲开了下跌",
            Baseline = new StockThresholdCandidateDto { Threshold = -1m }
        };
        // 0.85 = 当前值（不该有「采用」按钮），0.80 = 可以采纳的一档
        foreach (var t in new[] { 0.80m, 0.85m })
            group.Candidates.Add(new StockThresholdCandidateDto { Threshold = t });

        return new StockRuleTuningDto
        {
            Source = "holdings",
            SampleCount = 12,
            Groups = { group },
            Settings = new StockRuleSettingsDto
            {
                CustomRules = customRules.ToList(),
                UpdatedAt = new DateTime(2026, 12, 10, 15, 30, 0)
            }
        };
    }

    private static async Task<string> RenderAsync(StockRuleTuningDto tuning, string? message = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Visible"] = true,
            ["Tuning"] = tuning,
            ["Loading"] = false,
            ["Message"] = message
        });

        var raw = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<
                webui::Baihua.Web.Components.Stock.StockRuleTuningPanel>(parameters);
            return output.ToHtmlString();
        });
        return WebUtility.HtmlDecode(raw);
    }

    private static int Count(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public async Task 只有非当前档才有采用按钮()
    {
        var html = await RenderAsync(Tuning());

        // 一个「采用」按钮（0.80 那行）+ 当前值那行没有；列头的「采用」是文字不是按钮
        Assert.Equal(1, Count(html, "<button"));
        Assert.Contains("采用", html);
        Assert.Contains("当前", html);
    }

    [Fact]
    public async Task 改过的项显示自定义徽标与恢复默认()
    {
        var html = await RenderAsync(Tuning("stoploss"));

        Assert.Contains("自定义", html);
        // 恢复默认（组标题旁）+ 采用（0.80 那行）= 2 个按钮；没有「全部恢复默认」（只有一个 custom 项时底部也会给）
        Assert.Contains("恢复默认", html);
        Assert.Contains("全部恢复默认", html);
    }

    [Fact]
    public async Task 全默认时明说而不是留白()
    {
        var html = await RenderAsync(Tuning());

        Assert.Contains("当前全部为默认值", html);
        Assert.DoesNotContain("全部恢复默认", html);
    }

    [Fact]
    public async Task 保存结果一句话显示在提示区()
    {
        var html = await RenderAsync(Tuning("stoploss"), "止损线 已改为 80%");

        Assert.Contains("止损线 已改为 80%", html);
    }
}
