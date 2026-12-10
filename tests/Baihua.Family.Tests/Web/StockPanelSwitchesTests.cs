extern alias webui;

using Xunit;

using Panel = webui::Baihua.Web.Components.Stock.StockPanel;
using PanelKeys = webui::Baihua.Web.Components.Stock.StockPanelKeys;
using PanelSwitches = webui::Baihua.Web.Components.Stock.StockPanelSwitches;

namespace Baihua.Family.Tests.Web;

/// <summary>
/// 面板开关集合与深链 key 对照表的纯单元测试（不渲染、不起服务，毫秒级）。
///
/// 在把这些搬进 `StockPanelSwitches` 之前，「key 是否漏了一个」「Toggle 是不是翻错了开关」
/// 只能靠渲染整页 + 27 条深链用例去间接推；现在这两张表都是数据，可以直接遍历断言。
/// 这类表最容易出的错只有三种：漏一行、复制粘贴写成同一个 key、Toggle 里少写/写重一个面板——
/// 下面几条用例就是针对这三种。
/// </summary>
public class StockPanelSwitchesTests
{
    /// <summary>枚举里的每个面板都必须有 key，且 key 唯一（复制粘贴写成两个 cash 就会在这里挂）。</summary>
    [Fact]
    public void 每个面板都有唯一的深链key()
    {
        var panels = Enum.GetValues<Panel>();

        // 枚举成员一个都不能漏：漏了的面板就打不开深链
        Assert.Equal(panels.Length, PanelKeys.All.Count);
        Assert.Equal(panels.OrderBy(x => x), PanelKeys.All.Select(x => x.Panel).OrderBy(x => x));

        // key 不能重复（否则 Parse 永远只命中前面那个）
        var keys = PanelKeys.All.Select(x => x.Key).ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // 反向也要能取到（拼可分享链接用）
        foreach (var panel in panels)
        {
            var key = PanelKeys.Of(panel);
            Assert.False(string.IsNullOrWhiteSpace(key));
            Assert.Equal(panel, PanelKeys.Parse(key));
        }
    }

    /// <summary>深链 key 大小写不敏感、允许前后空白——浏览器地址栏手打时很常见。</summary>
    [Theory]
    [InlineData("perf", Panel.Perf)]
    [InlineData("PERF", Panel.Perf)]
    [InlineData("  cash  ", Panel.Cash)]
    [InlineData("TradeImport", Panel.TradeImport)]
    [InlineData("tradeimport", Panel.TradeImport)]
    [InlineData("trades", Panel.TradeList)]
    [InlineData("holding", Panel.HoldingForm)]
    public void 深链key解析容错(string key, Panel expected)
        => Assert.Equal(expected, PanelKeys.Parse(key));

    /// <summary>未知 key / 空值返回 null，由调用方静默忽略（旧链接、拼音错字不该让整页报错）。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("maichu")]
    [InlineData("perf,cash")]   // 整个字符串当 key 传进来（拆分是调用方的事）
    public void 未知key解析为空(string? key)
        => Assert.Null(PanelKeys.Parse(key));

    /// <summary>
    /// Toggle 一次只翻一个开关，且返回翻完之后的状态（页面靠它决定要不要补数据请求）。
    /// 逐个面板遍历：翻它 → 只有它为 true；再翻 → 全部回到 false。
    /// 这条能抓住「case 写重了」「赋值写成 = true 而不是取反」这类手滑。
    /// </summary>
    [Fact]
    public void Toggle只翻自己并返回翻完后的状态()
    {
        var switches = new PanelSwitches();

        foreach (var panel in Enum.GetValues<Panel>())
        {
            Assert.True(switches.Toggle(panel));      // 展开
            Assert.True(Read(switches, panel));
            foreach (var other in Enum.GetValues<Panel>())
            {
                if (other != panel) Assert.False(Read(switches, other));
            }

            Assert.False(switches.Toggle(panel));     // 收起
            foreach (var other in Enum.GetValues<Panel>())
            {
                Assert.False(Read(switches, other));
            }
        }
    }

    /// <summary>读某个面板的开关值。故意用反射而不是再写一遍 17 臂 switch——否则测的就是两份同样的手滑。</summary>
    private static bool Read(PanelSwitches switches, Panel panel)
    {
        var prop = typeof(PanelSwitches).GetProperty(panel.ToString());
        Assert.NotNull(prop);
        return (bool)(prop!.GetValue(switches) ?? false);
    }
}
