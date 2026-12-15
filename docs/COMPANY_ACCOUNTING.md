# 一人公司记账需求文档

> 状态：需求定稿，待逐项实现　日期：2026-12-15
> 范围：`Baihua.Data` / `Baihua.Contracts` / `Baihua.Modules.Family` / `Baihua.Web` / 内置 MCP
> 结论先行：在现有家庭记账旁边新增一套**面向一人有限责任公司 / 个人独资 / 个体户**的独立账本：
> 公私分开记（含股东垫付）、发票与流水对得上、季度税费可估算、数据能导给代账会计、AI 助手可通过 MCP 查账记账。
> 家庭记账的数据、接口、页面保持原样，两套账互不混合。

---

## 一、背景与目标

现状只有家庭记账：`FamilyBudgetService`（`$BAIHUA_HOME/budget/transactions.json` 单文件 JSON）+ `/api/budget/*` + `/family-budget` 页面。
它的模型是「收支 + 分类」，够家庭日常，但装不下公司经营真正需要的东西：发票（销项/进项、专票/普票）、
对公账户与股东个人垫付、税务口径、给会计的导出、按季度看账。

目标用户：一人公司老板（一人有限责任公司、个人独资企业、个体工商户），自己记账或把原始数据交给代账会计。

按可验收的结果说，目标只有五条：

1. 几秒记一笔公司收支，能区分对公账户 / 支付宝微信 / 现金 / 个人垫付；
2. 能回答「这季度开了多少票、收了多少进项票、哪些收入还没开票、哪些支出缺成本票」；
3. 能给出**标明口径与参数**的季度税费估算（增值税 / 附加税 / 所得税），不冒充申报结果；
4. 一键导出流水、发票 CSV，直接交给代账会计；
5. 不离开 DSH 也能查公司账、记一笔（MCP 工具）。

---

## 二、与家庭记账的边界

| 维度 | 家庭记账（现有，不改） | 公司记账（新增） |
|---|---|---|
| 用途 | 家庭日常收支 | 公司经营账 |
| 存储 | `budget/transactions.json` | SQLite（`FamilyDbContext` 新表，随现有单库） |
| 金额 | 收支金额 | 实际收付的含税金额 + 发票的不含税/税额拆分 |
| 账户 | 无 | 对公银行 / 支付宝 / 微信 / 现金 / 个人垫付，含期初余额 |
| 发票 | 无 | 销项 / 进项，专票 / 普票，作废 / 红冲，关联流水 |
| 税务 | 无 | 增值税 + 附加税 + 所得税估算（参数可配） |
| 导出 | 无 | 流水 CSV / 发票 CSV（UTF-8 BOM） |
| 代码 | `FamilyBudgetService` / `BudgetController` | `CompanyAccountingService` / `CompanyAccountingController` |
| 路由 | `/api/budget` | `/api/company-accounting` |
| 页面 | `/family-budget` | `/company-accounting` |
| 数据 | 不迁移、不改动、不复用 | 独立表、独立分类（企业科目） |

硬约束：**不修改家庭记账的任何数据文件与接口**；公司账的所有读写只落在自己的表里。

---

## 三、典型场景

1. **客户打款、下月才开票**：对公户收到 5 万，记收入（默认需开票）→ 概览「待开票收入」出现这笔；下月登记销项发票并关联这笔流水 → 待办消失，季度税务估算计入销项。
2. **老板个人支付宝替公司垫付**：用个人支付宝付云服务器 2,000，记支出、账户选「个人垫付」→ 账户余额变为 -2,000（公司欠老板）；公司报销时记一笔对公户 → 个人垫付的**内部转账**，不重复计入支出。
3. **季度税前盘点**：选季度 Q4，查看收入/支出/结余、分类占比、待开票与缺成本票金额；税务页签展示本季增值税、附加税、年度所得税估算与全部计算参数（含「估算，不构成申报依据」提示）。
4. **给代账会计交数据**：一键导出本季流水 CSV、发票 CSV，Excel 直接打开不乱码。
5. **在 DSH 里问账**：问「这个季度公司赚了多少、大概要交多少税」，MCP 工具返回汇总与税费估算；说「记一笔 2,000 的云服务支出」时通过写工具落一笔流水。

---

## 四、设计原则

1. **单账本、现金口径优先**。流水 = 实际发生的资金收付；不做复式记账、凭证、科目余额表。
2. **能算的不许让模型猜**。汇总、账户余额、待办、税费全部由后端算出（纯函数优先）；AI/MCP 只读结果或写入原始记录。
3. **税率、免征额、优惠全是参数，不写死**。政策有期限、地区有差异；界面上贴着结果展示每一个参数。
4. **估算不冒充申报**。所有税费结论带「估算」标记与免责声明，不出现「应缴」「申报」字样。
5. **票不物理删除，流水删除要确认**。发票作废/红冲保留痕迹（状态 / 负数），流水删除需二次确认。

---

## 五、范围

### 5.1 本期做（P0 / P1）

- 账套与公司资料（默认账套自动创建；数据模型带 `BookId` 为多账套留隔离）
- 资金账户 CRUD + 余额
- 收支流水 CRUD（收入 / 支出 / 内部转账）+ 月度/年度汇总 + 分类统计
- 发票登记（销项/进项、专票/普票/其他）、作废/红冲、关联流水、待开票/缺成本票清单
- 季度税务估算（小规模 / 一般纳税人 × 企业所得税 / 经营所得），参数可编辑
- WebUI 页面 `/company-accounting`（概览、流水、发票、税务、导出）
- 流水 / 发票 CSV 导出
- MCP 工具 11 个（汇总、流水查询、记一笔、发票与待办、税费估算、电子发票原件读取/上传/删除、匹配流水建议、发票转记账、发票识别）

### 5.2 明确不做（Non-goals）

- 不复式记账、不生成记账凭证、不做资产负债表 / 现金流量表 / 正式利润表
- 不接税控盘、不做自动报税、不做银行直连/账单自动同步（银行流水通过 CSV 手工导入，见 §7.10）；发票 OCR 仅作为可选的表单辅助识别（本机视觉模型，见 §7.12），不保证准确率；上传电子发票原件只做半自动预填与用户确认后的转记账（不自动建流水，见 §7.13）
- 不做多币种与汇兑损益（仅 CNY）
- 不做工资个税明细、社保公积金核算
- 不做地方性优惠自动判定、分红个税测算（核定应税所得率征收估算已作为 P2 实现，见 I10b）
- 不做多人协作与权限分离（沿用现有局域网单用户模型）
- 不内置节假日日历（申报截止按 15 日提示，文案注明「以税务局通知为准」）
- 不另做 JSON 备份（数据在 SQLite 单库，随现有备份体系；全量备份/恢复已包含公司记账各表与发票原件附件；CSV 只用于给会计 / 存档）
- 多账套切换界面（已实现，见 I10a）、核定征收估算（已实现，见 I10b）、银行流水 CSV 导入（已实现，见 I10c）、自定义分类管理（已实现，见 I11）、发票 OCR 辅助识别（已实现，见 I12）、电子发票原件存储/预览与半自动转记账（已实现，见 I13）、电子发票 MCP 工具补齐（已实现，见 I14）

---

## 六、口径定义（先定口径再谈功能）

| 项 | 口径 |
|---|---|
| 记账基础 | 收付实现制：流水记实际发生的资金收付 |
| 流水金额 `Amount` | 实际收付的**含税**金额，恒为正数；方向由 `Type` 决定 |
| 经营结余 | 收入流水合计 − 支出流水合计（现金口径；`transfer` 不计） |
| 不含税销售额 | 发票取不含税金额；未开票收入取未关联有效销项发票且分类为增值税应税的收入流水，按 `含税流水金额 ÷ (1 + 征收率)` 折算（利息收入、政府补贴、营业外收入及非应税自定义分类不计入）。小规模纳税人并入 `其他销售额`；一般纳税人仅票面销项计入销售额，未开票收入单列展示并提示按适用税率另行申报 |
| 发票金额 | `价税合计 = 不含税金额 + 税额`，允许 ±0.01 舍入误差；红冲用**负数金额**的 `valid` 发票，作废为 `status=void`（不参与任何统计） |
| 日期 | 一律本地日期，存当天 00:00；按 `Date`/`IssueDate` 归属月份与季度 |
| 季度 | 自然季度：Q1=1-3 月，Q2=4-6 月，Q3=7-9 月，Q4=10-12 月 |
| 金额精度 | 全部 `decimal`，输出四舍五入到分（2 位小数） |
| 币种 | 仅 CNY |

---

## 七、功能需求

### 7.1 账套与公司资料

- 首次访问（`GET /book` 或任何写操作）时幂等创建默认账套「我的公司」（`IsDefault = true`），并发下也不能建出两个默认账套。
- 字段：账套名 `Name`、公司抬头 `CompanyName`、税号 `TaxNo`、备注 `Note`。
- 所有业务表带 `BookId`，服务层所有查询/写入按 `BookId` 过滤；`IsDefault = true` 的那一本即「当前激活账套」，`/book`、`/accounts`、`/transactions`、`/invoices`、`/tax-*`、导出与 MCP 工具都作用于它。
- 多账套（I10a）：`GET /books` 列表（激活账套排最前）、`POST /books` 新建（名称唯一，重复 409；新建不自动切换）、`POST /books/{id}/activate` 切换激活账套（同一事务内只保留一个 `IsDefault`，不存在 404）。WebUI 页面顶部有账套下拉 + 「新建账套」；切换后当前页签按新账套重新加载。各账套的资料、税务参数、账户、流水、发票互不可见（跨账套引用账户 ID 会被拒绝）。
- 税务参数单独存 `CompanyTaxSetting`（1:1），见 7.5。

### 7.2 资金账户

