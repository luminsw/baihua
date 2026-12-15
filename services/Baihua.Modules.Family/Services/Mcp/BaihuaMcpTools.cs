using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Baihua.Contracts.Budget;
using Baihua.Core.Modules;
using Baihua.Core.Services;
using ModelContextProtocol.Server;

namespace Baihua.Modules.Family.Services.Mcp;

/// <summary>
/// 百花 MCP 工具：知识库只读能力（搜索/列表/读笔记）。
/// 挂在百花服务器的 /mcp 端点（streamable-http），供 DSH / Claude Desktop / Cursor 等 MCP 客户端使用。
/// 检索/读笔记/写笔记统一走 <see cref="IVaultQueryService"/>（知识库模块实现，进程内直调，
/// 与 WebUI、移动端共用同一套检索逻辑：语义 → FTS5 → 文件扫描）。
/// 工具名保持不变，DSH 侧 mcp__baihua__ 前缀工具名不受影响。
/// </summary>
[McpServerToolType]
public sealed class BaihuaVaultTools
{
    private readonly VaultSettingsService _vaultSettings;
    private readonly IVaultQueryService _vaultQuery;
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptions.Web;

    public BaihuaVaultTools(VaultSettingsService vaultSettings, IVaultQueryService vaultQuery)
    {
        _vaultSettings = vaultSettings;
        _vaultQuery = vaultQuery;
    }

