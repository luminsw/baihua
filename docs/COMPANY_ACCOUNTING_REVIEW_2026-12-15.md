# 公司记账代码评审（基线 `13103fa`）

> 日期：2026-12-15　范围：`CompanyAccountingService`（6 个 partial）/ `BankStatementCsvParser` / `CompanyTaxCalculator` / `CompanyInvoiceOcrService` / 控制器 / Contracts / 实体与建表补列 / WebUI 五个页签 / `BaihuaCompanyTools`（MCP）
> 验证：`dotnet test tests/Baihua.Family.Tests --filter "FullyQualifiedName~Company"` → **155 通过 / 0 失败**
> 判定：未发现算错钱的核心逻辑缺陷；**有 1 处会丢数据的导入 bug**、1 处待办失真、1 处口径自相矛盾，其余为状态码/UI 健壮性/性能问题。按 S1 → S2 → S3 顺序修，S4~S8 可一并处理。
> 处理状态：**S1–S8 已全部修复**（2026-12-15），回归测试 157 通过 / 0 失败；处理决定与口径同步见 `docs/COMPANY_ACCOUNTING.md` §14。

本文每条都给出「位置 / 现状 / 后果 / 建议修法 / 验收」，可直接按条执行。行号基于 `13103fa`，改动后需按符号重新定位。

---

## S1（数据丢失，优先修）：CSV 导入把「-」占位符判为错误行，整笔流水丢失

**位置**：`services/Baihua.Modules.Family/Services/CompanyAccounting/BankStatementCsvParser.cs`

- `ParseRow` 配对列分支 L438–447：收入/支出格只要非空就必须能解析成数字，否则整行返回 `Error`。
- `TryParseAmount` L589–621：`-`、`—`、`－`、`/` 全部解析失败（`-` 会被剥成空串后 `return false`）。

```csharp
if (!string.IsNullOrWhiteSpace(incomeRaw) && !TryParseAmount(incomeRaw, out income))
{
    error = $"收入金额无法识别：{incomeRaw}";
    return RowOutcome.Error;          // ← 整行丢弃，另一列的金额也跟着丢
}
```

**现状/后果**：不少网银与支付平台导出用「-」表示该方向无金额，例如 `交易日期,借方,贷方,余额` 下的 `2026-01-05,-,100.00,200.00`。当前这行会变成错误行 `收入金额无法识别：-`，**本该入账的 100 元直接丢失**；错误只是列在预览里，不阻塞提交，很容易被忽略。单列金额分支（L471–475）同理。

**建议修法**：

```csharp
// 新增：占位符（表示该方向无金额）集合
private static bool IsPlaceholderAmount(string raw)
    => raw.Trim() is "-" or "—" or "–" or "－" or "/" or "／" or "N/A" or "n/a" or "无";
```

- 配对列：`incomeRaw`/`expenseRaw` 非空但 `IsPlaceholderAmount` 为真时按 `0` 处理（不报错）；两边都是占位/空仍走现有「金额为空或为 0」判断。
- 单列金额：占位符应报 `金额为空或为 0`（而不是"无法识别"），或直接 `Skip`；不要当成 0 继续走。
- 顺带：`TryParseAmount` 可把剥离符号后的空串统一视为失败，保持现状即可。

**验收**（`tests/Baihua.Family.Tests/Services/CompanyAccountingCsvParserTests.cs` 加用例）：

1. 表头 `交易日期,借方,贷方,余额`，数据 `2026-01-05,-,100.00,200.00` → `Rows.Count == 1`、`Type == income`、`Amount == 100`、`Errors.Count == 0`。
2. 同上但 `—`、`/` 各测一次；反向（收入有值、支出为 `-`）一次。
3. 保持原有「两边都有金额 → 报错」用例仍通过。

---

## S2（待办失真）：手工记账时「分类」不联动「需开票/需收票」

**位置**：

- `services/Baihua.Web/Components/CompanyAccounting/CompanyLedgerTab.razor`
  - L643 `_formRequiresInvoice = true;`（初始值）
  - L785–794 `SetFormType`：切类型时重置为 `true`
  - L829–843 `ResetForm`：重置为 `true`
  - L133–140 分类 `<select>` 只 `@bind="_formCategory"`，无 `@bind:after`
- 对照：导入路径 `CompanyAccountingService.Import.cs:51` 用 `BankStatementCsvParser.SuggestRequiresInvoice(category)` 自动置 false。

**现状/后果**：手工记「利息收入」「银行手续费」「税费」「工资社保」时，`RequiresInvoice` 仍是 `true`，于是利息收入进「待开票收入」、手续费/税费进「缺成本票」，而这些票本来就不存在，清单永远清不掉，只能逐条手动取消勾选。导入同一笔却会自动取消，两条路径行为不一致。

