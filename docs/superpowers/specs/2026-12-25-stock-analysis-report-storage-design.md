# 设计规格：百花 MCP 行情与持仓分析报告存储（2026-12-25）

## 1. 背景与目标

当前百花 MCP 股票工具组（`BaihuaStockTools`）只有「取数 + 账本写」两类能力：
`portfolio` / `advisor` / `valuation` / `backtest` / `shadow` / `allocation` 等负责把原始账本与行情喂给 AI，
写类工具只改账本本身。AI 每次做完行情与持仓分析，结论留在对话里就消失了——
人无法回看「上次那份分析说了什么」，下一次分析的 AI 也拿不到上一次的判断，无法形成连续的投资复盘线索。

**目标**：给 MCP 增加一组报告存取工具，让 AI 分析完直接把成果（Markdown 或 HTML 全文）存进百花，
并让人和其它 AI 都能读到。

**非目标**（明确不做，避免范围发散）：
- 不做 WebUI 页面 / 菜单 / 图表渲染，只提供只读 HTTP 端点让人用浏览器或 curl 直接打开原文；
- 不做报告自动生成、定时分析、AI 摘要抽取（存什么由调用方决定）；
- 不改任何已有表结构，不改账本写入逻辑，不引入模块间 HTTP 调用；
- 不做版本历史 / 差异对比（一次保存 = 一条独立报告，需要修订就新增一条）；
- 不做全文检索（列举 + 按 id 读取已满足「人和其它 AI 参考」）。

## 2. 方案与取舍

采用**独立表 + MCP 工具 + 只读 HTTP 端点**：

| 层 | 内容 | 为什么 |
|---|---|---|
| 存储 | SQLite 新表 `StockAnalysisReports` | 与「单一 SQLite 库」架构一致；`DatabaseInitializer` 只补缺失表、不给已有表加列，独立成表是唯一不改老库的路径；备份 / 迁移自动覆盖 |
| AI 侧 | `BaihuaStockTools` 新增 4 个工具 | 工具组已有 `.WithTools<BaihuaStockTools>()` 注册，无需动 `Program.cs` |
| 人侧 | `GET /api/stock/reports/{id}` 返回原文 | HTML 报告用浏览器打开即渲染，Markdown 返回纯文本；零前端改动 |

被否掉的两个方案：只存 DB 无端点 → 人必须依赖 MCP 客户端，不满足「以备人参考」；
直接落地文件 → 脱离数据库备份体系，多机 / 迁移要额外同步，与本仓库 CONFIG_STORAGE_ARCHITECTURE 的方向相反。

**格式**：`Format` 取 `md` / `html`（小写），正文 `Content` 存全文、不做转义、不截断；
端点按格式给 `text/markdown; charset=utf-8` 或 `text/html; charset=utf-8`。

**为什么写工具不加 `confirm`**：股票账本类写工具（买入 / 卖出 / 现金 / 政策）都带 confirm 门槛，
因为改的是会驱动规则结论的钱与仓位；本报告表是**纯追加的记录型数据**，不参与任何账本计算，
且不覆盖既有记录（`Save` 只新增）。这与 `baihua_vault_write_note` / `baihua_local_model_register`
（同样不带 confirm 的记录型写）一致。删除是唯一破坏性操作，保留 `confirm` 门槛。

## 3. 数据模型

新实体 `StockAnalysisReport`（`services/Baihua.Data/Entities/Family/StockEntities.cs` 追加，
`FamilyDbContext` 加 `DbSet<StockAnalysisReport> StockAnalysisReports`）：

| 字段 | 类型 | 说明 |
|---|---|---|
| `Id` | int (Identity, PK) | 报告 id，MCP 与 HTTP 都按它定位 |
| `Title` | string | 标题，必填，最长 200 |
| `Format` | string | `md` / `html`，必填 |
| `Content` | string | 正文全文，必填 |
| `Summary` | string | 一句话摘要 / TL;DR，可选，最长 1000 |
| `Author` | string | 产出者标识（模型名 / agent 名 / 人名），可选，最长 100 |
| `Codes` | string | 关联标的，逗号分隔的 6 位代码，可选，最长 500；用字符串而非关联表，报告只是快照式文本，不需要外键级完整性 |
| `AsOf` | DateTime? | 报告所依据行情的时点（如盘中 11:12 或收盘日），可空 |
| `Tags` | string | 逗号分隔标签，可选，最长 300；便于「持仓体检 / 每日简报」分类 |
| `SourceTools` | string | 生成时调用过的 MCP 工具名（逗号分隔），可选，最长 500；让后来的 AI 知道结论的证据来源 |
| `ContentLength` | int | 正文字符数，由服务端计算，列举时不返回全文也能看出体量 |
| `CreatedAt` | DateTime | 写入时间（本地时间，与账本实体一致） |

不存 `UpdatedAt`：报告是一次性快照，不做原地修改（修订 = 新增一条）。

## 4. 契约（放 `Baihua.Contracts/Stock`）

按项目「WebUI 与后端共享数据类型必须放 Contracts」的规矩，DTO 定义在
`services/Baihua.Contracts/Stock/StockReportDtos.cs`：

