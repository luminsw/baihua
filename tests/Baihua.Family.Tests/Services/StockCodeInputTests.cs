using Baihua.Contracts.Stock;
using Xunit;

namespace Baihua.Family.Tests.Services;

/// <summary>
/// 代码清单解析：MCP（valuation / trade_plan）与 Controller 共用同一份切分规则。
/// 回归点：中文逗号此前只在部分入口被识别，传「600519，000858」时另一部分入口
/// 会把整串当一个代码去查，静默拿回空结果而不是报错。
/// </summary>
public class StockCodeInputTests
{
    [Fact]
    public void Parse_SplitsOnEnglishComma()
        => Assert.Equal(new[] { "600519", "000858" }, StockCodeInput.Parse("600519,000858"));

    [Fact]
    public void Parse_SplitsOnChineseComma()
        => Assert.Equal(new[] { "600519", "000858" }, StockCodeInput.Parse("600519，000858"));

    [Fact]
    public void Parse_MixesSeparatorsAndTrims()
        => Assert.Equal(new[] { "510300", "159915", "159928" },
            StockCodeInput.Parse(" 510300 ， 159915;159928 "));

    [Fact]
    public void Parse_DeduplicatesKeepingOrder()
        => Assert.Equal(new[] { "600519", "000858" }, StockCodeInput.Parse("600519,000858,600519"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(",，; ")]
    public void Parse_EmptyInput_ReturnsEmpty(string? codes)
        => Assert.Empty(StockCodeInput.Parse(codes));
}
