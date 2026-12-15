# 公司记账第二轮评审（基线 `e11892d`）

> 日期：2026-12-16　范围：`486a683..e11892d`（S1–S8 修复 `34b0ffd`、家庭记账 MCP `bbd205e`/`1f8fcf3`、电子发票原件与半自动转记账 I13 `52ef6e2`、电子发票 MCP I14 `e11892d`）
> 验证：`dotnet test tests/Baihua.Family.Tests --filter "FullyQualifiedName~Company|FullyQualifiedName~Mcp"` → **236 通过 / 0 失败**
> 判定：**S1–S8 八条修复全部核对无误**；核心算钱逻辑本轮未发现新错误。新增代码发现 **2 条应修（1 条会静默丢关联/复活作废票，1 条并发重放会多建流水）**、4 条重要问题、6 条低危。
> 编号说明：S9/S10 是"本轮应修"，A 为重要但不阻塞，B 为低危；`13103fa` 那批仍是 `COMPANY_ACCOUNTING_REVIEW_2026-12-15.md` 的 S1–S8，本文不重复。

每条给出「位置 / 现状 / 后果 / 建议修法 / 验收」，可直接按条执行。行号基于 `e11892d`，改动后需按符号重新定位。

---

## S9（数据一致性，优先修）：列表行操作后编辑表单不刷新，保存会覆盖刚建立的关联、把作废票复活

**位置**：

- `services/Baihua.Web/Components/CompanyAccounting/CompanyInvoicesTab.razor`
  - `ToggleVoidAsync` L1370–1390
  - `LinkSuggestionAsync` L1614–1647
  - `ConvertAndCreateTransactionAsync` L1649–1688
  - 对照 `ConfirmDeleteAsync` L1394–1413 —— **这里已经做了** `if (_editingId == id) ResetForm();`
- `services/Baihua.Modules.Family/Services/CompanyAccounting/CompanyAccountingService.Invoices.cs:163`
  - `entity.TransactionId = normalized.TransactionId;`（无条件赋值，前端传 `null` 就是解绑）
  - `entity.Status = normalized.Status;`（同理）

**现状**：三个行级操作成功后只调 `LoadAllAsync()` 刷新列表，**不动编辑表单的 `_form*` 状态**。而"编辑"与"作废/转记账"是列表同一行的两个按钮，表单停在编辑态时完全可以点另一个：

1. 点票 A 的「编辑」→ 上方表单载入 A（`_editingId = A`、`_formStatus = valid`、`_formTransactionId = ""`）；
2. 再点 A 那一行的「作废」→ 列表里 A 变灰（作废成功）；
3. 此时点表单的「保存」→ `request.Status = "valid"`、`request.TransactionId = null` → `UpdateInvoiceAsync` 原样写回 → **A 被复活成有效票**。

转记账同理：编辑 A → 点 A 行「转记账」→ 一键创建流水或关联建议（A 有了 `TransactionId`）→ 回到表单「保存」→ `TransactionId = null` 写回 → **刚建立的关联被清空**。流水本身还在，但变成"没有任何发票关联"，并且它是 `RequiresInvoice = true` 的收入/支出流水，于是重新落进「待开票收入 / 缺成本票」清单。

**后果**：一次误点就静默丢关联、复活作废票，界面没有任何提示；后续税费估算会按"未开票收入"重新计一遍税，账实不符且很难事后发现。

**建议修法**（最小改动）：

```csharp
// ToggleVoidAsync / LinkSuggestionAsync / ConvertAndCreateTransactionAsync 成功后
if (_editingId == invoice.Id) ResetForm();
```

更稳的做法是让 `LoadAllAsync()` 之后按 `_editingId` 从 `_invoices` 回填表单（`StartEdit(found)`），这样任何来源的变更都不会被旧表单覆盖：

```csharp
private void SyncFormWith(string? dirtyInvoiceId = null)
{
    if (!_editingId.HasValue) return;
    if (dirtyInvoiceId == _editingId) { ResetForm(); return; }
    var fresh = _invoices.FirstOrDefault(i => i.Id == _editingId.Value);
    if (fresh != null) StartEdit(fresh);
}
```

