namespace Baihua.Contracts.CompanyAccounting;

/// <summary>流水类型（字符串常量，避免 JSON 出现数字枚举）</summary>
public static class CompanyTransactionTypes
{
    public const string Income = "income";
    public const string Expense = "expense";
    public const string Transfer = "transfer";
}

public static class CompanyAccountKinds
{
    public const string Bank = "bank";
    public const string Alipay = "alipay";
    public const string Wechat = "wechat";
    public const string Cash = "cash";
    public const string PersonalAdvance = "personal_advance";
}

public static class CompanyInvoiceDirections
{
    public const string Output = "output";
    public const string Input = "input";
}

public static class CompanyInvoiceKinds
{
    public const string Special = "special";
    public const string General = "general";
    public const string Other = "other";
}

public static class CompanyInvoiceStatuses
{
    public const string Valid = "valid";
    public const string Void = "void";
}

public static class CompanyTaxpayerTypes
{
    public const string SmallScale = "small_scale";
    public const string General = "general";
}

public static class CompanyIncomeTaxKinds
{
    public const string Corporate = "corporate";
    public const string Operating = "operating";
}

/// <summary>所得税征收方式：查账征收 / 核定应税所得率征收</summary>
public static class CompanyIncomeTaxCollectionModes
{
    public const string Audit = "audit";
    public const string Deemed = "deemed";
}

/// <summary>公司记账预置分类（服务端不锁死分类，仅在前端提供下拉）</summary>
public static class CompanyAccountingCategories
{
    public const string Transfer = "内部转账";

    public static readonly string[] Income =
        ["主营业务收入", "其他业务收入", "利息收入", "政府补贴", "营业外收入", "其他收入"];

    public static readonly string[] Expense =
    [
        "营业成本", "外包服务", "云服务与软件", "办公费", "差旅费", "市场推广", "房租物业",
        "水电网络", "工资社保", "银行手续费", "税费", "咨询服务", "业务招待", "其他支出"
    ];

    /// <summary>预置收入分类中默认不计入增值税销售额的项（利息、政府补贴、营业外收入通常非增值税应税收入）</summary>
    public static readonly string[] NonVatTaxableIncome = ["利息收入", "政府补贴", "营业外收入"];

    /// <summary>预置收入分类是否计入增值税销售额（未开票收入估算口径）</summary>
    public static bool IsPresetIncomeVatTaxable(string name)
        => !NonVatTaxableIncome.Contains(name);

    /// <summary>该分类默认是否需票（利息、手续费、税费、工资社保、内部转账不需要）。</summary>
    public static bool SuggestRequiresInvoice(string category)
        => category is not ("利息收入" or "银行手续费" or "税费" or "工资社保" or Transfer);
}

/// <summary>税务参数默认值（与 docs/COMPANY_ACCOUNTING.md 附录 C 一致）</summary>
public static class CompanyTaxDefaults
{
    public const string TaxpayerType = CompanyTaxpayerTypes.SmallScale;
    public const string IncomeTaxKind = CompanyIncomeTaxKinds.Corporate;
    public const string IncomeTaxCollectionMode = CompanyIncomeTaxCollectionModes.Audit;
    public const decimal DeemedProfitRate = 0.10m;
    public const decimal VatRate = 0.01m;
    public const decimal VatQuarterExempt = 300000m;
    public const decimal SurtaxRate = 0.12m;
    public const bool SurtaxHalved = true;
    public const decimal CorpSmallProfitThreshold = 3000000m;
    public const decimal CorpSmallProfitRate = 0.05m;
    public const decimal CorpStandardRate = 0.25m;
    public const decimal OwnerDeductionMonthly = 5000m;
}

// ---------------- 账套与税务参数 ----------------

