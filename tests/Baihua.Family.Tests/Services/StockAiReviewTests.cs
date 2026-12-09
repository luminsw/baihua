using Baihua.Contracts.Stock;
using Baihua.Data;
using Baihua.Data.Entities;
using Baihua.Modules.Family.Services;
using Baihua.Modules.Family.Services.Stock;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using System.Globalization;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// AI 建议复盘：把「推荐了什么」和「之后涨没涨」对上。
/// K 线通过覆写 <see cref="StockPortfolioService.FetchKlineRawAsync"/> 造，不打外网。
///
/// 注意：缓存命中不重复落库这条不在这里测——<c>GetRecommendationsAsync</c> 直连模型客户端、不可替身，
/// 该性质由真实接口 E2E 验证（同一条件连跑两次，行数不变）。
/// </summary>
public class StockAiReviewTests
{
    private static async Task<PooledDbContextFactory<FamilyDbContext>> NewDbAsync(
        Action<FamilyDbContext>? seed = null)
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<FamilyDbContext>().UseSqlite(conn).Options;
        var factory = new PooledDbContextFactory<FamilyDbContext>(options);
        using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            seed?.Invoke(db);
            await db.SaveChangesAsync();
        }
        return factory;
    }

    /// <summary>只替换 K 线来源的服务：其余逻辑（分组、前瞻收益、汇总）走真实实现</summary>
    private sealed class FakeKlineService : StockPortfolioService
    {
        private readonly Dictionary<string, List<string>> _klines;

        public FakeKlineService(PooledDbContextFactory<FamilyDbContext> factory, Dictionary<string, List<string>> klines)
            : base(factory, null!, NullLogger<StockPortfolioService>.Instance)
        {
            _klines = klines;
        }

        protected override Task<List<string>?> FetchKlineRawAsync(string code, int days, CancellationToken ct)
            => Task.FromResult(_klines.TryGetValue(code, out var rows) ? rows : null);
    }

    /// <summary>造一段连续自然日的 K 线（东财行格式：日期,开,收,高,低…，解析只取 [0] 与 [2]）</summary>
    private static List<string> MakeKline(DateTime start, int days, decimal startClose, decimal step)
    {
        var rows = new List<string>(days);
        var date = start;
        var close = startClose;
        for (var i = 0; i < days; i++)
        {
            var c = close.ToString("F2", CultureInfo.InvariantCulture);
            rows.Add($"{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)},{c},{c},{c},{c}");
            date = date.AddDays(1);
            close += step;
        }
        return rows;
    }

    private static StockAiRecommendation Row(
        string batch, DateTime at, string direction, string code, string name, int rank, int score, string action = "")
        => new()
        {
            BatchId = batch,
            GeneratedAt = at,
            Direction = direction,
            ProviderId = "openai",
            Model = "gpt-4o",
            Code = code,
            Name = name,
            Rank = rank,
            Score = score,
            Action = action,
            Reason = "测试样本",
            CreatedAt = DateTime.UtcNow
        };

    // ---------------------------------------------------------------- 落库行构造

    [Fact]
    public void BuildRows_MapsFieldsAndRank()
    {
        var response = new StockRecommendationResponse
        {
            Direction = "sell",
            Strategy = "value",
            Industry = "银行",
            Horizon = "short",
            Recommendations =
            [
                new StockRecommendation { Code = "600036", Name = "招商银行", Score = 91, Action = "卖出", Reason = "估值过高" },
                new StockRecommendation { Code = "000001", Name = "平安银行", Score = 77, Action = "关注", Reason = "量能萎缩" }
            ]
        };
        var at = new DateTime(2026, 12, 9, 10, 30, 0);

        var rows = StockAdvisorService.BuildAiRecommendationRows(response, "openai", "gpt-4o", "batch001", at);

        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("batch001", r.BatchId));
        Assert.All(rows, r => Assert.Equal("sell", r.Direction));
        Assert.All(rows, r => Assert.Equal(at, r.GeneratedAt));
        Assert.All(rows, r => Assert.Equal("value", r.Strategy));
        Assert.All(rows, r => Assert.Equal("银行", r.Industry));
        Assert.All(rows, r => Assert.Equal("short", r.Horizon));
        Assert.Equal(1, rows[0].Rank);
        Assert.Equal(2, rows[1].Rank);
        Assert.Equal(91, rows[0].Score);
        Assert.Equal("估值过高", rows[0].Reason);
        Assert.Equal("600036", rows[0].Code);
    }

    [Fact]
    public void BuildRows_UnknownDirectionFallsBackToBuy()
    {
        // 脏数据兜底：方向为空或未知值时统一记 buy，避免汇总里冒出第三种方向
        var response = new StockRecommendationResponse
        {
            Direction = "",
            Recommendations = [new StockRecommendation { Code = "600519", Name = "贵州茅台" }]
        };

        var rows = StockAdvisorService.BuildAiRecommendationRows(response, "p", "m", "b", DateTime.Now);

        Assert.Single(rows);
        Assert.Equal("buy", rows[0].Direction);
    }

    [Fact]
    public void BuildRows_EmptyRecommendations_ProducesNoRows()
    {
        // 解析失败（模型输出不可解析）时不能写空批次，否则批次命中率的分母会虚高
        var rows = StockAdvisorService.BuildAiRecommendationRows(
            new StockRecommendationResponse(), "p", "m", "b", DateTime.Now);

        Assert.Empty(rows);
    }

    // ---------------------------------------------------------------- 方向命中

    [Theory]
    [InlineData("buy", 3.2, true)]
    [InlineData("buy", -3.2, false)]
    [InlineData("sell", -3.2, true)]
    [InlineData("sell", 3.2, false)]
    public void IsDirectionHit_ByDirection(string direction, decimal forward, bool expected)
    {
        Assert.Equal(expected, StockPortfolioService.IsDirectionHit(direction, forward));
    }

    [Theory]
    [InlineData("buy")]
    [InlineData("sell")]
    public void IsDirectionHit_FlatIsNotAHit(string direction)
    {
        // 持平既不涨也不跌，不能算猜对
        Assert.False(StockPortfolioService.IsDirectionHit(direction, 0m));
    }

    [Fact]
    public void IsDirectionHit_NoSampleIsNullNotNullFalse()
    {
        // 没有样本必须是 null（待验证）；若退化成 false，会把未走满 20 日的样本算成「猜错」
        Assert.Null(StockPortfolioService.IsDirectionHit("buy", null));
    }

    // ---------------------------------------------------------------- 复盘汇总

    [Fact]
    public async Task AiReview_BuyRiseAndSellFall_BothHit()
    {
        var signal = DateTime.Today.AddDays(-30);
        var factory = await NewDbAsync(db => db.StockAiRecommendations.AddRange(
            Row("b-buy", signal, "buy", "600036", "招商银行", 1, 92),
            Row("b-sell", signal, "sell", "000001", "平安银行", 1, 88)));

        // 一涨一跌：buy 推的涨 = 命中，sell 推的跌 = 命中
        var svc = new FakeKlineService(factory, new Dictionary<string, List<string>>
        {
            ["600036"] = MakeKline(signal, 40, 40m, 0.20m),
            ["000001"] = MakeKline(signal, 40, 12m, -0.05m)
        });

        var result = await svc.GetAiReviewAsync(90);

        Assert.Equal(2, result.Items.Count);
        Assert.All(result.Items, i => Assert.Equal(true, i.Hit20));
        Assert.Equal(2, result.Summary.Count);

        var buy = result.Summary.Single(s => s.Direction == "buy");
        Assert.Equal(1, buy.Batches);
        Assert.Equal(1, buy.Items);
        Assert.Equal(1, buy.Measured20);
        Assert.Equal(1m, buy.HitRate20);
        Assert.True(buy.AvgForward20Pct > 0);

        var sell = result.Summary.Single(s => s.Direction == "sell");
        Assert.Equal(1, sell.Measured20);
        Assert.Equal(1m, sell.HitRate20);
        Assert.True(sell.AvgForward20Pct < 0);
    }

    [Fact]
    public async Task AiReview_ReversedDirection_CountsAsMiss()
    {
        var signal = DateTime.Today.AddDays(-30);
        var factory = await NewDbAsync(db => db.StockAiRecommendations.AddRange(
            Row("b1", signal, "buy", "600036", "招商银行", 1, 92)));

        // buy 推完之后跌了 → 命中率 0，但这是「有样本的 0%」，与「没有样本」不同
        var svc = new FakeKlineService(factory, new Dictionary<string, List<string>>
        {
            ["600036"] = MakeKline(signal, 40, 40m, -0.20m)
        });

        var result = await svc.GetAiReviewAsync(90);

        var buy = result.Summary.Single();
        Assert.Equal(1, buy.Measured20);
        Assert.Equal(0m, buy.HitRate20);
        Assert.Equal(false, result.Items[0].Hit20);
    }

    [Fact]
    public async Task AiReview_NoTwentyDaySample_HitRateIsNull()
    {
        // 今天刚推的票：还没走满 20 个交易日，命中率必须是 null（页面显示「—」），不能是 0
        var today = DateTime.Today;
        var factory = await NewDbAsync(db => db.StockAiRecommendations.AddRange(
            Row("b1", today, "buy", "600036", "招商银行", 1, 92)));

        var svc = new FakeKlineService(factory, new Dictionary<string, List<string>>
        {
            ["600036"] = MakeKline(today, 3, 40m, 0.10m)
        });

        var result = await svc.GetAiReviewAsync(90);

        var buy = result.Summary.Single();
        Assert.Equal(1, buy.Items);
        Assert.Equal(0, buy.Measured20);
        Assert.Null(buy.HitRate20);
        Assert.Null(result.Items[0].Hit20);
        Assert.Contains(result.Notes, n => n.Contains("还看不出来"));
    }

    [Fact]
    public async Task AiReview_NoRecords_ReturnsEmptyWithHint()
    {
        var factory = await NewDbAsync();
        var svc = new FakeKlineService(factory, new Dictionary<string, List<string>>());

        var result = await svc.GetAiReviewAsync(90);

        Assert.Empty(result.Items);
        Assert.Empty(result.Summary);
        Assert.Contains(result.Notes, n => n.Contains("还没有 AI 建议记录"));
    }

    [Fact]
    public async Task AiReview_GroupsBatchesSeparately()
    {
        // 同一天跑了两批不同条件：批次表要有两行，方向汇总要合并
        var signal = DateTime.Today.AddDays(-30);
        var factory = await NewDbAsync(db => db.StockAiRecommendations.AddRange(
            Row("batch-a", signal, "buy", "600036", "招商银行", 1, 92),
            Row("batch-a", signal, "buy", "600519", "贵州茅台", 2, 80),
            Row("batch-b", signal, "buy", "000858", "五粮液", 1, 75)));

        var svc = new FakeKlineService(factory, new Dictionary<string, List<string>>
        {
            ["600036"] = MakeKline(signal, 40, 40m, 0.20m),
            ["600519"] = MakeKline(signal, 40, 1600m, 8m),
            ["000858"] = MakeKline(signal, 40, 150m, -0.5m)
        });

        var result = await svc.GetAiReviewAsync(90);

        Assert.Equal(2, result.Batches.Count);
        Assert.Equal(3, result.Items.Count);

        var summary = result.Summary.Single();
        Assert.Equal(2, summary.Batches);
        Assert.Equal(3, summary.Items);
        Assert.Equal(3, summary.Measured20);
        // 两条涨、一条跌 → 2/3
        Assert.Equal(2m / 3m, summary.HitRate20);
    }

    [Fact]
    public async Task AiReview_MissingKline_IsCountedAsUnmeasuredNotZero()
    {
        // 行情缺失（K 线取不到）不能让平均涨跌变成 0.00%，只能是「无样本」
        var signal = DateTime.Today.AddDays(-30);
        var factory = await NewDbAsync(db => db.StockAiRecommendations.AddRange(
            Row("b1", signal, "buy", "600036", "招商银行", 1, 92)));

        var svc = new FakeKlineService(factory, new Dictionary<string, List<string>>());

        var result = await svc.GetAiReviewAsync(90);

        var buy = result.Summary.Single();
        Assert.Equal(0, buy.Measured5);
        Assert.Equal(0, buy.Measured20);
        Assert.Null(buy.HitRate20);
    }
}