顺带：`RefreshAsync` / `ApplyFiltersAsync` 同样不会重载表单，可一并走这条路。

**验收**：

1. 编辑票 A → 点 A 行「作废」→ 点表单「保存」→ 票 A 仍是作废，`Status` 不回弹。
2. 编辑票 A（未关联）→ 点 A 行「转记账」→ 创建流水 → 点表单「保存」→ A 仍关联那条流水，待票清单不出现该笔。
3. 保持原有用例：删除正在编辑的票后表单复位。

---

## S10（并发/幂等）：一键转记账没有原子保护，并发或重放会多建流水

**位置**：

- `services/Baihua.Modules.Family/Services/CompanyAccounting/CompanyAccountingService.Conversion.cs` L112–179
  - 校验 L121–126（读 `invoice.TransactionId`）
  - 插入 + 写回 L171–174（`db.CompanyTransactions.Add` → `invoice.TransactionId = ...` → 一次 `SaveChangesAsync`）
- MCP 入口 `services/Baihua.Modules.Family/Services/Mcp/BaihuaCompanyTools.cs:327–426`（`confirm=true` 直接调用，无幂等键）

**现状**：整个流程是"读 → 判断未关联 → 插流水 → 写回"，**没有行版本、没有条件更新、也没有事务**。两个并发请求都会在 L123 读到 `TransactionId == null` 而通过校验，各自插入一条流水。

**后果**：

- 双击（`_convertBusy` 只能挡住同一个渲染实例，多标签页无效）；
- MCP 侧 `confirm=true` 被重试（模型重试是常态，工具本身没有幂等标记）——

每次都能多插一条流水；`invoice.TransactionId` 被后写者覆盖，先插入的那条流水成为孤儿（`RequiresInvoice = true`，金额重复计入收支并进入待票清单）。第三条路径是 WebUI 与 MCP 同时操作同一张票。

**建议修法**：把"占位"做成条件更新，靠受影响行数判定唯一赢家：

```csharp
var txnId = txEntity.Id;
await using var tx = await db.Database.BeginTransactionAsync(ct);
db.CompanyTransactions.Add(txEntity);
await db.SaveChangesAsync(ct);                       // 先落流水

var affected = await db.CompanyInvoices
    .Where(i => i.Id == invoiceId && i.BookId == book.Id && i.TransactionId == null)
    .ExecuteUpdateAsync(s => s
        .SetProperty(i => i.TransactionId, txnId)
        .SetProperty(i => i.UpdatedAt, now), ct);

if (affected != 1)
{
    await tx.RollbackAsync(ct);                      // 有人抢先关联了：撤销这条新流水
    throw new ArgumentException("该发票已关联流水，不能重复转记账");
}
await tx.CommitAsync(ct);
```

（顺序反过来"先条件更新发票再插流水"也可，`affected==0` 时同样回滚。）

MCP 侧建议补一层幂等：`confirm=true` 时若发现已关联，返回 `ok=true, alreadyLinked=true` 而不是报错，避免模型反复重试。

**验收**：

1. `Task.WhenAll` 并发两个 `CreateTransactionFromInvoiceAsync(同一张票)` → 恰好一个成功，`CompanyTransactions` 只 +1，发票指向胜出的那条。
2. MCP 连调两次 `baihua_company_convert_invoice_to_transaction(confirm=true)` → 第二次不新增流水。
3. 回滚路径：注入冲突后，新插入的流水不残留。

---

## A1（识别可用性）：XML / OFD 也被 8MB 上限挡住，报错却说"图片过大"

**位置**：`services/Baihua.Modules.Family/Services/CompanyAccounting/CompanyInvoiceOcrService.cs`

- L16 `public const int MaxImageBytes = 8 * 1024 * 1024;`
- L140–141、L152–153 `throw new ArgumentException("图片过大（最多 8 MB）");`