- 类型 `Kind`：`bank` 对公银行 / `alipay` 支付宝 / `wechat` 微信 / `cash` 现金 / `personal_advance` 个人垫付。
- 字段：名称（账套内唯一，新建/修改重名均返回 409）、类型、期初余额 `OpeningBalance`（可为负）、排序 `SortOrder`、归档 `IsArchived`、备注。请求中的 `SortOrder` 可空：`null` 表示新建自动排序 / 修改保持不变，`0` 是合法排序值。
- 余额 = 期初余额 + 收入 − 支出 + 转入 − 转出（只算该账户作为 `AccountId` 或 `ToAccountId` 的流水）。
- 删除规则：没有流水引用（既不是 `AccountId` 也不是 `ToAccountId`）才允许物理删除；否则 400 并提示改用归档。
- 归档账户不出现在记账下拉里，但历史统计照常。
- 「个人垫付」账户就是老板个人卡/支付宝替公司付钱：支出记到该账户（余额变负 = 公司欠老板）；
  报销时记 `transfer`（从对公户转入个人垫付），**不重复计入费用**。

### 7.3 收支流水

- 类型 `Type`：`income` 收入 / `expense` 支出 / `transfer` 内部转账。
- 字段：类型、金额、日期、分类、对方单位（选填）、资金账户 `AccountId`（选填）、转入账户 `ToAccountId`（仅 transfer）、需票标记 `RequiresInvoice`、备注。
- 分类：预置企业科目（见附录 A）+ 按账套自定义分类（I11，见 §7.11）；服务端只校验非空并 Trim（不锁死，兼容自定义与历史数据）。收入分类带 `IsVatTaxable`（是否计入增值税销售额，见 §7.5 / §7.11）。
- 校验：
  - 金额 > 0 且 ≤ 1e12；日期必填；
  - `transfer`：`AccountId` 与 `ToAccountId` 都必填、都存在、且不能相同；`Category` 强制为空或「内部转账」；
  - 非 `transfer`：不允许填 `ToAccountId`；
  - `income`/`expense` 不要求有账户（允许「未指定」），这类流水计入收支但不计入任何账户余额。
- 需票标记默认值：收入 `true`（提醒待开票）、支出 `true`（提醒缺成本票）；用户可取消（如银行手续费）。WebUI 手工记账选择分类时，若用户尚未手动改动需票勾选框，会按分类自动联动（`利息收入`、`银行手续费`、`税费`、`工资社保` 为否，其余为是），与 CSV 导入的建议口径一致；手动改动后不再覆盖。
- 查询：按年/月、类型、账户、关键字（对方/备注/分类）筛选，日期倒序；可选 `limit` 限制返回最近 N 条。
- 编辑、删除（WebUI 删除二次确认）。

### 7.4 发票管理

- 方向 `Direction`：`output` 销项 / `input` 进项。
- 票种 `Kind`：`special` 增值税专用发票（含数电专票）/ `general` 增值税普通发票（含数电普票）/ `other` 其他凭证。
- 字段：方向、票种、发票号码 `Number`、发票代码 `InvoiceCode`（数电票可空）、开票日期 `IssueDate`、对方名称 `CounterpartyName`、对方税号（选填）、项目名称 `ItemName`（选填）、不含税金额 `AmountExclTax`、税率 `TaxRate`、税额 `TaxAmount`、价税合计 `TotalAmount`、可抵扣 `Deductible`、状态 `Status`、关联流水 `TransactionId`（选填）、备注；以及发票原件附件元信息（文件名 / MIME / 大小 / SHA-256 / 存储名 / 上传时间，见 §7.13）。
- 金额规则：
  - 税率存小数（`0.01` = 1%，`0.13` = 13%，0 表示免税/零税率）；
  - 请求允许只填（不含税 + 税率）或（价税合计 + 税率），服务端补齐第三项（税额 = round(不含税 × 税率, 2)，价税合计 = 不含税 + 税额）；
  - 三项都填时校验 `|不含税 + 税额 − 价税合计| ≤ 0.01`，否则 400；
  - 红冲发票允许不含税/税额/价税合计全为负数（或仅价税合计为负时按税率反推），校验按绝对值/同号处理；状态仍为 `valid`。
- 唯一性：`(BookId, Direction, Number)` 唯一，重复返回 409 并给出明确文案。
- 作废：`Status` 置 `void`，保留记录，不参与税务估算、不算「已开票/已收票」；可再改回 `valid`。
- 可抵扣 `Deductible`：仅进项专票且纳税人为一般纳税人时在增值税估算中生效；小规模纳税人估算忽略它。
- 关联流水：`TransactionId` 指向一笔同方向（销项→income，进项→expense）流水；不要求流水存在时可先录票。一笔流水可以挂多张票；一笔票最多挂一笔流水。
- 待办视图（`GET /pending-invoices`）：
  - **待开票收入**：`RequiresInvoice = true` 的 `income` 流水，且不存在关联到它的 `valid` 销项发票；
  - **缺成本票支出**：`RequiresInvoice = true` 的 `expense` 流水，且不存在关联到它的 `valid` 进项发票；
  - 返回两组列表 + 各自笔数与金额。
- 列表筛选：年/季度、方向、状态、关键字（号码/对方/项目/备注）。
- 辅助识别与原件（P2 / I12、I13，见 §7.12 / §7.13）：发票表单可选上传发票原件（JPG / PNG / WebP / GIF / PDF / OFD / XML，≤ 20 MB），保存后作为该发票的唯一附件落盘并可在列表在线预览/下载；图片、XML、OFD 可辅助预填字段（≤ 8 MB，不自动保存），PDF 仅存储不参与自动识别。
- 半自动转记账（I13，见 §7.13）：有效且金额为正的未关联发票可查看同金额同方向的已有流水建议并一键关联，或经用户确认后生成一笔流水并自动关联（收付实现制，不自动建流水）。

### 7.5 税务估算

> 所有税费结果都只是**内部经营测算**，必须带「估算」标记与免责声明；税率/政策以主管税务机关和代账会计为准。

参数全部存在 `CompanyTaxSetting`、可在界面修改，估算结果里附一份「本次口径快照」：

| 参数 | 默认值 | 说明 |
|---|---|---|
| `TaxpayerType` | `small_scale` | 增值税身份：`small_scale` 小规模 / `general` 一般纳税人 |
| `IncomeTaxKind` | `corporate` | 所得税主体：`corporate` 有限责任公司（企业所得税）/ `operating` 个人独资·个体户（经营所得） |
| `IncomeTaxCollectionMode` | `audit` | 所得税征收方式：`audit` 查账征收 / `deemed` 核定应税所得率征收（P2，见 I10b） |
| `DeemedProfitRate` | `0.10` | 核定应税所得率（小数，仅 `deemed` 时参与计算） |
| `VatRate` | `0.01` | 小规模征收率（3% 减按 1%，政策执行至 2027-12-31；到期请手动改） |
| `VatQuarterExempt` | `300000` | 小规模季度免征额（不含税销售额） |
| `SurtaxRate` | `0.12` | 附加税合计：城建 7% + 教育 3% + 地方教育 2%（市区口径） |
| `SurtaxHalved` | `true` | 六税两费减半（小规模/小微/个体户）默认开 |
| `CorpSmallProfitThreshold` | `3000000` | 小型微利年应纳税所得额上限 |
| `CorpSmallProfitRate` | `0.05` | 小型微利实际税负（减按 25% 计入 × 20%，至 2027-12-31） |
| `CorpStandardRate` | `0.25` | 企业所得税标准税率 |
| `OwnerDeductionMonthly` | `5000` | 经营所得投资者减除费用（元/月） |

**增值税（按所选季度）：**

- 小规模纳税人：
  - `专票销售额` = 本季 `valid` 销项且 `kind = special` 的不含税金额合计；
  - `其他销售额` = 本季 `valid` 销项且 `kind ∈ {general, other}` 的不含税金额合计 + 本季**未开票收入**换算不含税（`含税金额 ÷ (1 + VatRate)`，含税金额取本季 `income` 流水中未关联有效销项发票、且分类为「增值税应税」的部分；预置 `利息收入`、`政府补贴`、`营业外收入` 与自定义非应税分类不计入；`RequiresInvoice` 仅是待开票待办标记，不参与本口径）；
  - `总销售额` = 专票销售额 + 其他销售额；
  - 若 `总销售额 ≤ VatQuarterExempt`：`增值税 = 专票销售额 × VatRate`（专票部分不免税）；
  - 否则：`增值税 = 总销售额 × VatRate`（全额计税）；
- 一般纳税人：
  - `其他销售额` 仅取本季 `valid` 销项且 `kind ∈ {general, other}` 的不含税金额合计，**不并入**未开票收入；
  - 未开票收入只在 `未开票收入（含税）` / `未开票收入换算（不含税）` 两处单列展示，不计入销项税额与票面销售额；
  - `增值税 = max(0, 本季 valid 销项税额合计 − 本季 valid 且 Deductible 的进项税额合计)`；进项大于销项时按 0 计（留抵结转不在本期计算）；
  - 提示中注明：若已收款未开票，请按适用税率（6%/13% 等）另行申报。

**附加税** = `增值税 × SurtaxRate × (SurtaxHalved ? 0.5 : 1)`。

**所得税（按流水口径估算，界面写明）：**

- 查账征收（`IncomeTaxCollectionMode = audit`，默认）：
  - `年度累计应纳税所得额估算 = max(0, 年初至所选季度末的收入流水合计 − 支出流水合计 − 投资者减除费用)`
  - `operating`（个人独资/个体户）：
    - 投资者减除费用 = `OwnerDeductionMonthly × 截至季末的月数`（Q4 = 12 个月）；
    - 套附录 B 的五级超额累进税率表：`税额 = 应纳税所得额 × 税率 − 速算扣除数`。
  - `corporate`（有限责任公司）：
    - 无投资者减除费用；
    - 应纳税所得额 ≤ `CorpSmallProfitThreshold` → `× CorpSmallProfitRate`；超过 → `× CorpStandardRate`；
    - 结果附提示：未考虑以前年度亏损弥补、纳税调整、股东分红个税。
