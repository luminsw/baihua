using Baihua.Contracts.Stock;
using Baihua.Modules.Family.Services;
using Baihua.Modules.Family.Services.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>股票账本 P1 的纯函数单测：粘贴解析 / 规则结论 / 费用估算。</summary>
public class StockLedgerTests
{
    private const string Header = "明细\t证券代码\t证券名称\t股票余额\t可用余额\t冻结数量\t成本价\t市价";

    private static string Row(string code, string name, string shares, string cost, string market)
        => $"明细\t{code}\t{name}\t{shares}\t{shares}\t0\t{cost}\t{market}";

    [Fact]
    public void Parse_TabSeparated_ReadsAllColumns()
    {
        var (rows, errors) = StockImportParser.Parse(Header + "\n" + Row("600036", "招商银行", "1,000", "42.30", "45.10"));

        var row = Assert.Single(rows);
        Assert.Equal("600036", row.Code);
        Assert.Equal("招商银行", row.Name);
        Assert.Equal(1000m, row.Shares);
        Assert.Equal(42.30m, row.CostPrice);
        Assert.Equal(45.10m, row.MarketPrice);
        Assert.Empty(errors);
    }

    [Fact]
    public void Parse_MultiSpaceAndFullWidthMinus_StillParses()
    {
        var text = "证券代码  证券名称  股票余额  可用余额  冻结数量  成本价  市价\n" +
                   "000858  五粮液  500  500  0  120.00  －3.20";
        var (rows, errors) = StockImportParser.Parse(text);

        var row = Assert.Single(rows);
        Assert.Equal("000858", row.Code);
        Assert.Equal(500m, row.Shares);
        Assert.Equal(-3.20m, row.MarketPrice);
        Assert.Empty(errors);
    }

    [Fact]
    public void Parse_SkipsHeaderAndMenu_ReportsBadLineWithNumber()
    {
        var text = "资金股票\n" + Header + "\nabc\tfoo\n" + Row("600036", "招商银行", "100", "42.30", "45.10");
        var (rows, errors) = StockImportParser.Parse(text);

        Assert.Equal("600036", Assert.Single(rows).Code);
        Assert.Contains("第 3 行", Assert.Single(errors));
    }

    [Fact]
    public void Parse_DuplicateCode_KeepsLastRow()
    {
        var text = Row("600036", "招商银行", "100", "42.30", "45.10") + "\n" +
                   Row("600036", "招商银行", "200", "43.00", "45.10");
        var (rows, errors) = StockImportParser.Parse(text);

        var row = Assert.Single(rows);
        Assert.Equal(200m, row.Shares);
        Assert.Equal(43.00m, row.CostPrice);
        Assert.Contains("重复", Assert.Single(errors));
    }

    [Fact]
    public void Parse_ZeroSharesOrCost_IsSkippedWithLineNumbers()
    {
        var text = Row("600036", "招商银行", "0", "42.30", "45.10") + "\n" +
                   Row("000858", "五粮液", "100", "0", "120.00");
        var (rows, errors) = StockImportParser.Parse(text);

        Assert.Empty(rows);
        Assert.Equal(2, errors.Count);
        Assert.Contains("第 1 行", errors[0]);
        Assert.Contains("第 2 行", errors[1]);
    }

    private static StockHoldingDto MakeRow(decimal cost, decimal price, decimal weight, bool hasQuote = true, decimal marketValue = 10000m)
        => new()
        {
            Code = "600036",
            Name = "招商银行",
            CostPrice = cost,
            Price = price,
            Weight = weight,
            HasQuote = hasQuote,
            MarketValue = marketValue
        };

    [Fact]
    public void Rule_StopLoss_Below85Percent_TriggersReview()
    {
        var row = MakeRow(100m, 84m, 0.2m, marketValue: 8400m);

        StockPortfolioService.ApplyRules(row, 3, false);

        Assert.Equal("review", row.Action);
        Assert.Contains(row.Alerts, a => a.Contains("止损线"));
    }

    [Fact]
    public void Rule_Concentration_Above40Percent_TriggersReduce()
    {
        var row = MakeRow(100m, 100m, 0.45m, marketValue: 45000m);

        StockPortfolioService.ApplyRules(row, 3, false);

        Assert.Equal("reduce", row.Action);
    }

    [Fact]
    public void Rule_Concentration_SingleHolding_DoesNotTriggerReduce()
    {
        // 只有 1 只持仓时权重必然 100%，这不是超配，不应提示「减回 1/3」
        var row = MakeRow(100m, 100m, 1.0m, marketValue: 50000m);

        StockPortfolioService.ApplyRules(row, 1, false);

        Assert.Equal("hold", row.Action);
        Assert.DoesNotContain(row.Alerts, a => a.Contains("超过 40%"));
    }

    [Fact]
    public void Rule_Concentration_TwoHoldings_DoesNotTriggerReduce()
    {
        var row = MakeRow(100m, 100m, 0.55m, marketValue: 27500m);

        StockPortfolioService.ApplyRules(row, 2, false);

        Assert.Equal("hold", row.Action);
    }

    [Fact]
    public void Rule_Concentration_WithCashRecorded_SingleHoldingStillJudged()
    {
        // 录了现金 → 权重已按总资产算，1 只也该判 40%（5 万本金里 1 只占 45% 就是超配）
        var row = MakeRow(100m, 100m, 0.45m, marketValue: 45000m);

        StockPortfolioService.ApplyRules(row, 1, true);

        Assert.Equal("reduce", row.Action);
    }

    [Fact]
    public void Rule_SmallTicket_OnlyWarns_KeepsHold()
    {
        var row = MakeRow(100m, 100m, 0.1m, marketValue: 8000m);

        StockPortfolioService.ApplyRules(row, 3, false);

        Assert.Equal("hold", row.Action);
        Assert.Contains("最低佣金", Assert.Single(row.Alerts));
    }

    [Fact]
    public void Rule_MissingQuote_DoesNotTriggerStopLoss()
    {
        var row = MakeRow(100m, 0m, 0.1m, hasQuote: false);

        StockPortfolioService.ApplyRules(row, 3, false);

        Assert.Equal("hold", row.Action);
        Assert.Empty(row.Alerts);
    }

    [Fact]
    public void RecommendationCacheKey_DiffersByProviderAndModel()
    {
        var a = StockAdvisorService.BuildRecommendationCacheKey("value", null, null, "成长", false, "openai", "gpt-4o");
        var b = StockAdvisorService.BuildRecommendationCacheKey("value", null, null, "成长", false, "openai", "gpt-4o-mini");
        var c = StockAdvisorService.BuildRecommendationCacheKey("value", null, null, "成长", false, "volc", "gpt-4o");

        Assert.NotEqual(a, b);
        Assert.NotEqual(a, c);
        // 同条件同模型 → 同一 key（缓存应命中）
        var same = StockAdvisorService.BuildRecommendationCacheKey("value", null, null, "成长", false, "openai", "gpt-4o");
        Assert.Equal(a, same);
    }

    [Fact]
    public void Fee_Buy_MinimumCommissionAndTransferFee()
    {
        Assert.Equal(5.1m, StockPortfolioService.EstimateBuyFee(10000m));
        Assert.Equal(26m, StockPortfolioService.EstimateBuyFee(100000m));
    }

    [Fact]
    public void Fee_Sell_IncludesStampDuty()
    {
        // 佣金 25 + 过户 1 + 印花税 50
        Assert.Equal(76m, StockPortfolioService.EstimateSellFee(100000m));
    }
}