**现状**：上传原件允许 20MB（`CompanyInvoiceFileTypes.MaxAttachmentBytes`），识别路径统一先过 `MaxImageBytes`(8MB)，且文案固定为"图片过大"。文档 §7.12 / §7.13 写的也是"≤ 8 MB"，所以**实现与文档一致**，但对用户是硬伤：一张内嵌扫描影像的 12MB OFD（还能存下来）点"识别"直接报"图片过大（最多 8 MB）"——用户手里明明是 PDF 风格的单据，不是图片。结构化解析 XML/OFD 不占视觉模型显存，8MB 这个阈值没有技术必要。

**建议修法**：

- XML / OFD 走独立上限（建议与附件一致 20MB，或单独常量 `MaxStructuredBytes`）；
- 错误文案按实际类型区分：图片"图片过大（最多 8 MB）"、结构化文档"文件过大（最多 20 MB）"；
- `OnOcrFileSelectedAsync`（`CompanyInvoicesTab.razor:1072`）里的前端 `MaxOcrBytes` 同步分类型判断，否则用户会在前端就被挡。

**验收**：

1. 10MB XML / OFD → 识别成功并返回字段。
2. 10MB PNG → 提示"图片过大（最多 8 MB）"。
3. 25MB OFD → 提示"文件过大（最多 20 MB）"（不出现"图片"字样）。

---

## A2（性能）：MCP 每次按 id 取发票都全表加载

**位置**：`services/Baihua.Modules.Family/Services/Mcp/BaihuaCompanyTools.cs:511–516`

```csharp
private async Task<CompanyInvoiceDto> GetInvoiceOrThrowAsync(Guid invoiceId, CancellationToken ct)
{
    var invoices = await _company.GetInvoicesAsync(ct: ct);      // 无任何过滤
    return invoices.FirstOrDefault(i => i.Id == invoiceId) ?? throw new KeyNotFoundException("发票不存在");
}
```

`GetInvoicesAsync` 会全量查询发票，再经 `MapInvoicesAsync` 对每条关联流水做一次批量查询和字符串拼接，**最后只取一条**。

**影响**：`baihua_company_invoice_attachment`、`upload_invoice_attachment`、`delete_invoice_attachment`、`invoice_transaction_suggestions`、`convert_invoice_to_transaction`、`recognize_invoice` 六个工具每次调用都全表加载。发票数量按线性增长：几百张票时单次调用已需数十至上百毫秒并临时占用数 MB，票越多越慢，而操作本身只需一行。

**建议修法**：`CompanyAccountingService` 增 `GetInvoiceAsync(Guid id, CancellationToken ct)`（`Where(i => i.Id == id && i.BookId == book.Id)` + `MapInvoicesAsync` 单条），MCP 改调它；`GetInvoicesAsync` 保持列表语义。

**验收**：构造 1000 张票的测试数据，`baihua_company_invoice_attachment` 的响应时间与票数无关（可用 EF 查询计数断言只发 2 条 SQL）。

---

## A3（大附件卡顿）：20MB 附件整段 base64 走 Blazor SignalR

**位置**：`CompanyInvoicesTab.razor`

- `PreviewAttachmentAsync` L1449–1492（`ReadAllBytesAsync` 到服务端内存）
- `CreateBlobUrlAsync` L1494–1505（`Convert.ToBase64String` → `JSRuntime.InvokeAsync("createBlobUrl", ...)`）
- `DownloadAttachmentAsync` L1521–1535 / `DownloadBytesAsync` L1537–1541（同路径）

**现状**：读取原件 → 服务端 20MB `byte[]` → 27MB base64 字符串 → 经 SignalR（WebSocket）送到浏览器 → 浏览器 `atob` 还原。Blazor Server 的 `MaximumReceiveMessageSize`（默认 32KB）只限制**客户端→服务端**，所以不会报错，但服务端→客户端这一路没有大小保护。

**后果**：20MB PDF 预览/下载时峰值约 20MB（服务端）+ 27MB（字符串）+ 20MB（blob），浏览器主线程同步解码，实测类操作典型的 2~5 秒卡顿；多开标签页内存翻倍。用户在"预览发票"上感知就是"点半天没反应"。

**建议修法**（二选一，推荐第一条）：