- 核定应税所得率征收（`IncomeTaxCollectionMode = deemed`，P2 / I10b）：
  - `应纳税所得额 = max(0, 年初至所选季度末的收入流水合计 × DeemedProfitRate)`，四舍五入到分；
  - **不扣除**支出流水，也**不扣**投资者减除费用（无论 `operating` 还是 `corporate`）；
  - 算出应纳税所得额后仍按 `IncomeTaxKind` 套上面同一套税率：`operating` 走五级超额累进，`corporate` 按小型微利上限全额切换；
  - `DeemedProfitRate` 必须在 `[0, 1]`（小数，如 `0.10` 表示 10%），可在税务参数表单中修改；
  - 说明里追加核定口径提示（按收入流水累计 × 应税所得率、不扣成本费用、实际征收方式与应税所得率以税务机关核定通知为准，工具不区分按收入核定 / 按成本费用核定）。
- 所有金额四舍五入到分；结果 DTO 同时返回输入明细（销售额、销项税额、进项税额、未开票收入、年度累计收支、应纳税所得额）、各税种结果、参数快照与 `notes` 提示数组。

**估算输出示例结构（DTO）：**

```csharp
public class CompanyTaxEstimate
{
    public int Year { get; set; }
    public int Quarter { get; set; }
    public CompanyTaxSettingDto Parameters { get; set; } = new();
    // 增值税输入
    public decimal SpecialSales { get; set; }
    public decimal OtherSales { get; set; }
    public decimal UninvoicedIncome { get; set; }      // 含税
    public decimal UninvoicedSalesExTax { get; set; }  // 换算不含税
    public decimal OutputTax { get; set; }             // 一般纳税人用票面
    public decimal DeductibleInputTax { get; set; }
    public decimal VatPayable { get; set; }
    public decimal SurtaxPayable { get; set; }
    // 所得税输入
    public decimal YtdIncome { get; set; }
    public decimal YtdExpense { get; set; }
    public decimal TaxableIncome { get; set; }
    public decimal IncomeTaxPayable { get; set; }
    public decimal TotalPayable { get; set; }          // 增值税 + 附加税 + 所得税
    public List<string> Notes { get; set; } = new();
}
```

**估算不覆盖**：申报表生成、地方性优惠自动判定、股东分红个税、工资个税与社保（核定征收已覆盖应税所得率口径，不代表税务机关核定结果）。

### 7.6 报表与视图

- 月度概览卡：本月收入 / 本月支出 / 本月结余；本年累计收入 / 支出 / 结余。
- 分类统计：按月，支出为主、可切换收入；显示金额、笔数、占比条。
- 账户余额：所有未归档账户的名称、类型、余额。
- 待办卡片：待开票收入（笔数/金额）、缺成本票支出（笔数/金额），可点开明细。
- 月度趋势：按月的收入/支出列表（纯 HTML/CSS 表或进度条，不引入图表库）。

### 7.7 提醒

- 申报截止日提示：在税务页签显示「最近申报截止日（默认季/月 15 日）」，并注明「遇节假日顺延，以税务局通知为准，本工具不做日历推断」。
- 本期只做页面展示，不发消息、不推送。

### 7.8 导出

- 流水 CSV：`GET /api/company-accounting/export/transactions.csv?year=&quarter=`（也支持 `from`/`to` 日期区间）；
- 发票 CSV：`GET /api/company-accounting/export/invoices.csv?year=&quarter=`（也支持 `from`/`to` 日期区间）；
- 编码 UTF-8 **带 BOM**（Excel 直接打开不乱码），逗号分隔，字段按 RFC 4180 转义（含逗号/引号/换行的字段加引号、引号翻倍）；
- 文件名：`company-transactions-2026Q4.csv`、`company-invoices-2026Q4.csv`；按 `from`/`to` 导出时为 `<前缀>-<yyyyMMdd>-<yyyyMMdd>.csv`（缺省起止分别写 `start`/`end`），不带条件为 `<前缀>-all.csv`；`year/quarter` 与 `from/to` 不可混用（400）；
- 导出的流水列含账户名、对方、分类、类型、需票标记、是否已关联发票；发票列含方向、票种、号码、日期、对方、不含税、税率、税额、价税合计、可抵扣、状态、关联流水日期/备注。

### 7.9 MCP 工具

在 `Baihua.Modules.Family/Services/Mcp/` 新增 `BaihuaCompanyTools.cs`，注册到 `Baihua.Server/Program.cs` 的 `.WithTools<BaihuaCompanyTools>()`。返回 JSON（camelCase，`JsonSerializerOptions.Web`），异常返回 `{ ok: false, error }`。

| 工具名 | 读/写 | 作用与参数 |
|---|---|---|
| `baihua_company_summary` | 读 | 月度/季度汇总：`year?`, `month?`（不传 = 本月/本季）；返回收支、结余、分类、账户余额、待票计数 |
| `baihua_company_list_transactions` | 读 | 流水查询：`year?`, `month?`（可单独传，默认按当年）, `type?`, `keyword?`, `limit?`（默认 50，最大 200） |
| `baihua_company_add_transaction` | 写 | 记一笔收入/支出：`type`（income/expense）, `amount`, `category`, `date?`（默认今天）, `counterparty?`, `account?`（账户名，可选）, `note?`, `requires_invoice?`（默认 true） |
| `baihua_company_invoices` | 读 | 发票列表 + 待办：`year?`, `quarter?`, `direction?`；同时返回待开票收入 / 缺成本票支出摘要；已上传原件的发票带附件元信息字段 |
| `baihua_company_tax_estimate` | 读 | 季度税费估算：`year?`, `quarter?`（默认本季度），附带免责提示 |
| `baihua_company_invoice_attachment` | 读 | 读取/下载发票原件：`invoice_id`, `save_path?`；不传 `save_path` 返回 `contentBase64` 与元信息，传服务所在机器的绝对路径则落盘并只返回元信息（避免 Base64 进模型上下文） |
| `baihua_company_upload_invoice_attachment` | 写（confirm） | 上传/替换发票原件：`invoice_id`, `file_path?` 或 `content_base64`（二选一）, `file_name?`, `confirm?`（默认 false 返回预览，true 落盘；≤ 20 MB，类型按内容校验） |
| `baihua_company_delete_invoice_attachment` | 写（confirm） | 删除发票原件：`invoice_id`, `confirm?`（默认 false 预览，true 删除；无附件时幂等） |
| `baihua_company_invoice_transaction_suggestions` | 读 | 发票可转记账的已有流水建议：`invoice_id`；作废/已关联/非正金额发票返回空列表 |
| `baihua_company_convert_invoice_to_transaction` | 写（confirm） | 发票转记账：`invoice_id`, `date?`, `category?`, `account?`（账户名）, `counterparty?`, `note?`, `confirm?`（默认 false 预览，true 创建流水并关联；作废/红冲负数/已关联拒绝） |
| `baihua_company_recognize_invoice` | 读 | 发票识别（只返回识别结果，不落库）：`file_path?` 或 `content_base64`（二选一）, `file_name?`, `direction?`（默认 output）；图片走视觉模型，XML/OFD 结构化解析，PDF 拒绝，≤ 8 MB |

- 写工具：`baihua_company_add_transaction` 直接记流水；`baihua_company_upload_invoice_attachment` / `baihua_company_delete_invoice_attachment` / `baihua_company_convert_invoice_to_transaction` 采用 `confirm=false` 预览（dryRun，不落库）、`confirm=true` 才写入的确认模式。
- 电子发票工具复用服务层与 WebUI/REST 同一套校验（类型/大小/路径穿越/转记账规则）；上传与识别接受服务所在机器的本地绝对路径或 Base64，`save_path` 必须是绝对路径且不能是目录。
- **不提供新增/编辑/作废发票、删除流水/发票、改税务参数**的 MCP 工具（这些操作必须到 WebUI 做，防误操作）。
- 所有工具作用于当前激活（默认）账套；多账套切换在 WebUI 进行。
- 与现有 `baihua_budget_summary`（家庭记账）并存，命名与描述里明确区分「公司记账」。

### 7.10 银行流水 CSV 导入（P2 / I10c）

- 入口：公司记账页面新增「导入流水」页签（`CompanyImportTab.razor`）。选择导入到的资金账户（默认选中 `bank` 类型账户）→ 选择 CSV 文件 → 自动预览 → 勾选要导入的流水、逐行改分类/需票 → 确认导入。
- 文件限制：≤ 2 MB；数据行 ≤ 5000 行；分隔符自动识别（逗号 / 制表符 / 分号）；编码自动识别（UTF-8 含/不含 BOM、UTF-16 BOM、GB18030 回退）。
- 表头识别：在前 60 行内扫描表头（跳过银行/支付宝/微信导出的说明行与 `----` 分隔线）。需要「日期」列（`交易日期`/`记账日期`/`入账日期`/`发生日期`/`付款时间`/`交易时间`/`日期` 等）和以下任一金额形态：
  - **收支两列**：`收入`/`贷方`/`存入`/`转入`/`进账` 与 `支出`/`借方`/`支取`/`转出`/`出账`；
  - **单金额列 + 方向列**（`收/支`、`借贷标志`、`交易方向` 等，值含 `收入`/`支出`/`借`/`贷`/`+`/`-`）；
  - **单金额列无方向列**：按正负号判定（正 = 收入，负 = 支出）。
- 支持常见导出格式：银行对公明细（收支两列 / 交易金额 + 借贷标志）、支付宝交易明细（GBK/GB18030，`收/支` + `金额（元）` 带 `¥`）、微信支付账单（UTF-8 BOM，`交易时间`/`收/支`/`金额(元)`）。
- 行解析规则：
  - 日期支持 `yyyy-MM-dd`、`yyyy/MM/dd`、`yyyy.MM.dd`、`yyyy年M月d日`、`yyyyMMdd`（可带时间）；年份限定 2000–2100。
  - 金额去掉 `¥`/`￥`/`$`/`CNY`/`RMB`/`元`/千分位逗号/空格，支持括号负数；金额须 > 0 且 ≤ 1e12。收支配对列中的占位符 `-`、`—`、`–`、`－`、`/`、`／`、`N/A`、`n/a`、`无` 按该方向无金额（0）处理；单列金额为占位符时按「金额为空或为 0」报错。
  - 跳过：空行、重复表头、`合计`/`总计`/`小计` 汇总行、状态为 `关闭`/`失败`/`取消`/`撤销`/`未支付`/`待付款` 的行、方向为 `不计收支`/`/`/`其他` 的行。
  - 错误行（日期/金额/方向无法识别、收支同时有金额、金额为 0 等）不阻塞其它行；预览中按「第 N 行：原因」列在 `errors` 里，不导入。
  - 对方户名 / 备注 / 分类超长截断（100 / 500 / 50）；备注列优先取 `商品说明`/`商品名称`/`摘要`/`用途`/`交易说明`/`备注`，若同时提供摘要列与备注列（`备注`/`交易备注`）则合并为「摘要；备注」。