- `StockReportSaveRequest`：`Title` / `Format` / `Content` / `Summary?` / `Author?` / `Codes?` / `AsOf?` / `Tags?` / `SourceTools?`
- `StockReportDto`：上述字段 + `Id` / `ContentLength` / `CreatedAt`，**含全文**
- `StockReportListItemDto`：同上但**不含 `Content`**（列举只回元数据，避免一次把 N 篇全文喂给模型）
- `StockReportListDto`：`Items` / `Total` / `Returned` / `Truncated`
- `StockReportResult`：`Ok` / `Error?` / `Report?`（保存成功时回带 id 的精简元数据）

校验统一放在 `StockAnalysisReportService.Validate`（静态、公开），保存与预览共用一份，避免两个口径：
标题非空且 ≤200；`format` 归一到小写后只能是 `md` / `html`；正文非空且 ≤500,000 字符；
`Codes` 用 `StockCodeInput.Parse` 归一（非法代码直接丢弃而不是整条报错）；`Summary` ≤1000、`Author` ≤100、
`Tags` ≤300、`SourceTools` ≤500；`AsOf` 年份须在 2000–2100。

## 5. MCP 工具契约

全部挂在 `BaihuaStockTools`（构造函数新增可选参数 `StockAnalysisReportService? reports = null`，
保持现有测试的构造调用不破；为空时四个工具返回 `{ok:false, error:"报告服务未配置"}`）：

| 工具 | 参数 | 返回 |
|---|---|---|
| `baihua_stock_report_save` | `title, format, content, summary?, author?, codes?, asOf?, tags?, sourceTools?` | `{ok, report}`（含 id）；失败 `{ok:false, error}` |
| `baihua_stock_report_list` | `limit=20`（1–100）, `format?`, `code?`, `tag?` | `{ok, reports:{items, total, returned, truncated}}`，按 `CreatedAt` 倒序，`items` 不含全文 |
| `baihua_stock_report_get` | `id` | `{ok, report}` 含全文；不存在 `{ok:false, error}` |
| `baihua_stock_report_delete` | `id, confirm=false` | 预览 `{ok:true, dryRun:true, change}`，`confirm=true` 才删并返回 `{ok, removed}` |

`code` 筛选按 `Codes` 字段的逗号分隔精确匹配，`tag` 同理；`format` 大小写不敏感。
所有工具统一 `try/catch` 回 `{ok:false, error}`，与现有工具一致；JSON 用 `JsonSerializerOptions.Web`。

## 6. HTTP 端点（人侧）

新增 `Controllers/Stock/StockAnalysisReportController.cs`，`[Route("api/stock/reports")]`：

- `GET /api/stock/reports` → 最近报告列表（元数据，`limit` 默认 20）
- `GET /api/stock/reports/{id}` → 按 `Format` 返回 `Content` 原文：
  `html` → `text/html; charset=utf-8`，`md` → `text/markdown; charset=utf-8`；
  不存在返回 404。

**只读**，不提供写入 / 删除的 HTTP 路由：写面只经 MCP，避免扩大未授权的写入口。
HTML 正文由 AI 提供，端点原样输出——这是局域网内网工具、内容与既有知识库笔记同等信任级别；
不加净化是为了不破坏图表与内联脚本（研报常带 ECharts）。

## 7. 装配

- `FamilyModule.RegisterServices` 加 `services.AddSingleton<StockAnalysisReportService>();`
- `FamilyDbContext` 加 DbSet；`DatabaseInitializer` 会自动在建库 / 补表时带上它，**无需写迁移**
- `Program.cs` 无需改（`BaihuaStockTools` 已注册）

## 8. 测试计划（TDD）

新增 `tests/Baihua.Family.Tests/Services/Mcp/BaihuaStockReportTests.cs`，
沿用 `PooledDbContextFactory<FamilyDbContext>` + `EnsureCreatedAsync` 内存库：

1. 保存 md 后能按 id 读回全文、格式、标题、作者、`ContentLength`
2. 保存 html 后 Content 不被转义 / 截断
3. `format` 大小写与非法值（大写 `HTML` 应归一；`pdf` 应拒绝且不落库）
4. 空标题 / 空正文 / 超长正文被拒且不落库
5. 列举不返回 `content` 字段、按时间倒序、`limit` 生效且 `truncated` 正确
6. 按 `code` / `tag` / `format` 过滤，非法代码归一
7. 删除预览不落库，confirm 后确实删除；删不存在的 id 返回 false
8. 服务未配置时四个工具都返回 `{ok:false, error:"报告服务未配置"}`
9. MCP 层端到端：`report_save` → `report_list` → `report_get` → `report_delete`

## 9. 验收标准

- `dotnet build` 无新增警告 / 错误；
- `Baihua.Family.Tests` 全量绿（含新增用例）；
- `docs/STOCK_API_REFERENCE.md` 补上新工具与端点；
- 不改任何已有表结构、不改 `Program.cs`、不引入模块间 HTTP。

## 10. 自审

- **占位符**：无 TBD / 待定字段；所有字段名与类型已定。
- **一致性**：写工具 confirm 例外已给出依据；`DateTime` 用本地时间、`JsonSerializerOptions.Web`、
  `try/catch` 返回 `{ok:false,error}`、独立成表、DTO 放 Contracts，均与现有代码一致。
- **范围**：不含 WebUI / 自动生成 / 版本历史 / 全文检索，已列入非目标。
- **歧义**：`Codes` 用字符串而非关联表、`SourceTools` 只是文本、HTML 不净化，三处均已说明取舍。