1. 附件改走 HTTP 直出：新增 `GET /api/company-accounting/invoices/{id}/attachment?token=<一次性签名>`（或复用现有鉴权 Cookie），前端 `<iframe src>` / `<a download href>` 直接消费，服务端 `FileStreamResult`；
2. 快速止血：按 `AttachmentSizeBytes` 分档——≤ 5MB 走现有 blob 预览，> 5MB 只给「下载」并按需流式，不内联预览，并明确提示"文件较大，已提供下载"。

**验收**：20MB PDF 点「预览」首帧 < 1s，服务端内存无明显上涨；5MB 以下图片预览行为不变。

---

## A4（恢复原子性）：公司记账 6 表分 6 次提交，中途失败留半恢复

**位置**：`services/Baihua.Modules.Family/Services/Core/RestoreService.cs:285–349`（`RestoreCompanyDatabaseAsync`）

**现状**：`overwrite` 清空后，按 books → tax settings → accounts → categories → transactions → invoices 顺序，**每张表一次 `SaveChangesAsync`**（L301/308/319/330/337/348）。

**后果**：磁盘满、唯一约束（`CompanyInvoices(BookId, Direction, Number)`）、取消令牌、进程被杀，任一环节中断都会留下"账套/账户/分类已覆盖、流水和发票还是旧的"或"流水已进、发票没进"的半恢复状态；外层 `RestoreFullAsync` 只回 `Success=false` + "数据库恢复失败"，用户以为什么都没变，实际公司记账已经被部分改写。此前 6 张表不在备份里，这个问题是 I13 引入的新面。

**建议修法**：

- 用一次事务包住 6 张表的插入：`await using var tx = await familyDb.Database.BeginTransactionAsync(ct);` … 最后一次 `SaveChangesAsync` + `CommitAsync`（SQLite 单库支持）；
- 或失败时按已插入的 Id 反向清理；
- `FullRestoreResult` 里带上明细（"公司记账：账套 1 / 账户 4 / 流水 128 / 发票 36 / 附件 12"），让用户能判断是否真的恢复到位。

**验收**：注入在第 3 步（accounts）抛异常 → 恢复失败后公司记账各表与恢复前逐行一致；正常恢复后明细条数与备份一致。

---

## B 类（低危 / 体验）

| 编号 | 位置 | 问题 | 建议 |
|---|---|---|---|
| B1 | `CompanyInvoicesTab.razor:807` `_formDate`、`:811` `_formTaxRate`、`:857` `_convertDate` | 都是非空类型（`DateTime` / `decimal`），markup L615 用 `<input type="date" @bind="_convertDate">`。用户把日期/税率输入框清空时绑定转换失败，模型不更新：浏览器显示空、下次重渲染又回弹旧值，等于"清空无效"；`ConvertAndCreateTransactionAsync:1660` 的 `Date = _convertDate == default ? null : _convertDate` 因此是死代码 | 改 `DateTime?` / `decimal?`，与 S4 的 `_year` 同一修法；`Date` 直接传 nullable |
| B2 | `BaihuaCompanyTools.cs:158–182` | `baihua_company_invoice_attachment` 的 `save_path` 允许任意绝对路径，并自动 `Directory.CreateDirectory`，MCP 调用方（模型）可把原件写到服务机任意位置 | 限定在 `BaihuaPaths.Home` 子树；或至少拒绝系统目录（`System32`、Windows、用户 `.ssh` 等） |
| B3 | `BaihuaCompanyTools.cs:465–470` | `baihua_company_recognize_invoice` 的 `direction` 只判空串：传 `进项` / `Input` 会被当成销项，返回的"对方"取的是购买方且不报错 | 复用 `CompanyInvoiceDirections` 归一化，非法值返回明确错误 |
| B4 | `BaihuaMcpTools.cs:197–227` | 家庭记账 `baihua_budget_add_transaction` 的日期只校验"能否解析"，`0001-01-01` / `9999-12-31` 会写入并污染月度/年度汇总；公司记账有 `2000..2100` 校验（`Service.Invoices.cs:211`） | 补同样的范围校验；`BudgetListTransactions:174` 全量读 JSON 再内存过滤，记录上万条后会变慢（可接受，标注即可） |
| B5 | `CompanyInvoiceFileTypes.cs:183–186` | OFD 逐条目 `stream.CopyTo(ms)` 只靠 `entry.Length` 做总量控制，伪造 ZIP 头部长度可绕开，解压仍是无上限的内存分配 | `CopyTo` 改为手动计数（单条目 ≤ 24MB、总量 ≤ 24MB）后 break |
| B6 | `BaihuaCompanyTools.cs:493` / `BaihuaMcpTools.cs:229` | `TryParseDateArg` 两份完全相同的实现 | 上移到 `Baihua.Core` 共用，避免以后只改一处 |