- 分类：表头含「分类」的列非空时优先采用 CSV 中的分类值，否则按对方与备注关键词推断（如 `利息`/`结息` → `利息收入`，`补贴`/`财政` → `政府补贴`，`云服务`/`阿里云`/`服务器` → `云服务与软件`，`手续费`/`账户管理费`/`年费` → `银行手续费`，`工资`/`社保` → `工资社保`，`税` → `税费`，`房租`/`物业` → `房租物业`，`差旅`/`机票`/`酒店` → `差旅费`，…），作为默认值，预览可逐行改分类；`需票` 默认按分类给出（利息收入 / 银行手续费 / 税费 / 工资社保 为否，其余为是），同样可逐行改。导入的 `利息收入`、`政府补贴` 属于默认非增值税应税分类，不会计入税费估算的未开票收入。
- 去重：每笔导入流水写入 `ImportHash = SHA-256(accountId | date | type | amount(0.00) | counterparty | note | occurrenceIndex)`（小写十六进制，64 位）。
  - 指纹含导入账户 ID：同一文件导入不同账户不算重复；账套间天然隔离。
  - `occurrenceIndex` 是该行键在整份 CSV（全部解析成功的行，按文件顺序）中的第几次出现，因此同文件内两笔完全相同的流水会得到不同指纹；只勾选其中一笔也能稳定判重。
  - 预览时与当前账套已存在的 `ImportHash` 比对，命中行标「已导入过」、默认不勾选且不可勾选；提交时再次校验，已存在的跳过（`skippedDuplicateCount`）。
  - 手工记账流水不带 `ImportHash`，不参与判重；导入后的流水再编辑分类/备注也不改 `ImportHash`，重复文件仍能判重。
- 确认导入：仅把勾选行（非重复）按选择的账户写入流水表，逐行分类/需票覆盖请求里的默认 `incomeCategory`/`expenseCategory`/`requiresInvoice`；通过服务层既有口径更新账户余额与汇总；返回导入笔数、导入金额合计与跳过重复数。
- 老库兼容：`DatabaseInitializer` 启动时幂等为 `CompanyTransactions` 补 `ImportHash TEXT NULL` 列（`EnsureCompanyTransactionColumnsAsync`）。
- 接口：
  - `POST /api/company-accounting/import/bank-csv/preview`：请求 `{ fileName?, contentBase64, accountId }`，返回 `{ fileName, rows[], errors[], totalRows, skippedCount, duplicateCount, incomeAmount, expenseAmount }`；`rows[]` 每行含 `lineNumber/date/type/amount/counterparty/note/suggestedCategory/suggestedRequiresInvoice/isDuplicate`。
  - `POST /api/company-accounting/import/bank-csv/commit`：请求 `{ fileName?, contentBase64, accountId, incomeCategory, expenseCategory, requiresInvoice, selectedLineNumbers[], overrides[{ lineNumber, category?, requiresInvoice? }] }`，返回 `{ importedCount, skippedDuplicateCount, incomeAmount, expenseAmount }`。

### 7.11 自定义分类管理（I11）

- 预置分类（附录 A）由代码固定提供，不落库、不可删除；自定义分类按账套存储在 `CompanyCategories` 表（`BookId` 隔离，同一账套同类型内名称唯一）。
- 分类类型只支持 `income` / `expense`；`内部转账` 为系统保留分类，不允许自定义；与同类型预置分类或已存在自定义分类重名返回 409；不同类型允许同名（如收入/支出各有「咨询服务」）。
- 新建：名称 Trim、非空、最长 50 字符；`SortOrder` 按账套 + 类型自增；支持 `GET /categories` 返回预置 + 自定义合并列表（预置在前，`IsPreset = true` 且 `Id = null`；自定义 `Id` 非空，追加排序）。
- 删除：仅能删当前账套的自定义分类（不存在/跨账套 404）；流水本身按分类文字存储，删除分类不影响历史流水与分类统计。
- 联动：公司记账「分类」页签管理；流水页签「记一笔 / 编辑」的分类下拉与导入流水预览的逐行分类下拉均读取合并列表（导入页分类接口失败时回退到预置分类，不阻塞导入主流程）。
- 增值税应税属性 `IsVatTaxable`：分类 DTO 带该字段；预置收入分类中 `利息收入`、`政府补贴`、`营业外收入` 默认为 `false`，其余收入分类默认 `true`；自定义收入分类新建时可在请求中指定（默认 `true`），支出分类恒为 `true`（不参与该口径）。分类页在每个收入分类上显示「计入增值税 / 不计入增值税」，新建收入分类时可勾选「计入增值税销售额」。税费估算的未开票收入只累计应税收入分类（§7.5）；未知或已删除自定义分类按应税处理（偏保守）。
- 旧账套/老库：`DatabaseInitializer` 启动自动补建 `CompanyCategories` 表，并为老表补 `IsVatTaxable` 列（默认 1 = 应税，保持原有口径），无需迁移脚本。

### 7.12 发票 OCR 辅助识别（P2 / I12）

- 定位：仅做「上传发票文件 → 抽取字段 → 预填发票表单」，识别结果必须由用户核对后手动保存；不自动建票、不自动保存、不读写账套数据。
- 模型：通过百花视觉端点调用 OpenAI 兼容视觉模型（`ComfyStudio:VisionEndpoints`；留空时按平台推导默认值）。默认配置下 macOS 优先本机 MLX-VLM（`http://127.0.0.1:8011` / `mlx-community/Qwen3-VL-4B-Instruct-4bit`，`bh mlx-vlm install`），Windows/Linux 用 OVMS（`http://127.0.0.1:8000` / `qwen3-vl-4b`），失败按优先级自动回退；全部不可用时返回明确提示并列出各端点，不影响手工录票。
- 输入限制：自动识别支持 JPG / PNG / WebP / GIF 图片（按文件头校验，≤ 8 MB，走视觉模型）以及 XML / OFD 电子发票（结构化解析，不调用视觉模型）；PDF 可上传为原件附件但不能自动识别（明确提示仅手工录入/复制字段）；Base64 传输；方向 `output` / `input` 决定「对方」取购买方还是销售方。
- 识别字段：票种（专票/普票/其他）、发票号码、发票代码、开票日期、销售方/购买方名称与税号、项目名称、不含税金额、税率、税额、价税合计；缺失或无法识别的字段返回 null/空，由用户补齐。
- 解析规则：图片走视觉模型，提示模型只输出 JSON；服务端截取第一个完整 JSON 对象（忽略 `<think>` 块、Markdown 代码围栏与前后解释文字）；XML / OFD（ZIP 内 XML）使用禁用 DTD/外部实体的安全解析并按常见字段别名与路径匹配提取字段，不调用视觉端点；税率兼容 `13%`、`0.13`、`13`（> 1 按百分数折算，免税/不征税按 0），金额去除货币符号/千分位逗号/括号负数；日期兼容 `yyyy-MM-dd`、`yyyy/M/d`、`yyyy.MM.dd`、`yyyy年M月d日`、`yyyyMMdd`；文本超长按发票字段上限（号码/代码/税号 40、名称/项目 100）截断。
- 接口：`POST /api/company-accounting/invoices/ocr`，请求 `{ direction, fileName?, contentBase64 }`，返回 `CompanyInvoiceOcrResultDto`（`direction/kind/number/invoiceCode/issueDate/counterpartyName/counterpartyTaxNo/seller*/buyer*/itemName/amountExclTax/taxRate/taxAmount/totalAmount/rawText`）；请求校验失败/PDF 返回 400，模型或服务不可用 500 并返回可读错误。
- 联动：发票页签「新增 / 编辑发票」表单顶部增加可选文件选择（≤ 20 MB 作为待上传原件附件；识别仅对 ≤ 8 MB 的图片/XML/OFD 执行；识别中提示、完成/失败提示）；识别成功只覆盖识别到的字段，保留未识别字段原值（如从待办清单预填的对方、合计），不改备注与关联流水，不自动保存。
- 说明：该功能依赖可用的视觉模型端点（XML/OFD 除外），属可选增强；macOS 需先执行 `bh mlx-vlm install`（或配置 OVMS / 远程 OpenAI 兼容视觉端点），Windows/Linux 需部署 OVMS。端点配置与回退规则见 `docs/COMFY_MULTIMODAL.md` §13.1 与 `docs/MACOS_NATIVE.md`。
- MCP：`baihua_company_recognize_invoice` 复用 `CompanyInvoiceOcrService`，传服务端本地路径或 Base64，只返回识别结果、不读写账本。

### 7.13 电子发票原件存储、预览与半自动转记账（I13）

- 附件存储：
  - 一张发票最多一个原件附件（上传新文件即替换旧文件）；保存位置 `$BAIHUA_HOME/company-accounting/attachments/{bookId:N}/{invoiceId:N}-{guid:N}{ext}`，文件名由服务端生成并校验路径穿越；元信息（原始文件名、MIME、大小、SHA-256、上传时间、存储名）随发票存于 `CompanyInvoices`。
  - 支持格式：JPG / JPEG / PNG / WebP / GIF / PDF / OFD / XML（按文件头/内容检测，不信任扩展名）；≤ 20 MB；Base64 传输；写入先落临时文件再原子改名，数据库保存失败会清理新文件，替换成功后删除旧文件；删除发票或删除附件时一并清理磁盘文件（文件不存在时幂等）。
  - 删除发票/发票更新不误删附件；发票更新请求不携带附件字段（附件单独上传/删除）。上传大小/类型/空内容/非法 Base64 返回 400，发票不存在 404。
  - 老库兼容：`DatabaseInitializer` 启动时幂等为 `CompanyInvoices` 补 6 个可空附件元信息列（`EnsureCompanyInvoiceColumnsAsync`）。
  - 全量备份/恢复：备份 ZIP 的 `db/company_*.json` 导出公司记账 6 张表，`company-accounting/attachments/` 复制全部附件目录；恢复时按备份内发票元信息安全校验并只还原被引用的附件文件，`overwrite=true` 先清空公司记账表与目标附件目录后再导入，旧备份（无公司记账文件）不动现有公司数据。