**建议修法**：

1. 把 `SuggestRequiresInvoice` 从 `BankStatementCsvParser`（Family 服务层）上移到 `services/Baihua.Contracts/CompanyAccounting/CompanyAccountingCategories.cs`，例如 `CompanyAccountingCategories.SuggestRequiresInvoice(string category)`；服务端解析器改为调用它（保持导出方法签名可保留一行转发，避免测试断链）。
2. Web 页签分类下拉加 `@bind:after="OnCategoryChanged"`：

```csharp
private void OnCategoryChanged()
{
    var category = _formCategory == CustomCategorySentinel ? _formCustomCategory : _formCategory;
    if (!string.IsNullOrWhiteSpace(category))
        _formRequiresInvoice = CompanyAccountingCategories.SuggestRequiresInvoice(category);
}
```

3. 自定义分类输入框失焦也可调用同一方法。
4. 不要覆盖用户已手动勾选的情况之外的场景（表单内顺序天然是"先选分类、再看到勾选框"，总覆盖可接受；如需更稳，可在 `SetFormType`/`ResetForm` 之外记录 `_requiresInvoiceTouched`）。

**验收**：

- Contracts 单测：`SuggestRequiresInvoice` 对 `利息收入/银行手续费/税费/工资社保` 为 false，其余为 true，`内部转账` 为 false。
- 手测：新建流水 → 选「利息收入」→ 勾选框自动取消；切回「主营业务收入」→ 自动勾选；用户手动改动后不再被覆盖（若实现了 touched 逻辑）。

---

## S3（口径自相矛盾）：一般纳税人「其他销售额」把未开票收入按小规模征收率折算并入

**位置**：`services/Baihua.Modules.Family/Services/CompanyAccounting/CompanyTaxCalculator.cs:40–48`

```csharp
var uninvoicedExTax = vatRate == 0m ? uninvoicedIncome : RoundMoney(uninvoicedIncome / (1m + vatRate));
var otherSales = RoundMoney(invoicedOther + uninvoicedExTax);   // ← 一般纳税人也并入
var totalSales = RoundMoney(special + otherSales);
```

**现状/后果**：`VatRate` 是「小规模征收率」（默认 0.01，校验文案见 `CompanyAccountingService.cs:261`）。一般纳税人下销项税额只取发票（L54–58），说明里也写明「未开票收入未计入一般纳税人销项税额」；但「其他销售额 / 不含税销售额」卡片仍把这笔钱按 `/1.01` 折算进去（`CompanyTaxTab.razor:94–99` 无条件展示）。同一屏出现「销售额含 10 万未开票」与「销项税额里 0」，口径互相打脸，且金额被高估（应按 6%/13% 或不计入）。

**建议修法**：

- `isGeneral` 时 `otherSales = invoicedOther`、`totalSales = special + invoicedOther`，未开票只出现在 `UninvoicedIncome / UninvoicedSalesExTax` 两张卡；
- `BuildNotes` 增加一条：一般纳税人未开票收入未计入销项税额，若已收款未开票请按适用税率（6%/13% 等）另行申报；
- 小规模逻辑完全不动（免征额判断依赖 `totalSales` 含未开票，必须保持）。

**验收**：新增单测 `general + 普票不含税 100000 + 未开票 10100`：`OtherSales == 100000`、`UninvoicedSalesExTax == 10000`、`TotalSales == 100000`（或按所选方案断言）、`VatPayable == OutputTax - DeductibleInputTax`；跑 `--filter Company` 确认 155 个既有用例不回归（重点看小规模免征额边界用例）。

---

## S4（UI 报错）：发票页签年份可被清空为 0，直接 400「加载失败」

**位置**：

- `services/Baihua.Web/Components/CompanyAccounting/CompanyInvoicesTab.razor:277` `<input type="number" min="2000" max="2100" @bind="_year" />`（`_year` 为 `int`）
- L583–585 原样传 `_year`；`Services/CompanyAccountingService.Invoices.cs:19` 对 `year < 2000` 抛 `ArgumentException`

**现状/后果**：清空输入框时 Blazor 把 `int` 绑成 0，查询返回 400，页面显示「加载失败: 年份超出合理范围」；且年份没有「全部年份」选项，只能逐年在 2000–2100 之间填。

**建议修法**（二选一，推荐 A）：

- A：`_year` 改为 `int?`，`LoadInvoicesCoreAsync` 传 `_year`（为空即不筛年份）；同时给「全部年份」留出空选项。注意 `OnInitializedAsync` 默认 `DateTime.Today.Year`。
- B：保留 `int`，读取前规范化 `if (_year is < 2000 or > 2100) _year = DateTime.Today.Year;`，并在 UI 上禁止清空（`@bind:event="onchange"` + 校验提示）。

