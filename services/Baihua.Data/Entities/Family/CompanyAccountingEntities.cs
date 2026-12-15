namespace Baihua.Data.Entities;

/// <summary>
/// 公司记账账套（一人公司 / 个人独资 / 个体户）。
/// 与家庭记账的 JSON 文件完全独立；本期界面只用默认账套，数据模型带 BookId 为多账套预留隔离。
/// </summary>
public class CompanyBook
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>账套名</summary>
    public string Name { get; set; } = "我的公司";

    /// <summary>公司抬头</summary>
    public string CompanyName { get; set; } = "";

    /// <summary>纳税人识别号（选填）</summary>
    public string TaxNo { get; set; } = "";

    public string Note { get; set; } = "";

    public bool IsDefault { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 公司记账的税务参数：与账套 1:1，全部可在界面修改。
/// 政策有期限、地区有差异，所以税率 / 免征额 / 优惠一律是参数，不写死在计算里。
/// </summary>
public class CompanyTaxSetting
{
    /// <summary>主键 = 账套 Id</summary>
    public Guid BookId { get; set; }

    /// <summary>small_scale 小规模 / general 一般纳税人</summary>
    public string TaxpayerType { get; set; } = "small_scale";

    /// <summary>corporate 有限责任公司（企业所得税）/ operating 个人独资·个体户（经营所得）</summary>
    public string IncomeTaxKind { get; set; } = "corporate";

    /// <summary>audit 查账征收 / deemed 核定应税所得率征收</summary>
    public string IncomeTaxCollectionMode { get; set; } = "audit";

    /// <summary>核定应税所得率（小数：0.10 = 10%）</summary>
    public decimal DeemedProfitRate { get; set; } = 0.10m;

    /// <summary>小规模征收率（小数：0.01 = 1%）</summary>
    public decimal VatRate { get; set; } = 0.01m;

    /// <summary>小规模季度免征额（不含税销售额）</summary>
    public decimal VatQuarterExempt { get; set; } = 300000m;

    /// <summary>附加税合计税率（城建 + 教育 + 地方教育）</summary>
    public decimal SurtaxRate { get; set; } = 0.12m;

    /// <summary>六税两费减半</summary>
    public bool SurtaxHalved { get; set; } = true;

    /// <summary>小型微利企业所得税年应纳税所得额上限</summary>
    public decimal CorpSmallProfitThreshold { get; set; } = 3000000m;

    /// <summary>小型微利实际税负（减按 25% 计入 × 20%）</summary>
    public decimal CorpSmallProfitRate { get; set; } = 0.05m;

    /// <summary>企业所得税标准税率</summary>
    public decimal CorpStandardRate { get; set; } = 0.25m;

    /// <summary>经营所得投资者减除费用（元/月）</summary>
    public decimal OwnerDeductionMonthly { get; set; } = 5000m;

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 公司资金账户：对公银行 / 支付宝 / 微信 / 现金 / 个人垫付。
/// 余额不落库，由「期初余额 + 流水」实时算出。
/// </summary>
public class CompanyAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BookId { get; set; }

    public string Name { get; set; } = "";

    /// <summary>bank / alipay / wechat / cash / personal_advance</summary>
    public string Kind { get; set; } = "bank";

    public decimal OpeningBalance { get; set; }

    public int SortOrder { get; set; }

    public bool IsArchived { get; set; }

    public string Note { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 公司收支流水：现金口径（收付实现制），Amount 为实际收付的含税金额。
/// transfer 为账户间内部转账（如对公户报销个人垫付），不计入收支与分类统计。
/// </summary>
public class CompanyTransaction
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BookId { get; set; }

    /// <summary>income / expense / transfer</summary>
    public string Type { get; set; } = "expense";

    /// <summary>实际收付金额（含税），恒为正</summary>
    public decimal Amount { get; set; }

    /// <summary>记账日期（本地日期 00:00）</summary>
    public DateTime Date { get; set; }

    public string Category { get; set; } = "";

    public string? Counterparty { get; set; }

    /// <summary>资金账户（选填；为空表示未指定账户，计入收支但不计入账户余额）</summary>
    public Guid? AccountId { get; set; }

    /// <summary>转入账户（仅 transfer）</summary>
    public Guid? ToAccountId { get; set; }

    /// <summary>需开票（收入）/ 需收票（支出），用于待办提醒</summary>
    public bool RequiresInvoice { get; set; } = true;

    public string? Note { get; set; }

    /// <summary>银行流水 CSV 导入指纹（SHA-256，用于去重；手工记账为空）</summary>
    public string? ImportHash { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 公司记账自定义分类：预置分类在代码中固定提供，这里只存账套自定义追加的条目。
/// 流水本身仍按分类文字存储；删除自定义分类不影响历史流水。
/// </summary>
public class CompanyCategory
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BookId { get; set; }

    public string Name { get; set; } = "";

    /// <summary>income / expense</summary>
    public string Type { get; set; } = "expense";

    /// <summary>是否计入增值税销售额（未开票收入估算；仅收入分类有业务意义，支出分类恒为 true）</summary>
    public bool IsVatTaxable { get; set; } = true;

    public int SortOrder { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// 公司发票：销项 / 进项，专票 / 普票 / 其他凭证。
/// 作废 = Status void（保留记录、不参与统计）；红冲 = 负数金额的 valid 发票。
/// </summary>
public class CompanyInvoice
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BookId { get; set; }

    /// <summary>output 销项 / input 进项</summary>
    public string Direction { get; set; } = "output";

    /// <summary>special 专票（含数电专票）/ general 普票（含数电普票）/ other 其他凭证</summary>
    public string Kind { get; set; } = "general";

    public string Number { get; set; } = "";

    /// <summary>发票代码（数电票留空）</summary>
    public string? InvoiceCode { get; set; }

    public DateTime IssueDate { get; set; }

    public string CounterpartyName { get; set; } = "";

    public string? CounterpartyTaxNo { get; set; }

    public string? ItemName { get; set; }

    public decimal AmountExclTax { get; set; }

    /// <summary>税率（小数：0.01 = 1%）</summary>
    public decimal TaxRate { get; set; }

    public decimal TaxAmount { get; set; }

    public decimal TotalAmount { get; set; }

    /// <summary>进项可抵扣（仅一般纳税人增值税估算生效）</summary>
    public bool Deductible { get; set; }

    /// <summary>valid / void</summary>
    public string Status { get; set; } = "valid";

    /// <summary>关联流水（销项→income，进项→expense）</summary>
    public Guid? TransactionId { get; set; }

    public string? Note { get; set; }

    /// <summary>发票原件附件：原始文件名 / MIME / 字节数 / SHA-256（均未上传时为空）</summary>
    public string? AttachmentFileName { get; set; }
    public string? AttachmentContentType { get; set; }
    public long? AttachmentSizeBytes { get; set; }
    public string? AttachmentSha256 { get; set; }
    /// <summary>附件在 $BAIHUA_HOME/company-accounting/attachments/{bookId}/ 下的存储文件名（内部生成）</summary>
    public string? AttachmentStoredName { get; set; }
    public DateTime? AttachmentUploadedAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