- 原件预览与下载（WebUI 发票页签）：
  - 列表显示附件标记与「预览」按钮；预览弹窗中图片按 blob URL 显示、PDF 用 blob URL 的 iframe 内联预览、XML 显示文本内容、OFD 提示下载后查看；提供下载按钮与关闭按钮，关闭/切换时 revoke blob URL。
  - 新增/编辑表单可选择原件，保存时先保存发票再上传附件；若发票已保存但附件上传失败，保留编辑态与待上传文件，再次保存走更新已有发票并重试上传，避免重复建票。
- 半自动转记账（收付实现制，必须由用户确认，不自动建流水）：
  - 适用：`Status = valid`、未关联 `TransactionId`、`TotalAmount > 0` 的发票；作废/红冲（负数）/已关联流水拒绝转记账。
  - 已有流水建议：同账套、期望方向（销项→`income`，进项→`expense`）、金额完全一致的流水，排除已被有效同向发票关联的流水；评分：金额一致 60，同日或相差 ≤ 3 天 +25、≤ 31 天 +15、≤ 90 天 +8，对方完全一致 +25、包含相近 +15，流水备注含发票号码 +15；按得分、日期接近度、流水日期倒序取最多 10 条，仅作建议。
  - 一键生成并关联：在用户确认的转记账弹窗内提交（可覆盖分类/对方/日期/账户/备注），默认分类销项 `主营业务收入`、进项 `其他支出`，日期取开票日期，对方取发票对方名称，备注 `发票 {Number}`，`RequiresInvoice = true`；复用流水校验与账户校验，在同一数据库保存中创建流水并写入发票 `TransactionId`；金额取发票价税合计，方向按发票方向。
  - 选择建议流水则直接把该流水 ID 写入发票 `TransactionId`（走既有发票更新校验）。
- MCP（见 §7.9）：附件读取/上传/删除、匹配建议与转记账分别由 `baihua_company_invoice_attachment`、`baihua_company_upload_invoice_attachment`、`baihua_company_delete_invoice_attachment`、`baihua_company_invoice_transaction_suggestions`、`baihua_company_convert_invoice_to_transaction` 暴露，与 WebUI/REST 共用同一服务层与校验；上传/删除附件与转记账默认 dryRun，`confirm=true` 才写入。

---

## 八、数据模型（SQLite，`FamilyDbContext` 自动建表）

新增实体放 `services/Baihua.Data/Entities/Family/CompanyAccountingEntities.cs`（`namespace Baihua.Data.Entities`），
在 `FamilyDbContext` 加 `DbSet` 并在 `OnModelCreating` 配索引。`DatabaseInitializer` 会为已有库自动补齐缺失的表，**不写迁移脚本**。
服务层用 `IDbContextFactory<FamilyDbContext>`（与股票模块一致），单例注册。

```csharp
public class CompanyBook
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "我的公司";         // 账套名
    public string CompanyName { get; set; } = "";          // 公司抬头
    public string TaxNo { get; set; } = "";                // 纳税人识别号（选填）
    public string Note { get; set; } = "";
    public bool IsDefault { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// 税务参数：与账套 1:1，全部可编辑
public class CompanyTaxSetting
{
    public Guid BookId { get; set; }                       // PK / FK -> CompanyBook.Id
    public string TaxpayerType { get; set; } = "small_scale"; // small_scale | general
    public string IncomeTaxKind { get; set; } = "corporate";  // corporate | operating
    public string IncomeTaxCollectionMode { get; set; } = "audit"; // audit | deemed
    public decimal DeemedProfitRate { get; set; } = 0.10m;
    public decimal VatRate { get; set; } = 0.01m;
    public decimal VatQuarterExempt { get; set; } = 300000m;
    public decimal SurtaxRate { get; set; } = 0.12m;
    public bool SurtaxHalved { get; set; } = true;
    public decimal CorpSmallProfitThreshold { get; set; } = 3000000m;
    public decimal CorpSmallProfitRate { get; set; } = 0.05m;
    public decimal CorpStandardRate { get; set; } = 0.25m;
    public decimal OwnerDeductionMonthly { get; set; } = 5000m;
    public DateTime UpdatedAt { get; set; }
}

public class CompanyAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BookId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "bank";             // bank | alipay | wechat | cash | personal_advance
    public decimal OpeningBalance { get; set; }
    public int SortOrder { get; set; }
    public bool IsArchived { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// 自定义分类（I11）：预置分类在代码中固定提供，这里只存账套追加的条目；流水仍按分类文字存储
public class CompanyCategory
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BookId { get; set; }
    public string Name { get; set; } = "";
    public string Type { get; set; } = "expense";          // income | expense
    public bool IsVatTaxable { get; set; } = true;         // 是否计入增值税销售额（仅收入分类有业务意义）
    public int SortOrder { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class CompanyTransaction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BookId { get; set; }
    public string Type { get; set; } = "expense";          // income | expense | transfer
    public decimal Amount { get; set; }                    // 实际收付（含税），> 0
    public DateTime Date { get; set; }                     // 本地日期 00:00
    public string Category { get; set; } = "";
    public string? Counterparty { get; set; }
    public Guid? AccountId { get; set; }
    public Guid? ToAccountId { get; set; }                 // 仅 transfer
    public bool RequiresInvoice { get; set; } = true;      // 需开票 / 需收票
    public string? Note { get; set; }
    public string? ImportHash { get; set; }                // 银行流水导入指纹（SHA-256；手工记账为空）
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class CompanyInvoice
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BookId { get; set; }
    public string Direction { get; set; } = "output";      // output | input
    public string Kind { get; set; } = "general";          // special | general | other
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
    public bool Deductible { get; set; }                   // 进项可抵扣（仅一般纳税人估算生效）
    public string Status { get; set; } = "valid";          // valid | void
    public Guid? TransactionId { get; set; }
    public string? Note { get; set; }
    // 发票原件附件元信息（I13；未上传时为空）
    public string? AttachmentFileName { get; set; }
    public string? AttachmentContentType { get; set; }
    public long? AttachmentSizeBytes { get; set; }
    public string? AttachmentSha256 { get; set; }
    public string? AttachmentStoredName { get; set; }
    public DateTime? AttachmentUploadedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
```

附件存储路径：`$BAIHUA_HOME/company-accounting/attachments/{bookId:N}/{invoiceId:N}-{guid:N}{ext}`（路径校验由 `Baihua.Contracts.CompanyAccounting.CompanyAccountingStorage` 统一提供，服务与备份/恢复共用）。老库启动时由 `EnsureCompanyInvoiceColumnsAsync` 幂等补齐上述 6 列。

索引与约束：

- `CompanyBook(IsDefault)`；`CompanyAccount(BookId, SortOrder)`；`CompanyAccount(BookId, Name)` 唯一；
- `CompanyCategory(BookId, Type, SortOrder)`；`CompanyCategory(BookId, Type, Name)` 唯一；
- `CompanyTransaction(BookId, Date)`、`CompanyTransaction(BookId, Type)`；
- `CompanyInvoice(BookId, IssueDate)`、`CompanyInvoice(BookId, Direction)`、`CompanyInvoice(TransactionId)`；
- `CompanyInvoice(BookId, Direction, Number)` 唯一；
- `CompanyTaxSetting.BookId` 主键。

---

## 九、API 草案

Base：`/api/company-accounting`，JSON camelCase（ASP.NET 默认），错误体 `{ "error": "..." }`。
参数错误 400、对象不存在 404、重复冲突（发票号 / 账户名 / 分类名 / 账套名等）409。所有端点沿用 8788 现有管理 API 的访问策略（loopback / `BAIHUA_ADMIN_ALLOWED_NETS`），不新增 `/mg` 公开端点。

