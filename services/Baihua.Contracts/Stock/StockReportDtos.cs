namespace Baihua.Contracts.Stock;

/// <summary>
/// 行情与持仓分析报告的保存请求（AI 分析完调用 MCP 写入）。
/// 正文是原样全文，服务端不做转义、不做截断、不生成摘要——写什么由调用方决定。
/// </summary>
public class StockReportSaveRequest
{
    /// <summary>标题（必填，最长 200）</summary>
    public string Title { get; set; } = "";

    /// <summary>md / html（大小写不敏感，落库归一为小写）</summary>
    public string Format { get; set; } = "md";

    /// <summary>正文全文（必填，最长 500000 字符）</summary>
    public string Content { get; set; } = "";

    /// <summary>一句话摘要 / TL;DR，便于列举时快速判断要不要细读</summary>
    public string? Summary { get; set; }

    /// <summary>产出者标识（模型名 / agent 名 / 人名）</summary>
    public string? Author { get; set; }

    /// <summary>关联标的，逗号分隔的 6 位代码（可含中文逗号，服务端归一）</summary>
    public string? Codes { get; set; }

    /// <summary>报告所依据行情的时点（盘中时刻或收盘日）</summary>
    public DateTime? AsOf { get; set; }

    /// <summary>逗号分隔标签（如 持仓体检 / 每日简报）</summary>
    public string? Tags { get; set; }

    /// <summary>生成时调用过的 MCP 工具名（逗号分隔）：让后来的 AI 知道结论的证据来源</summary>
    public string? SourceTools { get; set; }
}

/// <summary>列举用的精简元数据；不含正文，避免一次把 N 篇全文喂给模型</summary>
public class StockReportListItemDto
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Format { get; set; } = "md";
    public string Summary { get; set; } = "";
    public string Author { get; set; } = "";
    public string Codes { get; set; } = "";
    public DateTime? AsOf { get; set; }
    public string Tags { get; set; } = "";
    public string SourceTools { get; set; } = "";

    /// <summary>正文字符数（服务端计算），列举时不读全文也能看出体量</summary>
    public int ContentLength { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>单篇报告（按 id 读取时含全文）</summary>
public class StockReportDto : StockReportListItemDto
{
    public string Content { get; set; } = "";
}

public class StockReportListDto
{
    public List<StockReportListItemDto> Items { get; set; } = new();

    /// <summary>过滤后的总条数（不是全库条数）</summary>
    public int Total { get; set; }

    public int Returned { get; set; }

    public bool Truncated { get; set; }
}

/// <summary>保存结果；校验不通过时带原因、不抛异常、不落库</summary>
public class StockReportResult
{
    public bool Ok { get; set; }

    public string? Error { get; set; }

    /// <summary>成功时回带 id 的精简元数据</summary>
    public StockReportListItemDto? Report { get; set; }
}
