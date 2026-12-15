using System.ComponentModel;
using System.Text.Json;
using Baihua.Contracts;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Core.Services;
using Baihua.Modules.Family.Services.CompanyAccounting;
using ModelContextProtocol.Server;

namespace Baihua.Modules.Family.Services.Mcp;

/// <summary>
/// 百花 MCP 工具：一人公司记账（与家庭记账完全独立）。
/// 直接调 <see cref="CompanyAccountingService"/> / <see cref="CompanyInvoiceOcrService"/>，与 WebUI / REST 共用同一套业务逻辑。
/// 写工具：记一笔收入/支出直接写入；电子发票原件上传/删除与发票转记账带 confirm 确认（默认 dryRun）。
/// 删除流水/发票、新增/修改/作废发票、改税务参数必须到 WebUI 操作，防误操作。
/// </summary>
[McpServerToolType]
public sealed class BaihuaCompanyTools
{
    private const int DefaultTransactionLimit = 50;
    private const int MaxTransactionLimit = 200;
    private const string TaxDisclaimer = "本结果为内部经营测算（估算），不构成申报依据；请以主管税务机关要求和代账会计意见为准。";

    private readonly CompanyAccountingService _company;
    private readonly CompanyInvoiceOcrService _ocr;
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptions.Web;

    public BaihuaCompanyTools(CompanyAccountingService company, CompanyInvoiceOcrService ocr)
    {
        _company = company;
        _ocr = ocr;
    }

