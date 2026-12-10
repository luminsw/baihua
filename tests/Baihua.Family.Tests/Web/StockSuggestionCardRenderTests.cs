extern alias webui;

using System.Net;
using System.Text.RegularExpressions;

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
/// StockSuggestionCard 的独立渲染测试（交接文档 A2：交易计划表没有测试覆盖）。
///
/// 交易计划表只在点「算交易计划」之后才渲染，整页静态渲染点不了按钮，
/// 所以快照里一直没有它。这个组件是纯展示（不注入 IApiService、不发请求），
/// 可以直接实例化、给 TradePlan 传种子数据，把那条分支钉住。
///
/// 断言锚在 markup 里写死的中文表头 / class 上，不依赖资源文件文案。
/// </summary>
public class StockSuggestionCardRenderTests
{
    private sealed class NoopJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => ValueTask.FromResult(default(TValue)!);
    }

    /// <summary>种子计划：覆盖「可买 / 不可买」「实时 / 收盘 / 无日期」「有备注 / 无备注」四类分支。</summary>
    private static StockTradePlanResponse SeededTradePlan() => new()
    {
        TotalAssets = 285000m,
        AvailableCash = 80000m,
        CashRecorded = true,
        MaxPositionPct = 10m,
        Notes = new List<string>
        {
            "参考价优先取实时行情，取不到时用最后一根日 K 收盘",
            "预算 = min(总资产 × 单票上限 − 已持有市值, 可用现金)"
        },
        Plans = new List<StockTradePlanDto>
        {
            new()
            {
                Code = "600036", Name = "招商银行",
                Price = 33.50m, PriceDate = new DateTime(2026, 12, 10, 9, 41, 0), HasQuote = true,
                Atr = 0.84m, AtrPct = 2.51m,
                EntryLow = 33.08m, EntryHigh = 33.75m,
                StopPrice = 31.50m, StopPct = -5.97m,
                TargetPrice = 37.50m, TargetPct = 11.94m,
                Budget = 28500m, Shares = 800m, EstAmount = 26800m, EstFee = 8.04m, EstCash = 26808.04m,
                WeightAfterPct = 9.40m, RiskAmount = 1600m, RiskPctOfAssets = 0.56m,
                CanBuy = true, Notes = new List<string>()
            },
            new()
            {
                Code = "510300", Name = "沪深300ETF",
                Price = 3.90m, PriceDate = new DateTime(2026, 12, 9, 15, 0, 0), HasQuote = false,
                Atr = 0.05m, AtrPct = 1.28m,
                EntryLow = 3.88m, EntryHigh = 3.92m,
                StopPrice = 3.76m, StopPct = -3.59m,
                TargetPrice = 4.04m, TargetPct = 3.59m,
                Budget = 0m, Shares = 0m, EstAmount = 0m, EstFee = 0m, EstCash = 0m,
                WeightAfterPct = 0m, RiskAmount = 0m, RiskPctOfAssets = 0m,
                CanBuy = false,
                Notes = new List<string> { "K 线不足 14 根，ATR 不可靠", "预算为 0：已持有该票达单票上限" }
            },
            new()
            {
                Code = "600519", Name = "贵州茅台",
                Price = 1520m, PriceDate = default, HasQuote = false,
                Atr = 35.7m, AtrPct = 2.35m,
                EntryLow = 1502m, EntryHigh = 1531m,
                StopPrice = 1450m, StopPct = -4.61m,
                TargetPrice = 1590m, TargetPct = 4.61m,
                Budget = 28500m, Shares = 0m, EstAmount = 0m, EstFee = 0m, EstCash = 0m,
                WeightAfterPct = 0m, RiskAmount = 0m, RiskPctOfAssets = 0m,
                CanBuy = false,
                Notes = new List<string> { "参考价无效，未算股数" }
            }
        }
    };

    private static StockRecommendationResponse SeededRecommendations() => new()
    {
        Model = "deepseek-flash",
        GeneratedAt = new DateTime(2026, 12, 10, 9, 41, 0),
        Recommendations = new List<StockRecommendation>
        {
            new() { Code = "600036", Name = "招商银行", Score = 92, Action = "买入", Reason = "ROE 连续八季上行" }
        }
    };

    private static async Task<string> RenderAsync(StockTradePlanResponse? plan, string? planError = null,
        bool withResult = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        services.AddSingleton<IJSRuntime>(new NoopJsRuntime());

        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(webui::Baihua.Web.Components.Stock.StockSuggestionCard.Result)] =
                withResult ? SeededRecommendations() : null,
            [nameof(webui::Baihua.Web.Components.Stock.StockSuggestionCard.TradePlan)] = plan,
            [nameof(webui::Baihua.Web.Components.Stock.StockSuggestionCard.PlanError)] = planError,
            [nameof(webui::Baihua.Web.Components.Stock.StockSuggestionCard.Tab)] = "buy",
            [nameof(webui::Baihua.Web.Components.Stock.StockSuggestionCard.Condition)] = "价值 ｜ 银行 ｜ 长"
        });

        // HtmlRenderer 会把字符串插值里的中文编码成 &#x…;，解码后断言/快照才好读。
        // Razor 字面文本（如表头）本来就是明文，解码对它无影响。
        var raw = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<
                webui::Baihua.Web.Components.Stock.StockSuggestionCard>(parameters);
            return output.ToHtmlString();
        });
        return WebUtility.HtmlDecode(raw);
    }

    [Fact]
    public async Task 有交易计划时计划表头与三类参考价分支都渲染()
    {
        var html = await RenderAsync(SeededTradePlan());

        // 计划表只在 TradePlan != null 时渲染
        Assert.Contains("table table-sm align-middle small mb-2", html);
        // 表头是 markup 里写死的中文（不走资源文件）
        Assert.Contains("入场区间", html);
        Assert.Contains("止损（幅度）", html);
        Assert.Contains("目标 2R", html);
        Assert.Contains("止损亏损（占资产）", html);

        // 资产口径摘要
        Assert.Contains("285,000", html);
        Assert.Contains("可用现金 80,000 元", html);
        Assert.Contains("单票上限 <b>10%", html);
        Assert.Contains("可执行 <b>1</b> / 3 只", html);

        // 三种参考价来源：实时 / 收盘 / 无
        Assert.Contains("实时", html);
        Assert.Contains("12-09 收盘", html);
        // 无日期那条落在「无」分支；表格里「无」字也出现在别处，用紧邻结构锚定
        Assert.Contains(">无</div>", html);

        // 不可买的两行加 table-warning，可买那行不加
        Assert.Equal(2, CountOf(html, "class=\"table-warning\""));
        // 止损幅度与目标的红色 / 灰色小字
        Assert.Contains("-5.97%", html);
        Assert.Contains("+11.94%", html);

        // 口径说明 details + 两条计划级 Notes
        Assert.Contains("<details class=\"small text-muted\">", html);
        Assert.Contains("预算 = min(总资产 × 单票上限 − 已持有市值, 可用现金)", html);
    }

    [Fact]
    public async Task 无交易计划时不渲染计划表()
    {
        var html = await RenderAsync(null);

        Assert.DoesNotContain("table table-sm align-middle small mb-2", html);
        Assert.DoesNotContain("目标 2R", html);
        // 推荐表本身仍在（与计划表无关）
        Assert.Contains("table table-hover align-middle", html);
    }

    [Fact]
    public async Task 交易计划错误单独显示()
    {
        var html = await RenderAsync(null, planError: "行情拉取失败，未算计划");

        Assert.Contains("small text-warning mt-1", html);
        Assert.Contains("行情拉取失败，未算计划", html);
    }

    /// <summary>
    /// 快照锁：把整张交易计划表的 markup 钉住（含列顺序、class、备注小字）。
    /// 这是交接文档 A2 的核心——之前这块完全没有渲染基准。
    /// </summary>
    [Fact]
    public async Task 种子交易计划渲染快照不变()
    {
        var html = Normalize(await RenderAsync(SeededTradePlan()));
        var path = SnapshotPath("StockSuggestionCard-TradePlan-seeded.html");

        if (Environment.GetEnvironmentVariable("BAIHUA_REFRESH_SNAPSHOTS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, html);
            return;
        }

        Assert.True(File.Exists(path), $"快照文件缺失：{path}（用 BAIHUA_REFRESH_SNAPSHOTS=1 生成）");
        var expected = Normalize(File.ReadAllText(path));

        if (expected != html)
        {
            var i = 0;
            while (i < expected.Length && i < html.Length && expected[i] == html[i]) i++;
            var from = Math.Max(0, i - 160);
            Assert.Fail(
                $"渲染结果与快照不一致（首个差异在第 {i} 字符）。\n" +
                $"快照：…{Snippet(expected, from)}…\n" +
                $"实际：…{Snippet(html, from)}…\n" +
                "确认是有意改动就用 BAIHUA_REFRESH_SNAPSHOTS=1 重新生成。");
        }
    }

    private static string Snippet(string s, int from)
        => s[from..Math.Min(s.Length, from + 320)].ReplaceLineEndings(" ");

    /// <summary>与 StockAdvisorRenderTests.Normalize 同口径：抹掉缩进行空白与渲染时刻。</summary>
    private static string Normalize(string html)
    {
        var flat = string.Join("\n", html.ReplaceLineEndings("\n").Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0));
        flat = Regex.Replace(flat, @">(?:\s*\n\s*|\s{2,})<", "><");
        flat = Regex.Replace(flat, @"\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}", "<ts>");
        flat = Regex.Replace(flat, @"\b\d{1,2}:\d{2}:\d{2}\b", "<time>");
        return Regex.Replace(flat, @"\b\d{4}-\d{2}-\d{2}\b", "<date>");
    }

    private static string SnapshotPath(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "services", "BaiHua.slnx")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "tests", "Baihua.Family.Tests", "Web", "Snapshots", fileName);
    }

    private static int CountOf(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
        {
            n++;
        }
        return n;
    }
}
