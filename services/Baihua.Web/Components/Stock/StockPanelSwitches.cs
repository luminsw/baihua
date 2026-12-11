namespace Baihua.Web.Components.Stock;

/// <summary>
/// 股票页的 18 个面板（17 个门控面板 + 录入/编辑表单）。
/// 枚举的存在只为了一件事：把「面板」变成一个**可以整体传递、可以遍历、可以写测试的值**——
/// 之前它们只是页面上的 17 个私有 bool 字符串拼 key，深链解析靠一段 17 臂 switch，
/// 想断言「每个 key 都对应一个面板、每个面板都有 key」就只能靠渲染整页。
/// </summary>
public enum StockPanel
{
    /// <summary>录入 / 编辑持仓表单（不是门控面板，展开时要清字段，页面单独处理）</summary>
    HoldingForm,
    Import,
    TradeImport,
    Cash,
    Capital,
    Nav,
    Perf,
    Review,
    AiReview,
    Tuning,
    Diag,
    Recon,
    TradeList,
    Pnl,
    Backup,
    Replay,
    Fees,
    /// <summary>估值分位（PE/PB/PS 5 年分位，自取数；不在原来那 17 个里）</summary>
    Valuation,

    /// <summary>配置比例（投资政策单：本金/期限/回撤 → 股债现金目标，自取数）</summary>
    Allocation,

    /// <summary>策略回测（历史日 K 重演规则，自取数）</summary>
    Backtest,

    /// <summary>影子模拟盘（虚拟组合，自取数）</summary>
    Shadow
}

/// <summary>
/// 面板开关集合：就是原来散在页面上的 17 个 <c>private bool _showXxx</c>（加上后补的估值分位共 18 个）。
/// 收进一个对象的好处不是省几个字段，而是它们从此有了「同一个东西」的身份：
/// <see cref="Toggle"/> 按枚举翻、<see cref="StockPanelKeys"/> 按 key 找，测试也能一次覆盖全部 17 个。
/// 注意这里**只管开关**，面板里的数据、忙态、表单字段仍归页面或组件各自所有。
/// </summary>
public sealed class StockPanelSwitches
{
    public bool HoldingForm { get; set; }
    public bool Import { get; set; }
    public bool TradeImport { get; set; }
    public bool Cash { get; set; }
    public bool Capital { get; set; }
    public bool Nav { get; set; }
    public bool Perf { get; set; }
    public bool Review { get; set; }
    public bool AiReview { get; set; }
    public bool Tuning { get; set; }
    public bool Diag { get; set; }
    public bool Recon { get; set; }
    public bool TradeList { get; set; }
    public bool Pnl { get; set; }
    public bool Backup { get; set; }
    public bool Replay { get; set; }
    public bool Fees { get; set; }

    /// <summary>估值分位面板（后补：原来 17 个 bool 里没有它）</summary>
    public bool Valuation { get; set; }

    /// <summary>配置比例面板（后补）</summary>
    public bool Allocation { get; set; }

    /// <summary>策略回测面板（后补）</summary>
    public bool Backtest { get; set; }

    /// <summary>影子模拟盘面板（后补）</summary>
    public bool Shadow { get; set; }

    /// <summary>
    /// 翻一下某个面板的开关，返回**翻完之后**是否展开（true = 现在开着）。
    /// 页面拿到这个返回值决定要不要补一次数据请求——收起来时不需要。
    /// </summary>
    public bool Toggle(StockPanel panel) => panel switch
    {
        StockPanel.HoldingForm => HoldingForm = !HoldingForm,
        StockPanel.Import => Import = !Import,
        StockPanel.TradeImport => TradeImport = !TradeImport,
        StockPanel.Cash => Cash = !Cash,
        StockPanel.Capital => Capital = !Capital,
        StockPanel.Nav => Nav = !Nav,
        StockPanel.Perf => Perf = !Perf,
        StockPanel.Review => Review = !Review,
        StockPanel.AiReview => AiReview = !AiReview,
        StockPanel.Tuning => Tuning = !Tuning,
        StockPanel.Diag => Diag = !Diag,
        StockPanel.Recon => Recon = !Recon,
        StockPanel.TradeList => TradeList = !TradeList,
        StockPanel.Pnl => Pnl = !Pnl,
        StockPanel.Backup => Backup = !Backup,
        StockPanel.Replay => Replay = !Replay,
        StockPanel.Fees => Fees = !Fees,
        StockPanel.Valuation => Valuation = !Valuation,
        StockPanel.Allocation => Allocation = !Allocation,
        StockPanel.Backtest => Backtest = !Backtest,
        StockPanel.Shadow => Shadow = !Shadow,
        // 新增枚举成员却忘了加一行时，宁可编译期报错也不要静默翻错开关
        _ => throw new ArgumentOutOfRangeException(nameof(panel), panel, "未知面板")
    };
}

/// <summary>
/// 深链 key（<c>/stock-advisor?open=cash,perf</c>）与面板的对照表。
///
/// 这些 key 是**对外契约**：已经出现在收藏夹、聊天记录、交接文档和 27 条深链测试里，
/// 改名等于让旧链接失效，所以集中在常量里、并按「键名 → 面板」单向解析。
/// 解析大小写不敏感（`?open=CASH` 也认），未知 key 返回 null 由调用方静默忽略——
/// 旧链接 / 手打错字不该让整页报错。
/// </summary>
public static class StockPanelKeys
{
    /// <summary>全部 key 与面板的对应关系（顺序即文档里的列举顺序）</summary>
    public static readonly IReadOnlyList<(StockPanel Panel, string Key)> All = new[]
    {
        (StockPanel.HoldingForm, "holding"),
        (StockPanel.Import, "import"),
        (StockPanel.TradeImport, "tradeimport"),
        (StockPanel.Cash, "cash"),
        (StockPanel.Capital, "capital"),
        (StockPanel.Nav, "nav"),
        (StockPanel.Perf, "perf"),
        (StockPanel.Review, "review"),
        (StockPanel.AiReview, "aireview"),
        (StockPanel.Tuning, "tuning"),
        (StockPanel.Diag, "diag"),
        (StockPanel.Recon, "recon"),
        (StockPanel.TradeList, "trades"),
        (StockPanel.Pnl, "pnl"),
        (StockPanel.Backup, "backup"),
        (StockPanel.Replay, "replay"),
        (StockPanel.Fees, "fees"),
        (StockPanel.Valuation, "valuation"),
        (StockPanel.Allocation, "allocation"),
        (StockPanel.Backtest, "backtest"),
        (StockPanel.Shadow, "shadow")
    };

    /// <summary>深链 key → 面板。大小写不敏感、自动去空白；未知或空返回 null。</summary>
    public static StockPanel? Parse(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var k = key.Trim();
        foreach (var (panel, name) in All)
        {
            if (string.Equals(name, k, StringComparison.OrdinalIgnoreCase)) return panel;
        }
        return null;
    }

    /// <summary>面板 → 深链 key（拼可分享链接时用）。枚举值必然在表里，取不到就是有人漏加了一行。</summary>
    public static string Of(StockPanel panel) => All.First(x => x.Panel == panel).Key;
}