    [McpServerTool(Name = "baihua_company_summary"), Description("查看百花「公司记账」（一人公司账本，独立于家庭记账 baihua_budget_summary）的月度/季度汇总：期间收支与结余、本年累计收支、收入/支出分类统计、各账户余额、待开票收入与缺成本票支出计数。year 年份（默认今年），month 月份 1-12（不传默认当前月），quarter 季度 1-4（可选；传了按季度汇总，不能与 month 同时传）。")]
    public async Task<string> Summary(int? year = null, int? month = null, int? quarter = null, CancellationToken ct = default)
    {
        try
        {
            var summary = await _company.GetSummaryAsync(year, month, quarter, ct);
            return JsonSerializer.Serialize(new { ok = true, summary }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_company_list_transactions"), Description("查询百花「公司记账」（一人公司账本，独立于家庭记账）的收支流水，按日期倒序返回。year 年份，month 月份 1-12（可单独传，默认按当年），type 可选 income(收入)/expense(支出)/transfer(内部转账)，keyword 可选（匹配分类/对方/备注），limit 返回条数上限（默认 50，最大 200）。")]
    public async Task<string> ListTransactions(
        int? year = null, int? month = null, string? type = null, string? keyword = null,
        int limit = DefaultTransactionLimit, CancellationToken ct = default)
    {
        try
        {
            var all = await _company.GetTransactionsAsync(year, month, type, accountId: null, keyword, ct: ct);
            var take = Math.Clamp(limit, 1, MaxTransactionLimit);
            var items = all.Take(take).ToList();
            return JsonSerializer.Serialize(new
            {
                ok = true,
                total = all.Count,
                returned = items.Count,
                truncated = all.Count > items.Count,
                transactions = items
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_company_add_transaction"), Description("为百花「公司记账」（一人公司账本，独立于家庭记账）记一笔收入或支出。type 必填：income(收入) / expense(支出)；amount 金额（大于 0）；category 分类（如 主营业务收入 / 云服务与软件）；date 日期（yyyy-MM-dd 或 ISO8601，默认今天）；counterparty 对方可选；account 账户名可选（须与 WebUI 已建账户同名，留空=未分配账户）；note 备注可选；requires_invoice 是否需要发票（默认 true，决定是否进入待开票/缺成本票清单）。只新增流水；内部转账、删除/修改、发票增改/作废与税务参数请到 WebUI 操作；电子发票原件与转记账见 baihua_company_invoice_* / baihua_company_convert_invoice_to_transaction。")]
    public async Task<string> AddTransaction(
        string type, decimal amount, string category, string? date = null,
        string? counterparty = null, string? account = null, string? note = null,
        bool requires_invoice = true, CancellationToken ct = default)
    {
        try
        {
            var normalizedType = (type ?? "").Trim().ToLowerInvariant();
            if (normalizedType is not (CompanyTransactionTypes.Income or CompanyTransactionTypes.Expense))
                return JsonSerializer.Serialize(new { ok = false, error = "type 只能是 income 或 expense（内部转账请到 WebUI 操作）" }, JsonOpts);
            if (!DateArgParser.TryParse(date, out var parsedDate))
                return JsonSerializer.Serialize(new { ok = false, error = "date 格式无法识别（请用 yyyy-MM-dd 或 ISO8601）" }, JsonOpts);

            Guid? accountId = null;
            if (!string.IsNullOrWhiteSpace(account))
            {
                var want = account.Trim();
                var accounts = await _company.GetAccountsAsync(includeArchived: false, ct);
                var matched = accounts.FirstOrDefault(a => string.Equals(a.Name.Trim(), want, StringComparison.OrdinalIgnoreCase));
                if (matched is null)
                {
                    var names = string.Join("、", accounts.Select(a => a.Name));
                    var hint = names.Length > 0 ? $"（当前可用账户：{names}）" : "（尚未创建任何账户）";
                    return JsonSerializer.Serialize(new { ok = false, error = $"账户不存在：{want}{hint}" }, JsonOpts);
                }
                accountId = matched.Id;
            }

            var dto = await _company.CreateTransactionAsync(new CompanyTransactionRequest
            {
                Type = normalizedType,
                Amount = amount,
                Date = parsedDate ?? DateTime.Today,
                Category = category,
                Counterparty = counterparty,
                AccountId = accountId,
                RequiresInvoice = requires_invoice,
                Note = note
            }, ct);
            return JsonSerializer.Serialize(new { ok = true, transaction = dto }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_company_invoices"), Description("查看百花「公司记账」（一人公司账本，独立于家庭记账）的发票列表与待办：返回所选期间发票（方向/票种/号码/对方/不含税金额/税率/税额/价税合计/状态/关联流水，以及电子发票原件元信息 attachmentFileName/attachmentContentType/attachmentSizeBytes/attachmentSha256/attachmentUploadedAt），以及待开票收入与缺成本票支出的明细和合计（待办不限于所选期间）。year 年份，quarter 季度 1-4（可选；单独传 quarter 默认今年），direction 可选 output(销项) / input(进项)。只读；新增/修改/作废/红冲发票请到 WebUI；原件读取/上传/删除、流水建议、识别与转记账见配套 baihua_company_* 工具。")]
    public async Task<string> Invoices(int? year = null, int? quarter = null, string? direction = null, CancellationToken ct = default)
    {
        try
        {
            var invoices = await _company.GetInvoicesAsync(year, quarter, direction, status: null, keyword: null, ct);
            var pending = await _company.GetPendingInvoicesAsync(ct);
            var pendingSummary = new CompanyPendingInvoiceSummary
            {
                UninvoicedIncomeCount = pending.UninvoicedIncomes.Count,
                UninvoicedIncomeAmount = pending.UninvoicedIncomeAmount,
                MissingExpenseInvoiceCount = pending.MissingExpenseInvoices.Count,
                MissingExpenseInvoiceAmount = pending.MissingExpenseInvoiceAmount
            };
            return JsonSerializer.Serialize(new
            {
                ok = true,
                count = invoices.Count,
                invoices,
                pendingSummary,
                pending
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_company_invoice_attachment"), Description("读取/下载百花「公司记账」某张发票的电子发票原件附件（先经 baihua_company_invoices 获取带 attachmentFileName 的发票 id）。invoice_id 必填。save_path 可选：百花服务所在机器的绝对文件路径（含文件名），必须位于百花数据目录（BAIHUA_HOME，默认 ~/.baihua）子树内；提供时把原件保存到该路径并只返回元信息（推荐，避免大文件 Base64 进入模型上下文）；不提供时返回 contentBase64 及 fileName/contentType/sizeBytes/sha256。只读。")]
    public async Task<string> InvoiceAttachment(string invoice_id, string? save_path = null, CancellationToken ct = default)
    {
        try
        {
            var id = ParseGuidArg(invoice_id, "invoice_id");
            var content = await _company.GetInvoiceAttachmentAsync(id, ct);
            var sha256 = CompanyInvoiceFileTypes.ComputeSha256Hex(content.Content);

            if (!string.IsNullOrWhiteSpace(save_path))
            {
                var fullPath = ResolveHomeSavePath(save_path);
                var dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await File.WriteAllBytesAsync(fullPath, content.Content, ct);
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    attachment = new
                    {
                        fileName = content.FileName,
                        contentType = content.ContentType,
                        sizeBytes = content.Content.Length,
                        sha256,
                        savedPath = fullPath
                    }
                }, JsonOpts);
            }

            return JsonSerializer.Serialize(new
            {
                ok = true,
                attachment = new
                {
                    fileName = content.FileName,
                    contentType = content.ContentType,
                    sizeBytes = content.Content.Length,
                    sha256,
                    contentBase64 = Convert.ToBase64String(content.Content)
                }
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    [McpServerTool(Name = "baihua_company_upload_invoice_attachment"), Description("为百花「公司记账」的发票上传/替换电子发票原件（支持 JPG/PNG/WebP/GIF/PDF/OFD/XML，按内容校验，≤ 20 MB；每张发票保留一个原件）。invoice_id 必填；file_path（百花服务所在机器的本地绝对路径，推荐）与 content_base64（Base64 内容）二选一；file_name 可选（显示文件名，默认取文件名）。confirm=false（默认）只校验并返回 dryRun 预览，confirm=true 才写入并替换该发票现有原件（如有）。")]
    public async Task<string> UploadInvoiceAttachment(
        string invoice_id, string? file_path = null, string? content_base64 = null,
        string? file_name = null, bool confirm = false, CancellationToken ct = default)
    {
        try
        {
            var id = ParseGuidArg(invoice_id, "invoice_id");
            var (bytes, rawName) = await LoadInvoiceFileBytesAsync(
                file_path, content_base64, file_name, CompanyInvoiceFileTypes.MaxAttachmentBytes, ct);
            var fileInfo = CompanyInvoiceFileTypes.DetectAttachment(bytes, rawName);
            var safeName = CompanyInvoiceFileTypes.SanitizeFileName(rawName, fileInfo.Extension);
            var sha256 = CompanyInvoiceFileTypes.ComputeSha256Hex(bytes);
            var invoice = await GetInvoiceOrThrowAsync(id, ct);

            if (!confirm)
            {
                var replaceText = string.IsNullOrEmpty(invoice.AttachmentFileName)
                    ? ""
                    : $"，将替换现有原件「{invoice.AttachmentFileName}」";
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    dryRun = true,
                    message = $"将为发票 {invoice.Number} 上传原件「{safeName}」（{fileInfo.ContentType}，{bytes.Length} 字节）{replaceText}",
                    invoiceId = invoice.Id,
                    invoiceNumber = invoice.Number,
                    currentAttachmentFileName = invoice.AttachmentFileName,
                    file = new
                    {
                        fileName = safeName,
                        contentType = fileInfo.ContentType,
                        sizeBytes = bytes.Length,
                        sha256
                    },
                    hint = "确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);
            }

            var updated = await _company.UploadInvoiceAttachmentAsync(id, new CompanyInvoiceAttachmentRequest
            {
                FileName = safeName,
                ContentBase64 = Convert.ToBase64String(bytes)
            }, ct);
            return JsonSerializer.Serialize(new { ok = true, invoice = updated, message = "发票原件已上传" }, JsonOpts);
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    [McpServerTool(Name = "baihua_company_delete_invoice_attachment"), Description("删除百花「公司记账」某张发票的电子发票原件附件（发票记录与关联流水保留，不删除发票本身，也不影响发票金额字段）。invoice_id 必填。confirm=false（默认）只返回 dryRun 预览，confirm=true 才真正删除；无附件时幂等成功。")]
    public async Task<string> DeleteInvoiceAttachment(string invoice_id, bool confirm = false, CancellationToken ct = default)
    {
        try
        {
            var id = ParseGuidArg(invoice_id, "invoice_id");
            var invoice = await GetInvoiceOrThrowAsync(id, ct);
            if (!confirm)
            {
                if (string.IsNullOrEmpty(invoice.AttachmentFileName))
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        dryRun = true,
                        hasAttachment = false,
                        message = $"发票 {invoice.Number} 没有原件附件，无需删除",
                        invoiceId = invoice.Id,
                        invoiceNumber = invoice.Number
                    }, JsonOpts);
                }

                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    dryRun = true,
                    hasAttachment = true,
                    message = $"将删除发票 {invoice.Number} 的原件「{invoice.AttachmentFileName}」（发票记录保留）",
                    invoiceId = invoice.Id,
                    invoiceNumber = invoice.Number,
                    attachment = new
                    {
                        fileName = invoice.AttachmentFileName,
                        contentType = invoice.AttachmentContentType,
                        sizeBytes = invoice.AttachmentSizeBytes,
                        sha256 = invoice.AttachmentSha256
                    },
                    hint = "确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);
            }

            var updated = await _company.DeleteInvoiceAttachmentAsync(id, ct);
            return JsonSerializer.Serialize(new { ok = true, invoice = updated, message = "发票原件已删除" }, JsonOpts);
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    [McpServerTool(Name = "baihua_company_invoice_transaction_suggestions"), Description("查看百花「公司记账」某张发票可匹配的已有流水建议（同账套、同方向、金额一致；按日期接近度/对方一致/备注含票号评分排序，最多 10 条；仅建议不自动关联；作废、已关联或金额为 0 的发票返回空列表）。invoice_id 必填。只读。")]
    public async Task<string> InvoiceTransactionSuggestions(string invoice_id, CancellationToken ct = default)
    {
        try
        {
            var id = ParseGuidArg(invoice_id, "invoice_id");
            var suggestions = await _company.GetInvoiceTransactionSuggestionsAsync(id, ct);
            return JsonSerializer.Serialize(new
            {
                ok = true,
                invoiceId = id,
                count = suggestions.Count,
                suggestions
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    [McpServerTool(Name = "baihua_company_convert_invoice_to_transaction"), Description("将百花「公司记账」的有效正数且未关联的发票转为记账流水并关联（半自动，须先经用户确认）。invoice_id 必填；date 日期（yyyy-MM-dd 或 ISO8601，默认开票日期）；category 分类（默认销项「主营业务收入」/ 进项「其他支出」）；account 账户名（可选，须与已有账户同名，留空=未分配账户）；counterparty 对方（默认票面对方）；note 备注（默认「发票 {号码}」）。金额取价税合计，方向销项→income / 进项→expense，requiresInvoice=true。confirm=false（默认）只返回 dryRun 预览，不写库；confirm=true 才真正创建流水并写入发票关联。作废/红冲（负数）/已关联发票拒绝；若已有同金额流水建议先用 baihua_company_invoice_transaction_suggestions 查看。")]
    public async Task<string> ConvertInvoiceToTransaction(
        string invoice_id, string? date = null, string? category = null, string? account = null,
        string? counterparty = null, string? note = null, bool confirm = false, CancellationToken ct = default)
    {
        try
        {
            var id = ParseGuidArg(invoice_id, "invoice_id");
            if (!DateArgParser.TryParse(date, out var parsedDate))
                throw new ArgumentException("date 格式无法识别（请用 yyyy-MM-dd 或 ISO8601）");
            var invoice = await GetInvoiceOrThrowAsync(id, ct);
            if (invoice.Status != CompanyInvoiceStatuses.Valid)
                throw new ArgumentException("作废发票不能转记账");
            if (invoice.TransactionId.HasValue)
            {
                if (confirm)
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        alreadyLinked = true,
                        invoice,
                        message = "该发票已关联流水，无需重复转记账"
                    }, JsonOpts);
                throw new ArgumentException("该发票已关联流水，不能重复转记账");
            }
            if (invoice.TotalAmount <= 0m)
                throw new ArgumentException("红冲或负数发票不能一键转记账，请手工录入流水");

            var type = invoice.Direction == CompanyInvoiceDirections.Output
                ? CompanyTransactionTypes.Income
                : CompanyTransactionTypes.Expense;
            var resolvedCategory = string.IsNullOrWhiteSpace(category)
                ? (type == CompanyTransactionTypes.Income ? "主营业务收入" : "其他支出")
                : category.Trim();
            var resolvedCounterparty = string.IsNullOrWhiteSpace(counterparty)
                ? invoice.CounterpartyName
                : counterparty.Trim();
            var resolvedNote = string.IsNullOrWhiteSpace(note)
                ? $"发票 {invoice.Number}"
                : note.Trim();
            var resolvedDate = parsedDate ?? invoice.IssueDate;

            Guid? accountId = null;
            string? accountName = null;
            if (!string.IsNullOrWhiteSpace(account))
            {
                var want = account.Trim();
                var accounts = await _company.GetAccountsAsync(includeArchived: false, ct);
                var matched = accounts.FirstOrDefault(a => string.Equals(a.Name.Trim(), want, StringComparison.OrdinalIgnoreCase));
                if (matched is null)
                {
                    var names = string.Join("、", accounts.Select(a => a.Name));
                    var hint = names.Length > 0 ? $"（当前可用账户：{names}）" : "（尚未创建任何账户）";
                    throw new ArgumentException($"账户不存在：{want}{hint}");
                }
                accountId = matched.Id;
                accountName = matched.Name;
            }

            if (!confirm)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    dryRun = true,
                    invoice = new
                    {
                        id = invoice.Id,
                        number = invoice.Number,
                        direction = invoice.Direction,
                        counterpartyName = invoice.CounterpartyName,
                        totalAmount = invoice.TotalAmount,
                        issueDate = invoice.IssueDate
                    },
                    preview = new
                    {
                        type,
                        amount = invoice.TotalAmount,
                        date = resolvedDate,
                        category = resolvedCategory,
                        counterparty = resolvedCounterparty,
                        accountId,
                        accountName,
                        requiresInvoice = true,
                        note = resolvedNote
                    },
                    hint = "请先与用户确认；确认无误后请以 confirm=true 重新调用"
                }, JsonOpts);
            }

            CompanyInvoiceConvertResultDto result;
            try
            {
                result = await _company.CreateTransactionFromInvoiceAsync(id, new CompanyInvoiceConvertRequest
                {
                    Date = resolvedDate,
                    Category = resolvedCategory,
                    AccountId = accountId,
                    Counterparty = resolvedCounterparty,
                    Note = resolvedNote
                }, ct);
            }
            catch (ArgumentException ex) when (confirm && ex.Message.Contains("已关联流水", StringComparison.Ordinal))
            {
                var latest = await GetInvoiceOrThrowAsync(id, ct);
                if (latest.TransactionId.HasValue)
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        alreadyLinked = true,
                        invoice = latest,
                        message = "该发票已关联流水，无需重复转记账"
                    }, JsonOpts);
                throw;
            }
            return JsonSerializer.Serialize(new
            {
                ok = true,
                invoice = result.Invoice,
                transaction = result.Transaction
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    [McpServerTool(Name = "baihua_company_recognize_invoice"), Description("识别电子发票并返回可预填字段（只读、不落库、不自动保存；仅辅助，需用户核对）。file_path（百花服务所在机器的本地绝对路径）与 content_base64 二选一；file_name 可选（扩展名辅助判断）；direction 可选 output(销项)/input(进项，大小写不敏感)，默认 output，决定返回的对方取购买方还是销售方。支持 JPG/PNG/WebP/GIF 图片（走本机视觉模型，≤ 8 MB）与 XML/OFD 电子发票（直接结构化解析，≤ 20 MB，不调用视觉模型）；PDF 不支持自动识别（可作发票原件上传后手工填写）。返回票种/号码/开票日期/买卖方/项目/不含税金额/税率/税额/价税合计等字段，缺失字段为 null/空。")]
    public async Task<string> RecognizeInvoice(
        string? file_path = null, string? content_base64 = null, string? file_name = null,
        string? direction = null, CancellationToken ct = default)
    {
        try
        {
            var hasPath = !string.IsNullOrWhiteSpace(file_path);
            var hasBase64 = !string.IsNullOrWhiteSpace(content_base64);
            if (hasPath && hasBase64)
                throw new ArgumentException("file_path 与 content_base64 只能二选一");
            if (!hasPath && !hasBase64)
                throw new ArgumentException("请提供 file_path（服务所在机器的本地绝对路径）或 content_base64");

            string resolvedBase64;
            string? resolvedName = file_name;
            if (hasPath)
            {
                var rawPath = file_path!.Trim();
                if (!Path.IsPathRooted(rawPath))
                    throw new ArgumentException("file_path 必须是绝对路径");
                var fullPath = Path.GetFullPath(rawPath);
                if (!File.Exists(fullPath))
                    throw new FileNotFoundException($"文件不存在：{rawPath}");
                var info = new FileInfo(fullPath);
                if (info.Length == 0) throw new ArgumentException("文件内容为空");
                if (info.Length > CompanyInvoiceOcrService.MaxStructuredBytes)
                    throw new ArgumentException($"文件过大（最多 {CompanyInvoiceOcrService.MaxStructuredBytes / (1024 * 1024)} MB）");
                var bytes = await File.ReadAllBytesAsync(fullPath, ct);
                resolvedBase64 = Convert.ToBase64String(bytes);
                if (string.IsNullOrWhiteSpace(resolvedName)) resolvedName = Path.GetFileName(fullPath);
            }
            else
            {
                resolvedBase64 = content_base64!;
            }

            var result = await _ocr.RecognizeAsync(new CompanyInvoiceOcrRequest
            {
                Direction = NormalizeDirectionArg(direction),
                FileName = resolvedName,
                ContentBase64 = resolvedBase64
            }, ct);
            return JsonSerializer.Serialize(new { ok = true, result }, JsonOpts);
        }
        catch (Exception ex)
        {
            return Fail(ex);
        }
    }

    private static string NormalizeDirectionArg(string? raw)
    {
        var d = (raw ?? "").Trim().ToLowerInvariant();
        if (d.Length == 0) return CompanyInvoiceDirections.Output;
        if (d is not (CompanyInvoiceDirections.Output or CompanyInvoiceDirections.Input))
            throw new ArgumentException("direction 只能是 output（销项）或 input（进项）");
        return d;
    }

    [McpServerTool(Name = "baihua_company_tax_estimate"), Description("查看百花「公司记账」（一人公司账本，独立于家庭记账）的季度税费内部估算：增值税（小规模/一般纳税人）、附加税、经营所得/企业所得税（查账征收或核定应税所得率）、合计与测算说明。year 年份（默认今年），quarter 季度 1-4（默认当前季度）。结果仅为内部经营测算（估算），不构成申报依据，请以主管税务机关要求和代账会计意见为准；只读，修改税务参数请到 WebUI。")]
    public async Task<string> TaxEstimate(int? year = null, int? quarter = null, CancellationToken ct = default)
    {
        try
        {
            var estimate = await _company.GetTaxEstimateAsync(year, quarter, ct);
            return JsonSerializer.Serialize(new { ok = true, disclaimer = TaxDisclaimer, estimate }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    private static string ResolveHomeSavePath(string? savePath)
    {
        var rawPath = (savePath ?? "").Trim();
        if (!Path.IsPathRooted(rawPath))
            throw new ArgumentException("save_path 必须是绝对路径（含文件名）");
        if (rawPath.EndsWith(Path.DirectorySeparatorChar) || rawPath.EndsWith(Path.AltDirectorySeparatorChar))
            throw new ArgumentException("save_path 必须包含文件名，不能是目录");
        var fullPath = Path.GetFullPath(rawPath);
        if (Directory.Exists(fullPath))
            throw new ArgumentException("save_path 必须包含文件名，不能是目录");
        var home = Path.GetFullPath(BaihuaPaths.Home)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = home + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(prefix, comparison))
            throw new ArgumentException($"save_path 必须位于百花数据目录（{home}）的子目录中");
        return fullPath;
    }

    private static Guid ParseGuidArg(string? raw, string name)
    {
        if (!Guid.TryParse((raw ?? "").Trim(), out var id))
            throw new ArgumentException($"{name} 不是有效的 Guid（请传发票列表中的 id）");
        return id;
    }

    private Task<CompanyInvoiceDto> GetInvoiceOrThrowAsync(Guid invoiceId, CancellationToken ct)
        => _company.GetInvoiceAsync(invoiceId, ct);

    private static async Task<(byte[] Bytes, string? FileName)> LoadInvoiceFileBytesAsync(
        string? filePath, string? contentBase64, string? fileName, int maxBytes, CancellationToken ct)
    {
        var hasPath = !string.IsNullOrWhiteSpace(filePath);
        var hasBase64 = !string.IsNullOrWhiteSpace(contentBase64);
        if (hasPath && hasBase64)
            throw new ArgumentException("file_path 与 content_base64 只能二选一");
        if (!hasPath && !hasBase64)
            throw new ArgumentException("请提供 file_path（服务所在机器的本地绝对路径）或 content_base64");

        if (hasPath)
        {
            var rawPath = filePath!.Trim();
            if (!Path.IsPathRooted(rawPath))
                throw new ArgumentException("file_path 必须是绝对路径");
            var fullPath = Path.GetFullPath(rawPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"文件不存在：{rawPath}");
            var length = new FileInfo(fullPath).Length;
            if (length == 0) throw new ArgumentException("文件内容为空");
            if (length > maxBytes) throw new ArgumentException($"文件过大（最多 {maxBytes / (1024 * 1024)} MB）");
            var bytes = await File.ReadAllBytesAsync(fullPath, ct);
            return (bytes, string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(fullPath) : fileName);
        }

        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(contentBase64!.Trim());
        }
        catch (FormatException)
        {
            throw new ArgumentException("文件内容不是有效的 Base64 编码");
        }
        if (decoded.Length == 0) throw new ArgumentException("文件内容为空");
        if (decoded.Length > maxBytes) throw new ArgumentException($"文件过大（最多 {maxBytes / (1024 * 1024)} MB）");
        return (decoded, fileName);
    }

    private static string Fail(Exception ex) =>
        JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
}
