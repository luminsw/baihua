using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Baihua.Contracts.CompanyAccounting;
using Baihua.Modules.Family.Services.CompanyAccounting;
using ModelContextProtocol.Server;

namespace Baihua.Modules.Family.Services.Mcp;

/// <summary>
/// 百花 MCP 工具：一人公司记账（与家庭记账完全独立）。
/// 直接调 <see cref="CompanyAccountingService"/>，与 WebUI / REST 共用同一套业务逻辑。
/// 写工具只提供「记一笔收入/支出」；删除、改税务参数、作废发票必须到 WebUI 操作，防误操作。
/// </summary>
[McpServerToolType]
public sealed class BaihuaCompanyTools
{
    private const int DefaultTransactionLimit = 50;
    private const int MaxTransactionLimit = 200;
    private const string TaxDisclaimer = "本结果为内部经营测算（估算），不构成申报依据；请以主管税务机关要求和代账会计意见为准。";

    private readonly CompanyAccountingService _company;
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptions.Web;

    public BaihuaCompanyTools(CompanyAccountingService company)
    {
        _company = company;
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

    [McpServerTool(Name = "baihua_company_add_transaction"), Description("为百花「公司记账」（一人公司账本，独立于家庭记账）记一笔收入或支出。type 必填：income(收入) / expense(支出)；amount 金额（大于 0）；category 分类（如 主营业务收入 / 云服务与软件）；date 日期（yyyy-MM-dd 或 ISO8601，默认今天）；counterparty 对方可选；account 账户名可选（须与 WebUI 已建账户同名，留空=未分配账户）；note 备注可选；requires_invoice 是否需要发票（默认 true，决定是否进入待开票/缺成本票清单）。只新增流水；内部转账、删除/修改、发票与税务参数请到 WebUI 操作。")]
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
            if (!TryParseDateArg(date, out var parsedDate))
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

    [McpServerTool(Name = "baihua_company_invoices"), Description("查看百花「公司记账」（一人公司账本，独立于家庭记账）的发票列表与待办：返回所选期间发票（方向/票种/号码/对方/不含税金额/税率/税额/价税合计/状态/关联流水），以及待开票收入与缺成本票支出的明细和合计（待办不限于所选期间）。year 年份，quarter 季度 1-4（可选；单独传 quarter 默认今年），direction 可选 output(销项) / input(进项)。只读；新增/作废/红冲发票请到 WebUI。")]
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

    private static bool TryParseDateArg(string? raw, out DateTime? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (!DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out var parsed))
            return false;
        date = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Local);
        return true;
    }
}