---

## 已复核确认不是 bug（勿误改）

1. **S1–S8 八条修复全部正确**：CSV 配对列占位符按 0、单列占位符报"为空或为 0"；`SuggestRequiresInvoice` 上移 Contracts 且 `LedgerTab` 加 `@bind:after` + `_requiresInvoiceTouched`（编辑时不再覆盖原值）；一般纳税人 `otherSales` 含未开票收入并补了自行申报提示；发票页签年份 `<select>` + `int?`（空=全部年份）；账户重名统一 409；发票页签流水查询带 `limit`（`TransactionLinkOptionLimit = 200`）并新增已关联流水兜底选项；MCP `list_transactions` 允许单传 `month`；`SortOrder` 改 `int?`（Create `?? 0`、Update `HasValue`）。
2. **附件存储质量**：临时文件 → `File.Move` 原子改名；DB 保存失败删新文件；替换成功后删旧文件；`DeleteAttachmentFile` 幂等（文件不存在不报错）；删除发票时联动删原件。
3. **路径安全**：`CompanyAccountingStorage.IsValidStoredName` 过滤 `/ \ ..` 与非法字符，`ResolveAttachmentPath` 用 `Path.GetFullPath` + `StartsWith(root + sep)` 二次校验；存储名由服务端 GUID 生成。
4. **类型检测按内容而非扩展名**：PDF/JPEG/PNG/WebP/GIF 魔术字节、ZIP→OFD（要求 `.ofd` 扩展名或包内 `OFD.xml`）、XML（BOM/前导空白 + `<?xml` / `<e` / `<发票`）；XML 解析 `DtdProcessing.Prohibit` + `MaxCharactersInDocument` / `MaxCharactersFromEntities`。
5. **备份/恢复附件**：备份导出 6 张表 + `company-accounting/attachments/`；恢复只还原 DB 引用的附件、`overwrite` 时先清空目标目录、旧备份（无 `company_*.json`）完全不动现有公司数据。
6. **发票更新不携带附件字段**（附件单独上传/删除），保存发票不会误删原件；表单保存附件失败时保持编辑态并保留待上传文件（`SaveAsync:1322–1345`），避免重复建票。
7. **建议列表排除"已被有效同向发票关联的流水"**：文档 §7.13 L360 已写明，属设计选择（一张流水只建议给一张票），不要改成"不排除"。
8. **数电票 `InvoiceType=02` 未映射到 `Kind`** 时回落 `general` 且 `KindRecognized=false`，前端因此不覆盖票种——普通发票语义本来就对，无需额外处理。
9. **测试基线**：`382` 个测试中有 `236` 条命中 Company/Mcp 过滤集，全绿。

---

## 修复顺序

`S9 → S10 → A4 → A1 → A2 → A3 → B1…B6`

- S9 是纯前端状态同步，改完立刻可验；
- S10 与 A4 都在服务层且都涉及事务，建议一起做（同一套 `BeginTransactionAsync` 写法）；
- A1 只动阈值与文案，A2 只加一个查询方法，风险最低；
- A3 若暂时不想加 HTTP 端点，先按大小分档止血。

## 验证命令

```powershell
dotnet build services/BaiHua.slnx -c Release
dotnet test tests/Baihua.Family.Tests/Baihua.Family.Tests.csproj --filter "FullyQualifiedName~Company|FullyQualifiedName~Mcp"
pwsh scripts/check-webui-colors.ps1          # 改了 .razor 必须跑
node .gitnexus/run.cjs detect-changes --scope all --repo .
```