    [McpServerTool(Name = "baihua_vault_search"), Description("搜索百花知识库（全文/语义），返回命中的笔记片段。query 为关键词，vaultId 可选（留空搜全部知识库）。")]
    public async Task<string> VaultSearch(string query, string? vaultId = null, CancellationToken ct = default)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(vaultId))
            {
                var outcome = await _vaultQuery.SearchAsync(query, vaultId, ct);
                return JsonSerializer.Serialize(new { results = outcome.Results, status = outcome.Status }, JsonOpts);
            }

            // 未指定知识库：逐个知识库检索后合并（按得分降序）
            var merged = new List<Baihua.Contracts.Search.SearchResult>();
            Baihua.Contracts.Search.SearchStatusInfo? lastStatus = null;
            foreach (var vault in _vaultSettings.GetVaults())
            {
                var outcome = await _vaultQuery.SearchAsync(query, vault.Id, ct);
                merged.AddRange(outcome.Results);
                lastStatus = outcome.Status;
            }

            var ordered = merged.OrderByDescending(r => r.Score).Take(50).ToList();
            return JsonSerializer.Serialize(new { results = ordered, status = lastStatus }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_vault_list"), Description("列出百花全部知识库（名称/路径/来源）。")]
    public string VaultList()
    {
        try
        {
            var vaults = _vaultSettings.GetVaults();
            return JsonSerializer.Serialize(new { vaults }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_vault_read_note"), Description("读取百花知识库中的一条笔记（markdown 全文）。path 为笔记相对路径（如 基础认识/笔记.md），vaultId 为知识库 id。")]
    public async Task<string> VaultReadNote(string path, string vaultId, CancellationToken ct = default)
    {
        try
        {
            var note = await _vaultQuery.ReadNoteAsync(path, vaultId, ct);
            return JsonSerializer.Serialize(new { ok = true, note }, JsonOpts);
        }
        catch (VaultQueryException ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_vault_create"), Description("创建百花知识库。name 必填（唯一，重名报错）；industry 可选（如 国学/编程/中医）；path 可选（留空自动生成到 data/vaults/{industry}/{name}）。返回新知识库 id/name/path。")]
    public string VaultCreate(string name, string? industry = null, string? path = null)
    {
        try
        {
            var vault = _vaultSettings.AddVault(name, path ?? "", industry ?? "");
            return JsonSerializer.Serialize(new { ok = true, vault }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_vault_write_note"), Description("在百花知识库中新建或覆盖一篇笔记。path 为笔记相对路径（如 学习计划/入门.md），vaultId 为知识库 id（先经 baihua_vault_list 或 baihua_vault_create 取得），content 为 markdown 全文。")]
    public async Task<string> VaultWriteNote(string path, string vaultId, string content, CancellationToken ct = default)
    {
        try
        {
            await _vaultQuery.WriteNoteAsync(path, vaultId, content, ct);
            return JsonSerializer.Serialize(new { ok = true, success = true }, JsonOpts);
        }
        catch (VaultQueryException ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }
}

/// <summary>
/// 百花 MCP 工具：家庭数据能力（记账汇总/流水/记一笔 + 任务列表）。
/// 直接调 Family 内部服务层（FamilyBudgetService / TaskManager），零 HTTP 跳，强类型契约。
/// </summary>
[McpServerToolType]
public sealed class BaihuaFamilyTools
{
    private const int DefaultTransactionLimit = 50;
    private const int MaxTransactionLimit = 200;

    private readonly FamilyBudgetService _budget;
    private readonly TaskManager _taskManager;
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptions.Web;

    public BaihuaFamilyTools(FamilyBudgetService budget, TaskManager taskManager)
    {
        _budget = budget;
        _taskManager = taskManager;
    }

    [McpServerTool(Name = "baihua_budget_summary"), Description("查看百花家庭记账汇总（收入/支出/结余/分类统计）。year 年份（默认今年），month 月份 1-12（默认当前月）；不传默认本月，另返回累计收支。")]
    public async Task<string> BudgetSummary(int? year = null, int? month = null)
    {
        try
        {
            if (month.HasValue && (month.Value < 1 || month.Value > 12))
                return JsonSerializer.Serialize(new { ok = false, error = "月份必须在 1 到 12 之间" }, JsonOpts);
            if (year.HasValue && (year.Value < 2000 || year.Value > 2100))
                return JsonSerializer.Serialize(new { ok = false, error = "年份超出合理范围" }, JsonOpts);
            var summary = await _budget.GetSummaryAsync(year, month);
            return JsonSerializer.Serialize(summary, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_budget_list_transactions"), Description("查询百花家庭记账（独立于公司记账 baihua_company_list_transactions）的收支流水，按日期倒序返回。year 年份，month 月份 1-12（可只传 year 筛全年；只传 month 默认当年；都不传返回全部），limit 返回条数上限（默认 50，最大 200）。")]
    public async Task<string> BudgetListTransactions(int? year = null, int? month = null, int limit = DefaultTransactionLimit)
    {
        try
        {
            if (month.HasValue && (month.Value < 1 || month.Value > 12))
                return JsonSerializer.Serialize(new { ok = false, error = "月份必须在 1 到 12 之间" }, JsonOpts);
            if (year.HasValue && (year.Value < 2000 || year.Value > 2100))
                return JsonSerializer.Serialize(new { ok = false, error = "年份超出合理范围" }, JsonOpts);
            if (month.HasValue && !year.HasValue) year = DateTime.Today.Year;
            var all = await _budget.GetTransactionsAsync(null, null);
            IEnumerable<BudgetTransaction> filtered = all;
            if (year.HasValue) filtered = filtered.Where(t => t.Date.Year == year.Value);
            if (month.HasValue) filtered = filtered.Where(t => t.Date.Month == month.Value);
            var list = filtered.ToList();
            var take = Math.Clamp(limit, 1, MaxTransactionLimit);
            var items = list.Take(take).ToList();
            return JsonSerializer.Serialize(new
            {
                ok = true,
                total = list.Count,
                returned = items.Count,
                truncated = list.Count > items.Count,
                transactions = items
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_budget_add_transaction"), Description("为百花家庭记账（独立于公司记账 baihua_company_add_transaction）记一笔收入或支出。type 必填：income(收入) / expense(支出)；amount 金额（大于 0）；category 分类（预置支出：餐饮/交通/购物/居住/水电/教育/医疗/娱乐/人情/宠物/其他；预置收入：工资/奖金/理财/兼职/红包/其他）；date 日期（yyyy-MM-dd 或 ISO8601，默认今天）；note 备注可选。只新增流水，删除/修改请到 WebUI 操作。")]
    public async Task<string> BudgetAddTransaction(
        string type, decimal amount, string category, string? date = null, string? note = null)
    {
        try
        {
            var normalizedType = (type ?? "").Trim().ToLowerInvariant();
            if (normalizedType is not ("income" or "expense"))
                return JsonSerializer.Serialize(new { ok = false, error = "type 只能是 income 或 expense" }, JsonOpts);
            if (amount <= 0)
                return JsonSerializer.Serialize(new { ok = false, error = "金额必须大于 0" }, JsonOpts);
            var normalizedCategory = (category ?? "").Trim();
            if (normalizedCategory.Length == 0)
                return JsonSerializer.Serialize(new { ok = false, error = "category 不能为空（请选择分类）" }, JsonOpts);
            if (!TryParseDateArg(date, out var parsedDate))
                return JsonSerializer.Serialize(new { ok = false, error = "date 格式无法识别（请用 yyyy-MM-dd 或 ISO8601）" }, JsonOpts);

            var tx = await _budget.AddAsync(new BudgetCreateRequest
            {
                Type = normalizedType,
                Amount = amount,
                Category = normalizedCategory,
                Note = note,
                Date = parsedDate
            });
            return JsonSerializer.Serialize(new { ok = true, transaction = tx }, JsonOpts);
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

    [McpServerTool(Name = "baihua_tasks_list"), Description("查看百花家庭任务/待办列表（标题/状态/时间）。status 可选筛选状态，limit 限制返回数量（默认 50，最大 200）。")]
    public string TasksList(string? status = null, int limit = 50)
    {
        try
        {
            var tasks = _taskManager.GetAllTasks(limit: Math.Clamp(limit, 1, 200));
            if (!string.IsNullOrEmpty(status))
                tasks = tasks.Where(t => t.Status.ToString().Equals(status, StringComparison.OrdinalIgnoreCase)).ToList();
            return JsonSerializer.Serialize(new { tasks, total = tasks.Count }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }
}

/// <summary>
/// 百花 MCP 工具：本地大模型注册表（Agent 写入，WebUI 只读）。
/// Agent（DSH/OpenClaw）诊断本机环境、安装并启动推理服务后，
/// 调 baihua_local_model_register 登记到百花数据库，页面自动展示。
/// </summary>
[McpServerToolType]
public sealed class BaihuaLocalModelTools
{
    private readonly LocalModelRegistryService _registry;
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptions.Web;

    public BaihuaLocalModelTools(LocalModelRegistryService registry)
    {
        _registry = registry;
    }

    [McpServerTool(Name = "baihua_local_model_register"), Description("注册或更新一个本地大模型到百花注册表（幂等，按 tool+model_id 去重）。tool 为推理后端类型（如 oms/llama.cpp/vllm/ollama），model_id 为模型标识，display_name 为展示名，endpoint 为推理服务地址（如 http://localhost:8000），usage 可选（chat/embedding/vision），registered_by 可选（登记人/agent 名）。")]
    public async Task<string> Register(
        string tool, string model_id, string display_name, string endpoint,
        string? parameter_size = null, string? quantization = null, string? usage = null,
        long? size_bytes = null, string? capabilities = null, string? notes = null,
        string? registered_by = null)
    {
        try
        {
            var entry = await _registry.UpsertAsync(
                tool, model_id, display_name, endpoint,
                parameter_size, quantization, usage, size_bytes, capabilities, notes,
                registered_by ?? "");
            return JsonSerializer.Serialize(new { ok = true, entry }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_local_model_list"), Description("列出百花已注册的本地大模型。tool 可选筛选后端类型（如 oms/llama.cpp/vllm/ollama），留空返回全部。")]
    public async Task<string> List(string? tool = null)
    {
        try
        {
            var models = await _registry.ListAsync(tool);
            return JsonSerializer.Serialize(new { models, total = models.Count }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }

    [McpServerTool(Name = "baihua_local_model_unregister"), Description("从百花注册表注销一个本地大模型（按 tool+model_id）。")]
    public async Task<string> Unregister(string tool, string model_id)
    {
        try
        {
            var removed = await _registry.RemoveAsync(tool, model_id);
            return JsonSerializer.Serialize(new { ok = true, removed }, JsonOpts);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, JsonOpts);
        }
    }
}