**验收**：手测清空年份 → 列表显示全部年份或回落到今年，不再出现「加载失败」；`_quarter == 0` 的「全部季度」行为不变。

---

## S5（API 一致性）：账户重名一个返回 400、一个返回 409

**位置**：`CompanyAccountingService.cs`

- L308–309（`CreateAccountAsync`）：`if (exists) throw new ArgumentException("账户名称已存在");` → 400
- L361–363（`UpdateAccountAsync`）：`throw new CompanyConflictException($"账户名称已存在：{name}")` → 409

**建议修法**：`CreateAccountAsync` 改为 `throw new CompanyConflictException($"账户名称已存在：{name}")`，与唯一索引兜底分支（L338–342）保持一致。控制器 catch 顺序无需调整（`CompanyConflictException` 不继承 `ArgumentException`）。

**验收**：单测断言重名创建抛 `CompanyConflictException`；手测 REST 返回 409。

---

## S6（性能）：发票页签每次刷新都拉全量流水

**位置**：`CompanyInvoicesTab.razor:571–580`

```csharp
var transactionsTask = ApiService.GetCompanyTransactionsAsync();   // 不带期间/上限
```

**现状/后果**：只为「关联流水」下拉，但由于没有年份和条数上限，数据量上来后每次进页签、每次保存都要全量加载并渲染上千个 `<option>`。

**建议修法**（任一）：

- 按年拉取 `GetCompanyTransactionsAsync(_year)`；
- 给 `GetTransactionsAsync` 增加 `limit` 参数（服务层 `Take`），下拉只取最近 N（如 200）条 + 关键词搜索；
- 保留"已选中流水"兜底：若某发票的 `TransactionId` 不在当前列表里，单独显示一条文本（从发票侧已有信息拼），避免编辑时丢失关联。

**验收**：手测 5000 条流水时页签打开耗时明显下降；编辑已关联发票不会丢 `TransactionId`。

---

## S7（文档与实现不一致，低危）

`services/Baihua.Modules.Family/Services/Mcp/BaihuaCompanyTools.cs:43,50–51` 的工具描述仍写「传 month 时须同时传 year」并显式报错，而 `GetTransactionsAsync`（`CompanyAccountingService.Transactions.cs:17–22`）已支持只给月份（按当年）。

**修法**：删除该前置校验，描述改为「month 可单独传，默认按当年」。**验收**：MCP 调用 `list_transactions(month: 3)` 返回当年 3 月数据。

---

## S8（很低）：`SortOrder` 永远改不回 0

`CompanyAccountingService.cs:369` `if (req.SortOrder > 0) entity.SortOrder = req.SortOrder;`，0 被当作"未指定"。当前 UI 未暴露排序编辑，影响仅限 API 调用方。

**修法**（可延后）：DTO 改 `int? SortOrder`，null 表示不改，0 合法。**验收**：传 0 后 `SortOrder` 变为 0。

---

## 属于设计、确认不是 bug（避免误改）

1. **跨季度开票**：`GetTaxEstimateAsync` 的 `linkedOutputTxIds` 取全账套有效销项票（不按季度过滤），Q1 收款、Q2 开票时这笔收入记到 Q2 的销项销售额，Q1 不计未开票。这是 §7.5 的既定口径。
2. **弱关联**：一笔收入流水挂了任意一张有效销项票即整笔不算未开票，不按金额分摊；一笔流水可挂多张票、一张票最多挂一笔流水。
3. **`TotalPayable` 混合口径**：本季增值税 + 附加税 + **年初至季末累计**所得税，文档已注明；如需更直观，可在页签把「所得税（年度累计）」标注加重，但不要擅自改成单季口径。
4. **待票清单不限期间**：`ComputePendingInvoicesAsync` 扫全量状态为「需票」的流水，符合"待办不设期限"的产品意图。

---

## 修复顺序与命令

```powershell
# 1. 修完逐条跑（先 S1/S2/S3，再 S4~S8）
dotnet test tests\Baihua.Family.Tests\Baihua.Family.Tests.csproj --filter "FullyQualifiedName~Company"
# 2. 全量回归（推送前必须）
dotnet build services\BaiHua.slnx -c Release
# 3. 提交前按仓库规则做图变更分析
node .gitnexus\run.cjs detect-changes --scope all --repo .
```

S1 涉及解析器纯函数，改完建议同时补一条「真实招行/微信样例」的黄金用例；S3 改的是纯函数，必须补表驱动单测再动代码。