| 方法 | 路径 | 说明 |
|---|---|---|
| GET | `/book` | 获取默认账套（不存在则创建）+ 税务参数 |
| PUT | `/book` | 更新账套资料（账套名、公司抬头、税号、备注） |
| GET | `/books` | 账套列表（当前激活账套排最前） |
| POST | `/books` | 新建账套（不自动切换；名称重复 409） |
| POST | `/books/{id}/activate` | 切换当前激活（默认）账套 |
| GET | `/tax-settings` | 获取税务参数 |
| PUT | `/tax-settings` | 更新税务参数（校验范围：税率 0–1、金额 ≥ 0） |
| GET | `/accounts` | 账户列表（含计算余额；`includeArchived=true` 可带归档） |
| POST | `/accounts` | 新建账户（名称重复 409） |
| PUT | `/accounts/{id}` | 修改账户（名称/类型/期初余额/排序/归档/备注；重名 409，`sortOrder` 传 0 合法、不传不改） |
| DELETE | `/accounts/{id}` | 删除账户（有流水引用时 400） |
| GET | `/categories` | 分类列表：预置 + 当前账套自定义（`income[]` / `expense[]`，含 `isVatTaxable`） |
| POST | `/categories` | 新建自定义分类（`name` / `type` / `isVatTaxable?`；同类型重名 409、保留分类 400） |
| DELETE | `/categories/{id}` | 删除自定义分类（历史流水保留原分类文字；跨账套/不存在 404） |
| GET | `/transactions?year=&month=&type=&accountId=&keyword=&limit=` | 流水列表（日期倒序；`month` 可单独传按当年；`limit` 可选限制最近 N 条） |
| POST | `/transactions` | 新增流水 |
| PUT | `/transactions/{id}` | 修改流水 |
| DELETE | `/transactions/{id}` | 删除流水 |
| GET | `/summary?year=&month=`（也接受 `year=&quarter=`） | 月度/季度汇总：当期收入/支出/结余、本年累计、分类统计、账户余额、待票计数、月度趋势 |
| GET | `/invoices?year=&quarter=&direction=&status=&keyword=` | 发票列表 |
| POST | `/invoices` | 新增发票（金额自动补齐/校验、唯一号检查） |
| PUT | `/invoices/{id}` | 修改发票（含作废/恢复、改关联流水） |
| DELETE | `/invoices/{id}` | 删除误录发票（仅未关联流水时允许；已开票建议作废） |
| POST | `/invoices/ocr` | 发票辅助识别（图片走视觉模型；XML/OFD 结构化解析；返回预填字段，不落库；PDF 不支持） |
| POST | `/invoices/{id}/attachment` | 上传/替换发票原件（JPG/PNG/WebP/GIF/PDF/OFD/XML，≤ 20 MB），返回发票 DTO |
| GET | `/invoices/{id}/attachment` | 读取发票原件二进制（供预览/下载；无附件 404） |
| DELETE | `/invoices/{id}/attachment` | 删除发票原件（发票记录保留，幂等） |
| GET | `/invoices/{id}/transaction-suggestions` | 可匹配的已有流水建议（同方向、金额一致、未被有效发票关联；按匹配度评分） |
| POST | `/invoices/{id}/convert-to-transaction` | 一侧确认后将有效正数未关联发票转为流水并关联（返回发票 + 流水） |
| GET | `/pending-invoices` | 待开票收入 / 缺成本票支出清单（含笔数金额） |
| GET | `/tax-estimate?year=&quarter=` | 季度税费估算（含参数快照与 notes） |
| GET | `/export/transactions.csv?year=&quarter=` 或 `?from=&to=` | 导出流水 CSV（UTF-8 BOM） |
| GET | `/export/invoices.csv?year=&quarter=` 或 `?from=&to=` | 导出发票 CSV（UTF-8 BOM） |
| POST | `/import/bank-csv/preview` | 银行流水 CSV 预览（解析、分类/需票建议、判重），不落库 |
| POST | `/import/bank-csv/commit` | 按勾选行批量导入流水（跳过重复，逐行分类/需票覆盖） |

---

## 十、UI 结构

- 页面：`services/Baihua.Web/Pages/CompanyAccounting.razor`，路由 `/company-accounting`，`InteractiveServerRenderMode(prerender: false)`。
- 导航：`Shared/FamilyNavMenu.razor` 家庭场景（Scene 1）中紧跟家庭记账：
  `new("company-accounting", "Nav_CompanyAccounting", "bi bi-building", 1)`。
- 页内结构（用页签/区块，不新开多个路由）：
  1. **概览**：月份切换（◀ 年月 ▶）+ 刷新；4 张指标卡（本月收入 / 本月支出 / 本月结余 / 本年累计结余）；待办条（待开票收入 x 笔、缺成本票 x 笔）；账户余额卡。
  2. **记一笔**：收入/支出/转账切换、金额、日期、分类、对方单位、账户、转入账户（转账时）、需票勾选、备注、保存。
  3. **分类统计**：支出/收入切换，占比条。
  4. **流水明细**：筛选 + 列表（编辑/删除确认弹窗）。
  5. **发票**：销项/进项切换、筛选、新增/编辑表单（金额联动、可选原件上传与识别预填、待上传/已存附件展示与删除确认）、列表（附件列与预览/下载、作废/恢复、关联流水选择、转记账按钮）、待办清单；预览弹窗（图片/PDF/XML 在线查看、OFD 提示下载）与转记账弹窗（匹配流水建议 + 新建流水表单：日期/分类/账户/对方/备注）。
  6. **税务**：季度选择、参数编辑（可折叠）、估算结果卡（增值税/附加税/所得税/合计 + 口径说明 + 免责声明）、下次申报截止日提示。
  7. **导出**：按所选季度下载流水/发票 CSV（链接带上 year/quarter）。
  8. **导入流水**：选择账户与 CSV → 预览统计（识别/跳过/重复/错误）+ 可编辑表格（勾选、逐行分类、需票；重复行标「已导入过」不可勾选）→ 确认导入并提示结果。
  9. **分类**：预置/自定义收入与支出分类列表（预置标「预置」），添加自定义分类、删除自定义分类；流水与导入流水下拉同步。
- i18n：`Localization/SharedResources.resx` 新增 `CompanyAccounting_*` 与 `Nav_CompanyAccounting` 文案（中文）。
- 颜色：遵守 `AGENTS.md` 约定，只用 `var(--bh-*)` 与主题语义类，提交前跑 `pwsh scripts/check-webui-colors.ps1`。
- API 客户端：`Services/ApiService` 增加对应方法（可新建 partial 文件 `ApiService.CompanyAccounting.cs`，`using Baihua.Contracts.CompanyAccounting`；用 `GetFromJsonAsync` / `PostAsJsonAsync` / `JsonContent.Create`，不裸 `JsonSerializer.Deserialize`）。
- 构建验证：WebUI 改动需 `bh build-restart webui`（macOS 为 `./tools/bh/bh.sh build-restart webui`）后在浏览器实际点一遍；`dotnet build` 只验证编译。

---

## 十一、权限与安全

- 所有端点都挂在现有管理 API 下，沿用既有 loopback / 网段白名单策略；不新增对外公开端点。
- 不接税控、不存银行密码/税局账号等任何凭证。
- 服务端强校验：金额 > 0（且 ≤ 1e12）、字符串 Trim + 最大长度（名称 100、备注 500、号码 40、税号 40）、枚举白名单校验。
- 账套隔离：所有表按 `BookId` 过滤，跨账套 ID 一律视为不存在（404）。
- MCP 写工具：`baihua_company_add_transaction` 直接记流水；电子发票上传/删除附件与转记账必须显式 `confirm=true`（默认 dryRun 预览）；不提供新增/编辑/作废发票、删除流水/发票、改税务参数的 MCP 工具，这些操作只允许在 WebUI 做。

---

## 十二、分项实施清单（逐项提交）

原则：每项独立可构建、可测试、可回滚，单独 commit（消息带 `feat(company):` / `docs(company):` 前缀），前一项验收通过再开下一项。