public class CompanyBookDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string CompanyName { get; set; } = "";
    public string TaxNo { get; set; } = "";
    public string Note { get; set; } = "";
    public bool IsDefault { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class CompanyBookUpdateRequest
{
    public string Name { get; set; } = "";
    public string CompanyName { get; set; } = "";
    public string? TaxNo { get; set; }
    public string? Note { get; set; }
}

/// <summary>新建账套（创建后不自动切换为默认）</summary>
public class CompanyBookCreateRequest
{
    public string Name { get; set; } = "";
    public string? CompanyName { get; set; }
    public string? TaxNo { get; set; }
    public string? Note { get; set; }
}

public class CompanyTaxSettingDto
{
    public string TaxpayerType { get; set; } = CompanyTaxDefaults.TaxpayerType;
    public string IncomeTaxKind { get; set; } = CompanyTaxDefaults.IncomeTaxKind;
    /// <summary>所得税征收方式：audit 查账征收 / deemed 核定应税所得率征收</summary>
    public string IncomeTaxCollectionMode { get; set; } = CompanyTaxDefaults.IncomeTaxCollectionMode;
    /// <summary>核定应税所得率（小数：0.10 = 10%）</summary>
    public decimal DeemedProfitRate { get; set; } = CompanyTaxDefaults.DeemedProfitRate;
    public decimal VatRate { get; set; } = CompanyTaxDefaults.VatRate;
    public decimal VatQuarterExempt { get; set; } = CompanyTaxDefaults.VatQuarterExempt;
    public decimal SurtaxRate { get; set; } = CompanyTaxDefaults.SurtaxRate;
    public bool SurtaxHalved { get; set; } = CompanyTaxDefaults.SurtaxHalved;
    public decimal CorpSmallProfitThreshold { get; set; } = CompanyTaxDefaults.CorpSmallProfitThreshold;
    public decimal CorpSmallProfitRate { get; set; } = CompanyTaxDefaults.CorpSmallProfitRate;
    public decimal CorpStandardRate { get; set; } = CompanyTaxDefaults.CorpStandardRate;
    public decimal OwnerDeductionMonthly { get; set; } = CompanyTaxDefaults.OwnerDeductionMonthly;
    public DateTime UpdatedAt { get; set; }
}

public class CompanyTaxSettingUpdateRequest
{
    public string TaxpayerType { get; set; } = CompanyTaxDefaults.TaxpayerType;
    public string IncomeTaxKind { get; set; } = CompanyTaxDefaults.IncomeTaxKind;
    public string IncomeTaxCollectionMode { get; set; } = CompanyTaxDefaults.IncomeTaxCollectionMode;
    public decimal DeemedProfitRate { get; set; } = CompanyTaxDefaults.DeemedProfitRate;
    public decimal VatRate { get; set; } = CompanyTaxDefaults.VatRate;
    public decimal VatQuarterExempt { get; set; } = CompanyTaxDefaults.VatQuarterExempt;
    public decimal SurtaxRate { get; set; } = CompanyTaxDefaults.SurtaxRate;
    public bool SurtaxHalved { get; set; } = CompanyTaxDefaults.SurtaxHalved;
    public decimal CorpSmallProfitThreshold { get; set; } = CompanyTaxDefaults.CorpSmallProfitThreshold;
    public decimal CorpSmallProfitRate { get; set; } = CompanyTaxDefaults.CorpSmallProfitRate;
    public decimal CorpStandardRate { get; set; } = CompanyTaxDefaults.CorpStandardRate;
    public decimal OwnerDeductionMonthly { get; set; } = CompanyTaxDefaults.OwnerDeductionMonthly;
}

/// <summary>GET /book 的返回：账套资料 + 税务参数</summary>
public class CompanyBookResponse
{
    public CompanyBookDto Book { get; set; } = new();
    public CompanyTaxSettingDto TaxSettings { get; set; } = new();
}

// ---------------- 资金账户 ----------------

public class CompanyAccountDto
{
    public Guid Id { get; set; }
    public Guid BookId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = CompanyAccountKinds.Bank;
    public decimal OpeningBalance { get; set; }
    /// <summary>期初余额 + 收入 − 支出 + 转入 − 转出</summary>
    public decimal Balance { get; set; }
    public int SortOrder { get; set; }
    public bool IsArchived { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class CompanyAccountRequest
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = CompanyAccountKinds.Bank;
    public decimal OpeningBalance { get; set; }
    public int? SortOrder { get; set; }
    public bool IsArchived { get; set; }
    public string? Note { get; set; }
}

// ---------------- 收支流水 ----------------

public class CompanyTransactionDto
{
    public Guid Id { get; set; }
    public Guid BookId { get; set; }
    public string Type { get; set; } = CompanyTransactionTypes.Expense;
    public decimal Amount { get; set; }
    public DateTime Date { get; set; }
    public string Category { get; set; } = "";
    public string? Counterparty { get; set; }
    public Guid? AccountId { get; set; }
    public Guid? ToAccountId { get; set; }
    public string? AccountName { get; set; }
    public string? ToAccountName { get; set; }
    public bool RequiresInvoice { get; set; }
    /// <summary>是否已有有效的关联发票（销项对收入、进项对支出）</summary>
    public bool HasLinkedInvoice { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class CompanyTransactionRequest
{
    public string Type { get; set; } = CompanyTransactionTypes.Expense;
    public decimal Amount { get; set; }
    public DateTime? Date { get; set; }
    public string Category { get; set; } = "";
    public string? Counterparty { get; set; }
    public Guid? AccountId { get; set; }
    public Guid? ToAccountId { get; set; }
    public bool RequiresInvoice { get; set; } = true;
    public string? Note { get; set; }
}

// ---------------- 汇总 ----------------

public class CompanyCategoryStat
{
    public string Category { get; set; } = "";
    public decimal Amount { get; set; }
    public int Count { get; set; }
}

public class CompanyMonthlyPoint
{
    public int Month { get; set; }
    public decimal Income { get; set; }
    public decimal Expense { get; set; }
    public decimal Balance { get; set; }
}

public class CompanyPendingInvoiceSummary
{
    public int UninvoicedIncomeCount { get; set; }
    public decimal UninvoicedIncomeAmount { get; set; }
    public int MissingExpenseInvoiceCount { get; set; }
    public decimal MissingExpenseInvoiceAmount { get; set; }
}

public class CompanySummaryDto
{
    public int Year { get; set; }
    /// <summary>按月份查询时非空</summary>
    public int? Month { get; set; }
    /// <summary>按季度查询时非空</summary>
    public int? Quarter { get; set; }

    public decimal PeriodIncome { get; set; }
    public decimal PeriodExpense { get; set; }
    public decimal PeriodBalance { get; set; }

    public decimal YtdIncome { get; set; }
    public decimal YtdExpense { get; set; }
    public decimal YtdBalance { get; set; }

    public List<CompanyCategoryStat> ExpenseCategoryStats { get; set; } = new();
    public List<CompanyCategoryStat> IncomeCategoryStats { get; set; } = new();
    public List<CompanyAccountDto> AccountBalances { get; set; } = new();
    public CompanyPendingInvoiceSummary PendingInvoices { get; set; } = new();
    /// <summary>当年 1-12 月趋势（无数据的月份为 0）</summary>
    public List<CompanyMonthlyPoint> MonthlyTrend { get; set; } = new();
}

// ---------------- 发票 ----------------

public class CompanyInvoiceDto
{
    public Guid Id { get; set; }
    public Guid BookId { get; set; }
    public string Direction { get; set; } = CompanyInvoiceDirections.Output;
    public string Kind { get; set; } = CompanyInvoiceKinds.General;
    public string Number { get; set; } = "";
    public string? InvoiceCode { get; set; }
    public DateTime IssueDate { get; set; }
    public string CounterpartyName { get; set; } = "";
    public string? CounterpartyTaxNo { get; set; }
    public string? ItemName { get; set; }
    public decimal AmountExclTax { get; set; }
    public decimal TaxRate { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal TotalAmount { get; set; }
    public bool Deductible { get; set; }
    public string Status { get; set; } = CompanyInvoiceStatuses.Valid;
    public Guid? TransactionId { get; set; }
    /// <summary>关联流水的展示信息（日期 · 分类 · 对方），无关联为空</summary>
    public string? TransactionInfo { get; set; }
    public string? Note { get; set; }
    /// <summary>发票原件（电子发票文件）元信息；未上传附件时均为空</summary>
    public string? AttachmentFileName { get; set; }
    public string? AttachmentContentType { get; set; }
    public long? AttachmentSizeBytes { get; set; }
    public string? AttachmentSha256 { get; set; }
    public DateTime? AttachmentUploadedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// 发票新增/修改请求。
/// 三个金额（不含税 / 税额 / 价税合计）至少填一个：填一个按税率补齐其余，填两个推第三个，
/// 填三个则校验 |不含税 + 税额 − 价税合计| ≤ 0.01。红冲用负数金额。
/// </summary>
public class CompanyInvoiceRequest
{
    public string Direction { get; set; } = CompanyInvoiceDirections.Output;
    public string Kind { get; set; } = CompanyInvoiceKinds.General;
    public string Number { get; set; } = "";
    public string? InvoiceCode { get; set; }
    public DateTime? IssueDate { get; set; }
    public string CounterpartyName { get; set; } = "";
    public string? CounterpartyTaxNo { get; set; }
    public string? ItemName { get; set; }
    public decimal? AmountExclTax { get; set; }
    public decimal TaxRate { get; set; }
    public decimal? TaxAmount { get; set; }
    public decimal? TotalAmount { get; set; }
    public bool Deductible { get; set; }
    public string Status { get; set; } = CompanyInvoiceStatuses.Valid;
    public Guid? TransactionId { get; set; }
    public string? Note { get; set; }
}

public class CompanyPendingInvoicesDto
{
    public List<CompanyTransactionDto> UninvoicedIncomes { get; set; } = new();
    public List<CompanyTransactionDto> MissingExpenseInvoices { get; set; } = new();
    public decimal UninvoicedIncomeAmount { get; set; }
    public decimal MissingExpenseInvoiceAmount { get; set; }
}

// ---------------- 电子发票原件与半自动转记账（I13） ----------------

/// <summary>
/// 上传/替换发票原件（电子发票文件）请求。内容用 Base64 传输：
/// 支持 JPG / PNG / WebP / GIF 图片、PDF、OFD、XML，≤ 20 MB；每张发票保留一个原件。
/// </summary>
public class CompanyInvoiceAttachmentRequest
{
    public string? FileName { get; set; }
    public string ContentBase64 { get; set; } = "";
}

/// <summary>
/// 将发票转为记账流水的请求（半自动：用户确认后才创建并关联）。
/// 未提供的字段使用默认值：日期=开票日期，对方=票面对方，分类=销项「主营业务收入」/ 进项「其他支出」，备注=「发票 {号码}」。
/// </summary>
public class CompanyInvoiceConvertRequest
{
    public DateTime? Date { get; set; }
    public string? Category { get; set; }
    public Guid? AccountId { get; set; }
    public string? Counterparty { get; set; }
    public string? Note { get; set; }
}

/// <summary>一键转记账结果：已关联流水的发票 + 新建流水。</summary>
public class CompanyInvoiceConvertResultDto
{
    public CompanyInvoiceDto Invoice { get; set; } = new();
    public CompanyTransactionDto Transaction { get; set; } = new();
}

/// <summary>发票可能对应的已有流水（金额一致，按日期/对方/备注相似度排序，仅建议不自动关联）。</summary>
public class CompanyInvoiceTransactionSuggestionDto
{
    public CompanyTransactionDto Transaction { get; set; } = new();
    public int Score { get; set; }
    public string MatchReason { get; set; } = "";
}

// ---------------- 发票 OCR / 电子发票解析（I12 / I13） ----------------

/// <summary>
/// 发票识别请求（仅辅助填表，不落库）。
/// 内容用 Base64 传输：≤ 8 MB；图片（JPG / PNG / WebP / GIF）走视觉模型，XML / OFD 直接解析结构化字段；
/// PDF 不自动识别（可作为发票原件上传保存）。
/// </summary>
public class CompanyInvoiceOcrRequest
{
    /// <summary>销项 output / 进项 input，决定返回的 Counterparty 取购买方还是销售方</summary>
    public string Direction { get; set; } = CompanyInvoiceDirections.Output;
    public string? FileName { get; set; }
    public string ContentBase64 { get; set; } = "";
}

/// <summary>识别结果：仅包含识别到的字段，缺失的金额/日期/税率为 null，由用户核对后再保存。</summary>
public class CompanyInvoiceOcrResultDto
{
    public string Direction { get; set; } = CompanyInvoiceDirections.Output;
    public string Kind { get; set; } = CompanyInvoiceKinds.General;
    /// <summary>
    /// 模型是否明确识别出票种。未识别时 Kind 仍为默认 general（兼容旧调用方），
    /// 前端应据此保留表单原有票种而不是用默认值覆盖。
    /// </summary>
    public bool KindRecognized { get; set; }
    public string Number { get; set; } = "";
    public string? InvoiceCode { get; set; }
    public DateTime? IssueDate { get; set; }
    /// <summary>按方向解析后的对方：销项取购买方，进项取销售方</summary>
    public string CounterpartyName { get; set; } = "";
    public string? CounterpartyTaxNo { get; set; }
    public string? SellerName { get; set; }
    public string? SellerTaxNo { get; set; }
    public string? BuyerName { get; set; }
    public string? BuyerTaxNo { get; set; }
    public string? ItemName { get; set; }
    public decimal? AmountExclTax { get; set; }
    public decimal? TaxRate { get; set; }
    public decimal? TaxAmount { get; set; }
    public decimal? TotalAmount { get; set; }
    /// <summary>模型原始输出（截断），便于核对识别异常</summary>
    public string? RawText { get; set; }
}

// ---------------- 银行流水 CSV 导入 ----------------

/// <summary>银行流水 CSV 预览请求（内容用 Base64 传输，服务端限制 2MB）</summary>
public class CompanyBankImportPreviewRequest
{
    public string? FileName { get; set; }
    public string ContentBase64 { get; set; } = "";
    public Guid AccountId { get; set; }
}

public class CompanyBankImportRowDto
{
    /// <summary>CSV 物理行号（从 1 开始，用于勾选与逐行覆盖）</summary>
    public int LineNumber { get; set; }
    public DateTime Date { get; set; }
    /// <summary>income / expense</summary>
    public string Type { get; set; } = CompanyTransactionTypes.Expense;
    public decimal Amount { get; set; }
    public string? Counterparty { get; set; }
    public string? Note { get; set; }
    /// <summary>按关键字推断的建议分类，可逐行覆盖</summary>
    public string SuggestedCategory { get; set; } = "";
    public bool SuggestedRequiresInvoice { get; set; } = true;
    /// <summary>该账户下已导入过同一笔流水（按 ImportHash 判重）</summary>
    public bool IsDuplicate { get; set; }
}

public class CompanyBankImportRowErrorDto
{
    public int LineNumber { get; set; }
    public string Message { get; set; } = "";
}

public class CompanyBankImportPreviewDto
{
    public string FileName { get; set; } = "";
    public List<CompanyBankImportRowDto> Rows { get; set; } = new();
    public List<CompanyBankImportRowErrorDto> Errors { get; set; } = new();
    /// <summary>数据行总数（可导入 + 跳过 + 错误）</summary>
    public int TotalRows { get; set; }
    /// <summary>按状态/收支方向静默跳过的行数（交易关闭、不计收支等）</summary>
    public int SkippedCount { get; set; }
    public int DuplicateCount { get; set; }
    public decimal IncomeAmount { get; set; }
    public decimal ExpenseAmount { get; set; }
}

public class CompanyBankImportRowOverride
{
    public int LineNumber { get; set; }
    public string? Category { get; set; }
    public bool? RequiresInvoice { get; set; }
}

public class CompanyBankImportCommitRequest
{
    public string? FileName { get; set; }
    public string ContentBase64 { get; set; } = "";
    public Guid AccountId { get; set; }
    /// <summary>未逐行指定分类时，收入行使用的默认分类</summary>
    public string IncomeCategory { get; set; } = "主营业务收入";
    /// <summary>未逐行指定分类时，支出行使用的默认分类</summary>
    public string ExpenseCategory { get; set; } = "其他支出";
    /// <summary>未逐行覆盖时，是否需票的默认值</summary>
    public bool RequiresInvoice { get; set; } = true;
    /// <summary>勾选导入的 CSV 行号（来自预览的 LineNumber）</summary>
    public List<int> SelectedLineNumbers { get; set; } = new();
    /// <summary>逐行覆盖的分类 / 是否需票（可选）</summary>
    public List<CompanyBankImportRowOverride> Overrides { get; set; } = new();
}

public class CompanyBankImportResultDto
{
    public int ImportedCount { get; set; }
    public int SkippedDuplicateCount { get; set; }
    public decimal IncomeAmount { get; set; }
    public decimal ExpenseAmount { get; set; }
}

// ---------------- 自定义分类（I11） ----------------

public class CompanyCategoryDto
{
    /// <summary>自定义分类 ID；预置分类为 null</summary>
    public Guid? Id { get; set; }
    public string Name { get; set; } = "";
    public string Type { get; set; } = CompanyTransactionTypes.Expense;
    /// <summary>是否为预置分类（预置由代码提供，不可删除）</summary>
    public bool IsPreset { get; set; }
    /// <summary>是否计入增值税销售额（用于未开票收入估算；仅收入分类有业务意义，支出分类恒为 true）</summary>
    public bool IsVatTaxable { get; set; } = true;
    public int SortOrder { get; set; }
}

public class CompanyCategoryListDto
{
    public List<CompanyCategoryDto> Income { get; set; } = new();
    public List<CompanyCategoryDto> Expense { get; set; } = new();
}

public class CompanyCategoryRequest
{
    public string Name { get; set; } = "";
    /// <summary>income / expense（transfer 的分类固定为「内部转账」，不支持自定义）</summary>
    public string Type { get; set; } = CompanyTransactionTypes.Expense;
    /// <summary>是否计入增值税销售额（仅收入分类生效；默认计入）</summary>
    public bool IsVatTaxable { get; set; } = true;
}

// ---------------- 税务估算 ----------------

public class CompanyTaxEstimateDto
{
    public int Year { get; set; }
    public int Quarter { get; set; }
    /// <summary>本次估算使用的参数快照</summary>
    public CompanyTaxSettingDto Parameters { get; set; } = new();

    // 增值税输入
    public decimal SpecialSales { get; set; }
    public decimal OtherSales { get; set; }
    /// <summary>未开票收入（含税）</summary>
    public decimal UninvoicedIncome { get; set; }
    /// <summary>未开票收入换算的不含税销售额</summary>
    public decimal UninvoicedSalesExTax { get; set; }
    public decimal OutputTax { get; set; }
    public decimal DeductibleInputTax { get; set; }
    public decimal VatPayable { get; set; }
    public decimal SurtaxPayable { get; set; }

    // 所得税输入
    public decimal YtdIncome { get; set; }
    public decimal YtdExpense { get; set; }
    public decimal TaxableIncome { get; set; }
    public decimal IncomeTaxPayable { get; set; }

    public decimal TotalPayable { get; set; }
    public List<string> Notes { get; set; } = new();
}