| 项 | 内容 | 主要文件 | 验收标准 |
|---|---|---|---|
| **I0** | 需求文档（本次） | `docs/COMPANY_ACCOUNTING.md`、`docs/README.md` | 文档入库并推送 |
| **I1** | 数据与契约地基：5 个实体 + DbSet + 索引 + DTO + 分类/枚举常量 | `Baihua.Data/Entities/Family/CompanyAccountingEntities.cs`、`FamilyDbContext.cs`、`Baihua.Contracts/CompanyAccounting/CompanyAccountingDtos.cs` | 方案编译通过；临时 SQLite 建表成功且索引存在 |
| **I2** | 账套 / 税务参数 / 资金账户：服务 + API + 单测 | `Services/CompanyAccounting/CompanyAccountingService.cs`（或拆 partial）、`Controllers/CompanyAccounting/CompanyAccountingController.cs`、`FamilyModule.cs` | 默认账套幂等；账户 CRUD、余额、删除/归档规则、账套隔离测试全绿 |
| **I3** | 收支流水 + 月度/季度汇总：服务 + API + 单测 | 同上（transactions / summary 部分） | CRUD、transfer 校验与不计收支、跨月/跨年/跨季边界、账户余额、待票统计测试全绿 |
| **I4** | WebUI 公司记账主页（概览 + 记一笔 + 流水 + 账户 + 分类统计） | `Pages/CompanyAccounting.razor`、`FamilyNavMenu.razor`、`ApiService.CompanyAccounting.cs`、`SharedResources.resx` | 浏览器实测：记账/删除/切月/筛选正常；颜色校验通过 |
| **I5** | 发票后端：CRUD + 金额补齐与校验 + 唯一号 + 作废/红冲 + 关联流水 + 待办清单 | 服务 / 控制器 / DTO | 金额容差、重复号 409、作废不计、待开票/缺票口径测试全绿 |
| **I6** | 发票 UI：发票页签（新增/编辑/作废/关联流水/待办清单） | WebUI 页面与组件 | 浏览器实测开票→关联→待办消失；颜色校验通过 |
| **I7** | 税务估算：`CompanyTaxCalculator` 纯函数 + 设置/估算 API + 税务页签 | `Services/CompanyAccounting/CompanyTaxCalculator.cs`、服务 / 控制器 / 页面 | 附录公式表驱动单测全绿；UI 显示参数与免责声明 |
| **I8** | 导出：流水/发票 CSV + UI 下载按钮 + 单测 | 控制器导出端点、页面按钮 | BOM、转义、季度/日期范围正确；浏览器可下载并用 Excel 打开 |
| **I9** | MCP 与收尾：`BaihuaCompanyTools` 5 个工具 + 注册 + 测试；更新 `AGENTS.md`、`docs/DSH_INTEGRATION.md` 工具清单 | `Services/Mcp/BaihuaCompanyTools.cs`、`Baihua.Server/Program.cs`、文档 | MCP 工具单测/冒烟通过；文档同步 |
| **I10** | （P2，可选）多账套切换、发票 OCR、银行流水导入、核定征收估算 | — | 已拆分为 I10a / I10b / I10c / I12 逐项实现 |
| **I10a** | （P2）多账套切换：`GET/POST /books`、`POST /books/{id}/activate` + 页面账套选择器/新建 + 单测 | `CompanyAccountingService.cs`、`CompanyAccountingController.cs`、`ApiService.CompanyAccounting.cs`、`CompanyAccountingPage.razor`、`CompanyAccountingMultiBookTests.cs` | 默认账套幂等；列表/新建/重名 409/切换只留一个默认；切换后各账套资料、税务参数、账户、流水、发票、导出隔离测试全绿；浏览器实测切换与新建 |
| **I10b** | （P2）核定应税所得率征收估算：`IncomeTaxCollectionMode`（`audit`/`deemed`）+ `DeemedProfitRate`（默认 0.10），应纳税所得额 = 收入流水累计 × 应税所得率（不扣成本费用与投资者减除费用），老库启动幂等补列；税务页签快照/表单增加征收方式与应税所得率；单测 + 文档 | `CompanyAccountingDtos.cs`、`CompanyAccountingEntities.cs`、`FamilyDbContext.cs`、`DatabaseInitializer.cs`、`CompanyAccountingService.cs`、`CompanyTaxCalculator.cs`、`CompanyTaxTab.razor`、`SharedResources.resx`、`CompanyAccountingDeemedTaxTests.cs`、`CompanyAccountingSchemaTests.cs` | 默认查账；核定下公司/经营所得口径、小微全额切换、四舍五入、零收入测试全绿；参数校验拒绝非法征收方式与越界应税所得率；老库 `CompanyTaxSettings` 补列幂等测试全绿；浏览器实测切换征收方式保存后估算/快照更新 |
| **I10c** | （P2）银行流水 CSV 导入：解析器 `BankStatementCsvParser`（银行/支付宝/微信 CSV、GB18030/UTF-8 编码识别、表头与方向/金额/日期规则、分类与需票建议、`ImportHash` 指纹）+ 预览/确认导入服务与 API（判重、勾选/逐行覆盖导入、老库启动幂等补 `ImportHash` 列）+ 「导入流水」页签 + 单测 + 文档 | `CompanyAccountingDtos.cs`、`CompanyAccountingEntities.cs`、`FamilyDbContext.cs`、`DatabaseInitializer.cs`、`BankStatementCsvParser.cs`、`CompanyAccountingService.Import.cs`、`CompanyAccountingController.Import.cs`、`ApiService.cs`、`ApiService.CompanyAccounting.cs`、`CompanyImportTab.razor`、`CompanyAccountingPage.razor`、`SharedResources.resx`、`CompanyAccountingBankImportTests.cs`、`CompanyAccountingSchemaTests.cs` | 解析口径（配对列/方向列/正负号、跳过与错误行号、GB18030 与 UTF-8 BOM、分类建议）测试全绿；预览校验与统计、覆盖导入后余额/汇总更新、重复导入判重跳过、同文件相同两笔 occurrence 判重、编辑后指纹保留、手工流水不冲突、账套/账户隔离测试全绿；老库 `CompanyTransactions` 补列幂等测试全绿；浏览器实测上传→预览→取消勾选/改分类→导入→重复预览标已导入 |
| **I11** | （P1 补全）自定义分类管理：按账套新增/删除自定义收入/支出分类（预置合并、`CompanyCategory` 表 + 唯一索引、名称/类型/保留/重名校验、删除保留历史流水、账套隔离）+ `GET/POST/DELETE /categories` + 「分类」页签 + 流水/导入下拉同步 + 单测 + 文档 | `CompanyAccountingDtos.cs`、`CompanyAccountingEntities.cs`、`FamilyDbContext.cs`、`CompanyAccountingService.Categories.cs`、`CompanyAccountingController.Categories.cs`、`ApiService.cs`、`ApiService.CompanyAccounting.cs`、`CompanyCategoriesTab.razor`、`CompanyLedgerTab.razor`、`CompanyImportTab.razor`、`CompanyAccountingPage.razor`、`SharedResources.resx`、`CompanyAccountingCategoryTests.cs`、`CompanyAccountingSchemaTests.cs` | 预置 `Id=null`/`IsPreset=true` 与自定义合并排序、空名/超长/非法类型/保留分类/同类型重名（预置与自定义）校验、不同类型同名允许、删除分类保留历史流水与汇总统计、跨账套不可见/不可删测试全绿；`CompanyCategories` 建表与唯一索引测试全绿；浏览器实测新增分类→流水/导入下拉出现→删除分类→历史流水仍在 |
| **I12** | （P2）发票 OCR 辅助识别：`CompanyInvoiceOcrService`（图片类型/大小/方向校验、只输出 JSON 的提示词、截取 JSON/容错解析/错误转换）+ `POST /invoices/ocr` + 发票表单上传图片预填（不自动保存）+ 单测 + 文档 | `CompanyAccountingDtos.cs`、`CompanyInvoiceOcrService.cs`、`CompanyAccountingController.cs`、`CompanyAccountingController.Ocr.cs`、`FamilyModule.cs`、`ApiService.cs`、`ApiService.CompanyAccounting.cs`、`CompanyInvoicesTab.razor`、`SharedResources.resx`、`CompanyAccountingInvoiceOcrTests.cs` | 图片头/大小/方向/非 PDF 校验、模型输出提取（think 块、Markdown 围栏、嵌套花括号、非 JSON）、金额/税率/日期解析、销项/进项对方映射、超长截断、OVMS 成功/HTTP 错误/不可达/超时/空返回测试全绿；浏览器实测选择图片失败提示友好且不产生数据；颜色校验通过 |
| **I13** | 电子发票原件存储/预览与半自动转记账：发票附件元信息列（老库幂等补列）、附件上传/读取/删除、XML/OFD 结构化解析（PDF 明确不支持自动识别）、匹配流水建议与一键转记账、发票页签附件与转记账 UI、全量备份/恢复纳入公司记账表与附件 + 单测 + 文档 | `CompanyAccountingStorage.cs`、`CompanyAccountingDtos.cs`、`CompanyAccountingEntities.cs`、`FamilyDbContext.cs`、`DatabaseInitializer.cs`、`CompanyInvoiceFileTypes.cs`、`CompanyInvoiceOcrService.cs`、`CompanyAccountingService.Attachments.cs`、`CompanyAccountingService.Conversion.cs`、`CompanyAccountingController.Attachments.cs`、`BackupService.cs`、`RestoreService.cs`、`ApiService.cs`、`ApiService.CompanyAccounting.cs`、`CompanyInvoicesTab.razor`、`download-file.js`、`SharedResources.resx`、`CompanyAccountingInvoiceAttachmentTests.cs`、`CompanyAccountingInvoiceConversionTests.cs`、`CompanyAccountingInvoiceStructuredOcrTests.cs`、`CompanyAccountingBackupTests.cs` | 上传/替换/读取/删除附件与路径穿越、大小/类型/Base64 校验、删除发票清理文件、老库补列幂等、XML/OFD 解析不调用视觉端点与 PDF 拒绝、建议评分/排除已关联、转记账默认值与作废/红冲/已关联拒绝、全量备份恢复附件与旧备份兼容测试全绿；颜色校验通过；浏览器实测附件选择/保存/预览/下载/删除与转记账流程 |
| **I14** | 电子发票 MCP 工具补齐：`baihua_company_invoice_attachment`（读取/保存原件）、`baihua_company_upload_invoice_attachment` / `baihua_company_delete_invoice_attachment`（默认 dryRun + `confirm=true`）、`baihua_company_invoice_transaction_suggestions`、`baihua_company_convert_invoice_to_transaction`（默认 dryRun + `confirm=true`）、`baihua_company_recognize_invoice`（只读识别）+ 单测 + 文档 | `BaihuaCompanyTools.cs`、`BaihuaCompanyMcpToolsTests.cs`、`BaihuaCompanyInvoiceMcpToolsTests.cs`、`AGENTS.md`、`docs/DSH_INTEGRATION.md` | 工具注册名齐全；原件上传/读取（Base64 与 save_path）/替换/删除、参数/格式/大小/路径校验、匹配建议与转记账预览/确认/拒绝规则、XML 识别与 PDF 拒绝测试全绿；11 个工具单测全部通过 |

---

## 十三、测试计划

- 服务层测试：每个测试用临时 SQLite 文件（或独立 InMemory 上下文），不碰真实库；测试结束删除。
- 税费计算：`CompanyTaxCalculator` 纯函数，表驱动断言到分（0.01 容差）。
- 必测用例：
  - 默认账套幂等（并发/重复调用只建一个）；
  - 账户余额：期初 + 收入 − 支出 + transfer 转入/转出；归档不影响历史；有引用不能删；
  - transfer 不计入收支、不计分类统计、不产生待票；
  - 月度/季度/年度边界（12→1 月、Q4→次年 Q1、闰年 2 月）；
  - 发票金额三项联动、±0.01 容差、非法组合 400、同方向同号 409、红冲负数、作废不计税务与待办；
  - 待开票收入：无票在列、挂上作废票仍在列、挂上有效票消失；缺成本票同理；
  - 小规模增值税：总销售额 = 免征额 → 仅专票部分计税；超 1 元 → 全额计税；全普票且未超 → 0；未开票收入按 `÷(1+征收率)` 折算；
  - 一般纳税人：销项 − 可抵扣进项；不可抵扣进项不计；留抵按 0 不为负；
  - 附加税减半 / 不减半；
  - 企业所得税：≤ 300 万按 5%、超过按 25%（按档全额切换，与附录口径一致）；
  - 经营所得：五级累进每个档位边界与速算扣除数；投资者减除费用按季末月数（Q1=3、Q4=12）；
  - CSV：UTF-8 BOM、逗号/引号/换行转义、空值处理；
  - 银行流水 CSV 导入：银行/支付宝（GB18030）/微信（UTF-8 BOM）格式解析、表头定位、配对列/方向列/正负号规则、跳过行与错误行行号、分类与需票建议；预览统计与校验、勾选与覆盖导入后余额/汇总更新、重复导入跳过、同文件完全相同两笔按 occurrence 判重、编辑后指纹保留、手工流水不冲突、账套/账户隔离；老库 `CompanyTransactions` 补 `ImportHash` 列幂等；
  - 自定义分类：预置 `Id=null`/`IsPreset=true`、自定义合并顺序、空名/超长/非法类型/保留分类/同类型重名校验、不同类型同名允许、删除后历史流水与汇总保留原分类、跨账套隔离；`CompanyCategories` 建表与 `(BookId, Type, Name)` 唯一索引；
  - 发票 OCR 与结构化解析：图片头/大小/方向/非 PDF 校验，模型 JSON 提取（think 块、Markdown 围栏、嵌套花括号、非 JSON），金额/税率/日期解析，销项/进项对方映射，超长截断，视觉端点成功/HTTP 错误/不可达/超时/空返回，以及多端点按优先级回退、全部失败汇总报错；XML/OFD 结构化解析（不调用视觉端点）、损坏 XML/OFD 报错、PDF 拒绝；
  - 发票附件与转记账：附件上传/替换/读取/删除与元信息/SHA-256、文件名清洗、空/非法 Base64/不支持类型/超 20 MB/不存在发票校验、路径穿越与缺失文件、发票更新保留附件、删除发票清理文件；老库 `CompanyInvoices` 补 6 列幂等；匹配流水建议评分/排序/排除已关联；转记账默认值与覆盖、作废/红冲负数/已关联/非法账户拒绝；全量备份/恢复公司记账表与附件往返、旧备份不动现有数据；
  - MCP 公司记账：11 个工具注册名齐全；汇总/流水/记一笔/发票/税费估算；电子发票原件上传（预览/确认/替换/删除）、读取（Base64 与 `save_path`）、参数与格式/大小/路径校验、匹配建议与转记账预览/确认/拒绝规则、XML 识别与 PDF 拒绝；
  - 账套隔离：不同 `BookId` 的数据互不可见。
- 每项交付前：`dotnet build services/BaiHua.slnx -c Release` + `dotnet test tests/Baihua.Family.Tests`（涉及 WebUI 再加颜色校验）。

---

## 十四、风险与待确认

| 风险 / 待定 | 处理 |
|---|---|
| 税收政策有期限、有地区差异（小规模 1%、小微 5%、六税两费减半等） | 全部做成可编辑参数并在界面展示默认值与口径；文案注明「以最新政策和主管税务机关为准」 |
| 所得税按流水口径估算，与汇算清缴口径有差异 | UI 显著标注「估算」与未考虑项（亏损弥补、纳税调整、分红个税） |
| 发票与流水弱关联（一笔流水可能多张票，一张票可能对应多笔收款） | 本期一笔票挂一笔流水、一笔流水可挂多张票；待票判断以「是否存在任一有效票」为准；不做核销分摊 |
| 预置分类不够用 | 已支持按账套自定义分类（I11，见 §7.11），流水/导入下拉同步；历史流水按原分类文字保留 |
| 是否需要多账套 | 数据模型从第一天带 `BookId` 并做隔离测试；切换界面放 P2 |
| 默认税参数字段较多 | 税务页签提供「恢复默认」按钮，恢复上表默认值 |
| 发票 OCR 识别不准或视觉服务未启动 | 仅作可选预填辅助、绝不自动保存；视觉端点不可用时给出明确提示（列出已尝试端点），不影响手工录票；PDF 可存原件但不支持自动识别，XML/OFD 走结构化解析 |
| 发票原件附件占用磁盘或备份体积 | 单文件 ≤ 20 MB，仅存一份、替换即删旧文件、删除发票清理；全量备份随 ZIP 导出并仅恢复被备份内发票引用的附件；恢复路径通过 `CompanyAccountingStorage` 校验避免穿越 |

### 2026-12-15 代码评审问题的处理决定（已实现）

> 代码评审发现「不需票收入被计入未开票收入」与「发票 CSV 导出缺少 `from`/`to`」两项口径/契约问题；
> 2026-12-15 已确认口径并落地代码与测试，原问题现状与方案对比记录如下供回溯。

#### 问题 1：未开票收入口径 —— 采用「分类的增值税应税属性」

**原问题**：`GetTaxEstimateAsync` 的 `uninvoicedIncome` 取本季 income 流水中未关联有效销项发票的**全部**流水，
不筛选 `RequiresInvoice`、也不区分类别；银行结息（`利息收入`，导入建议 `RequiresInvoice=false`）等
非增值税应税收入会被折算为未开票销售额，参与 `OtherSales` / 免征额判断，可能让估算在 30 万边界发生跳变。
`RequiresInvoice` 只是「需开票 / 需收票」的待办提醒标记，不等价于「增值税应税」。

**决定**：采用分类属性方案，不借用 `RequiresInvoice`：

- 收入分类增加 `IsVatTaxable`（是否计入增值税销售额）。预置收入分类中 `利息收入`、`政府补贴`、`营业外收入`
  默认 `false`，`主营业务收入`、`其他业务收入`、`其他收入` 默认 `true`；自定义收入分类新建时可指定
  `isVatTaxable`（默认 `true`），支出分类恒为 `true`（不参与该口径）。
- `uninvoicedIncome` 只累计「未关联有效销项发票 + 分类为增值税应税」的本季 income 流水；
  未知或已删除自定义分类按应税处理（偏保守）。`RequiresInvoice` 继续只用于待开票/缺成本票待办。
- 税费估算 `notes` 写明该口径（只统计增值税应税收入分类，利息/补贴/营业外收入默认不计入）。
- 分类页显示每个收入分类的「计入增值税 / 不计入增值税」，新建收入分类时可勾选；老库由
  `DatabaseInitializer` 自动补 `CompanyCategories.IsVatTaxable` 列（默认 1）。
- 数据库字段与 API 字段见 §7.11 / §8 / §9；实现见 `CompanyAccountingService.Tax.cs`、
  `CompanyAccountingService.Categories.cs`、`CompanyTaxCalculator.cs`。

#### 问题 2：发票 CSV 导出补齐 `from` / `to` 日期区间

**原问题**：§9 API 表承诺发票导出支持 `?from=&to=`，但服务与控制器只接收 `year`/`quarter`，
调用方传 `from`/`to` 被**静默忽略**，返回全部或按 `year/quarter` 过滤的数据；§7.8 也只写了 `year/quarter`。

**决定**：补齐发票导出的 `from`/`to`，与流水导出统一：

- `ExportInvoicesCsvAsync` 接收 `from`/`to` 并复用 `ResolveExportRange`；控制器 `GET /export/invoices.csv`
  绑定 `from`/`to`；WebUI `ApiService.DownloadCompanyInvoicesCsvAsync` 同步支持。
- `year/quarter` 与 `from/to` 混用、日期超出 2000–2100、起止颠倒返回 400（不再静默忽略）。
- 导出文件名与流水一致：`company-invoices-2026Q4.csv` / `company-invoices-20260301-20260331.csv` /
  `company-invoices-all.csv`。WebUI 导出按钮仍按年/季度下载，保持不变。
- 文档 §7.8 已同步为也支持 `from`/`to`，与 §9 一致。

### 2026-12-15 代码评审（S1–S8）处理决定（已实现）

> 评审记录见 `docs/COMPANY_ACCOUNTING_REVIEW_2026-12-15.md`；S1–S8 均已确认需要修复并落地，测试由 155 增至 157 全部通过。

| 编号 | 处理 |
|---|---|
| S1 | CSV 配对列金额占位符（`-`/`—`/`–`/`－`/`/`/`／`/`N/A`/`n/a`/`无`）按 0 处理不丢行；单列金额占位符按「金额为空或为 0」报错；保留「收支同时有金额」报错 |
| S2 | `SuggestRequiresInvoice` 上移至 Contracts 的 `CompanyAccountingCategories`；WebUI 手工记账选分类/自定义分类变更时自动联动需票勾选，用户手动修改后不再覆盖 |
| S3 | 一般纳税人 `OtherSales` 仅取票面普票/其他，未开票收入不再并入；`UninvoicedSalesExTax` 仍单列展示；notes 增加按适用税率（6%/13% 等）另行申报提示；小规模口径不变 |
| S4 | 发票页签年份筛选改为可空 `int?` 下拉，增加「全部年份」选项，不再出现清空后 400 |
| S5 | `CreateAccountAsync` 重名改为抛 `CompanyConflictException`（409），与修改接口一致 |
| S6 | 流水服务/控制器/Web 客户端新增可选 `limit`；发票页签下拉只取最近 200 条流水，并对不在列表中的已关联流水提供兜底选项，避免编辑丢关联 |
| S7 | MCP `baihua_company_list_transactions` 移除「month 必须同时传 year」限制，`month` 单独传按当年查询 |
| S8 | `CompanyAccountRequest.SortOrder` 改为 `int?`：`null` 不改，`0` 为合法排序值 |

---

## 十五、附录

### A. 预置分类

**收入（`CompanyAccountingCategories.Income`）**：
`主营业务收入`、`其他业务收入`、`利息收入`、`政府补贴`、`营业外收入`、`其他收入`

> 增值税应税默认口径：`主营业务收入`、`其他业务收入`、`其他收入` 计入；`利息收入`、`政府补贴`、`营业外收入` 默认不计入（见 §7.5 / §7.11）。

**支出（`CompanyAccountingCategories.Expense`）**：
`营业成本`、`外包服务`、`云服务与软件`、`办公费`、`差旅费`、`市场推广`、`房租物业`、`水电网络`、`工资社保`、`银行手续费`、`税费`、`咨询服务`、`业务招待`、`其他支出`

**内部转账（`transfer`）**：分类固定为 `内部转账`，不计入收支统计。

### B. 经营所得个人所得税税率表（年度）

| 全年应纳税所得额 | 税率 | 速算扣除数 |
|---|---|---|
| 不超过 30,000 元 | 5% | 0 |
| 30,000 – 90,000 元 | 10% | 1,500 |
| 90,000 – 300,000 元 | 20% | 10,500 |
| 300,000 – 500,000 元 | 30% | 40,500 |
| 超过 500,000 元 | 35% | 65,500 |

### C. 默认税务参数速查

| 参数 | 默认 |
|---|---|
| 增值税身份 | 小规模纳税人 |
| 所得税主体 | 有限责任公司（企业所得税） |
| 小规模征收率 | 1%（3% 减按 1%，至 2027-12-31） |
| 季度免征额 | 300,000 元（不含税） |
| 附加税合计 / 减半 | 12% / 减半（实际 6%） |
| 企业所得税（小微） | 应纳税所得额 ≤ 300 万 → 实际 5%；否则 25% |
| 经营所得投资者减除费用 | 5,000 元/月 |

> 免责声明（UI 与 MCP 输出均带）：以上为内部经营测算的默认口径，税率与优惠政策可能调整，且地方执行口径存在差异；实际申报请以主管税务机关要求和代账会计意见为准。
