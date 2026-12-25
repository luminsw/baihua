# 股票账本 API 与配置参考

> 代码位置：`services/Baihua.Modules.Family/Controllers/Stock/StockPortfolioController.cs`、
> `Services/Stock/StockPortfolioService.cs`、`services/Baihua.Contracts/Stock/PortfolioDtos.cs`。
> 本文按 2026-12-09 的代码实况整理，改端点时请同步更新。

## 一、通用约定

| 项 | 约定 |
|---|---|
| 路由前缀 | `/api/stock`（控制器 `[Route("api/stock")]`）；**注意 `GET /api/stock/trade-plan` 不在 `/portfolio/` 下** |
| 认证 | 与其它 API 一致（WebUI 用 `/api/auth/cli-token` 取 token）；本机直连 8788 的只读 GET 可直接调 |
| JSON | HTTP 响应 camelCase；**备份/导出文件用 PascalCase**。`GET /portfolio/export` 与 `POST /portfolio/backup` 共用**同一份** `Utf8JsonWriter` 流式实现，口径由 `StockLedgerExportStyle.Api / .File` 切换；字段集合与顺序完全一致，恢复端大小写不敏感，两种都能灌回来（见 §3.5） |
| 日期 | 查询参数 `yyyy-MM-dd`；`from` / `to` 都是**日历日闭区间**（`to` 当天任意时刻都算，实现是 `< to.AddDays(1)`） |
| 写操作 | 返回 `StockMutationResult { Success, Message }`；失败不是抛异常就是 `Success=false`，**不会静默成功** |
| 慢请求 | `StockTimingFilter` 只挂本控制器，超过 `Stock:SlowRequestMs`（默认 2000ms）记 warn；指标由 `StockMetricsService` 按 `endpoint` / `outcome` 出序列 |
| 行情/K 线指标 | `stock.quote.requests` / `stock.kline.attempts` 的 `outcome` 是**三态**：`success`（拿到数据）/ `nodata`（源正常但这只票没数据：代码不存在、停牌、区间无交易日）/ `failure`（源不可用：传输失败、非 2xx、结构改版）。**只有 `failure` 该拉低成功率**——可用性 = `success / (success + failure)`，`nodata` 不进分母。计数是 `CUMULATIVE`，进程重启后归零，前后快照直接相减会出现负数，看趋势要用 `rate()` 或看绝对值 |
| 源冷却（主动退避） | 某个源连续 `failure` 后进入冷却（首次 60s，连续失败按 60s→120s→240s 翻倍，封顶 10 分钟）；`success` / `nodata` **立刻解冻并清零**。冷却中的源只有在「还有别的源不在冷却」时才跳过，**全部冷却时一律全试**。被跳过的尝试记 `stock.source.cooldown_skips{source}`，**不记 outcome**（既不算成功也不算失败，否则可用性分母被自己制造的重试次数污染）。维度是「源 + 端点」：行情的 `eastmoney` 与 K 线的 `东财` 互不影响（实测 push2 与 push2his 会各自独立地挂）。进程内状态，多实例各算各的 |
| 错误 | 500 时返回 `{ "error": "..." }`；导出已开始写流后失败只能记日志（HTTP 状态码已发出，表现为「文件不完整」） |

## 二、`Stock` 配置段

`services/Baihua.Server/appsettings.json` / `Baihua.Web/appsettings.json` 里**目前没有显式 `Stock` 段**，全部走代码默认值。
要改就在发布目录的 `appsettings.json` 里自行加一段，或用环境变量 `Stock__SnapshotHour=16` 之类覆盖。
`bh build` 已比对 `appsettings.json` 指纹，publish 自带模板覆盖时会还原并另存 `appsettings.json.new`。

| 键 | 默认 | 取值 / 钳制 | 作用 |
|---|---|---|---|
| `Stock:SnapshotHour` | `15` | `Math.Clamp(0,23)` | 日终快照每天几点记（收盘后 15:10） |
| `Stock:SnapshotMinute` | `10` | `Math.Clamp(0,59)` | 同上 |
| `Stock:BackupEnabled` | `true` | bool | 自动备份开关 |
| `Stock:BackupKeep` | `14` | `Math.Clamp(1,365)` | 保留最近多少份备份 |
| `Stock:BackupDirectory` | `%BAIHUA_HOME%\backups` | 路径 | **建议指到另一块盘 / NAS**：默认与 SQLite 库同盘，`GET /portfolio/backups` 会回显 `layout.sameVolume` |
| `Stock:SlowRequestMs` | `2000` | double，毫秒 | 慢请求日志阈值；测试注入 1ms 可验证告警路径 |
| `Stock:CooldownBaseSeconds` | `60` | 秒，>0 才生效，上限 365 天 | 某个源首次 failure 后的冷却时长（主动退避）。换网络环境后主源恢复时，可调小避免长期被冷落 |
| `Stock:CooldownMaxSeconds` | `600` | 秒，>0 才生效，上限 365 天 | 连续失败的退避上限；小于 base 时按 base 处理 |

冷却相关的两个键缺失、非数字、<=0 或 NaN 时**各自**回退默认值（60s / 10min），非法值不会变成 0 秒或负数——
0 会让冷却形同虚设，负数会让 `Until` 落在过去、退避彻底失效且不报错。单测见
`tests/Baihua.Family.Tests/Services/StockSourceCooldownConfigTests.cs`。

`%BAIHUA_HOME%` 默认 `%USERPROFILE%\.baihua`，可用 `BAIHUA_DATA_HOME` 覆盖。

## 三、端点总表

### 3.1 组合与持仓

| 方法 / 路径 | 参数 | 返回 | 边界与坑 |
|---|---|---|---|
| `GET /portfolio` | — | `StockPortfolioResponse` | 持仓 / 现金 / 出入金三表全量内存聚合 + 实时行情；含权重、规则提示。是所有页面里最重的一个 |
| `GET /portfolio/accounts` | — | `List<string>` | 持仓表与流水表的账户名去重并集，天然有界 |
| `GET /portfolio/cash` | — | `List<StockCashDto>` | 每账户一行，天然有界 |
| `POST /portfolio/cash` | `StockCashRequest` | `StockMutationResult` | 直接设定某账户现金 |
| `POST /portfolio/holdings` | `StockHoldingRequest` | `StockMutationResult` | 新增持仓 |
| `POST /portfolio/holdings/{id:int}` | `id` + `StockHoldingRequest` | `StockMutationResult` | 修改持仓 |
| `DELETE /portfolio/holdings/{id:int}` | `id` | `StockMutationResult` | 删除持仓 |
| `POST /portfolio/sell` | `StockSellRequest` | `StockMutationResult` | 卖出登记，结转已实现盈亏 |
| `POST /portfolio/dividend` | `StockDividendRequest` | `StockMutationResult` | 分红登记 |
| `POST /portfolio/bonus` | `StockBonusRequest` | `StockMutationResult` | 送股 / 配股登记 |
| `POST /portfolio/import` | `StockImportRequest` | `StockImportResult` | 组合导入 |
| `POST /portfolio/trades/import` | `StockTradeImportRequest` | `StockTradeImportResult` | 成交流水批量导入 |

### 3.2 资金（出入金）

| 方法 / 路径 | 参数 | 返回 | 边界与坑 |
|---|---|---|---|
| `GET /portfolio/capital` | `StockCapitalFlowQuery`（见 §四） | **`StockCapitalFlowPageDto`** | **2026-12-09 起由 `List<...>`（倒序 `Take(200)`）改为分页**，外部调用方需适配；汇总按过滤后全量算 |
| `POST /portfolio/capital` | `StockCapitalFlowRequest` | `StockMutationResult` | 入金加到账户现金，出金从现金扣（**现金不足直接拒绝**，避免账面对不上）；金额恒为正，方向由 `Type` 决定 |
| `POST /portfolio/capital/transfer` | `StockCapitalTransferRequest` | `StockMutationResult` | 一次写两条配对流水（`transfer_in` / `transfer_out`），**组合本金不变** |
| `DELETE /portfolio/capital/{id}` | `id` | `StockMutationResult` | 删除并反向冲回现金 |

`Type` 实际有四种：`deposit` / `withdraw` / `transfer_in` / `transfer_out`。
实体注释只写了前两种，但**本金口径只认 `deposit` 与 `withdraw`**：转账是账户间搬钱，不计入 `DepositAmount` / `WithdrawAmount` / `NetAmount`。

### 3.3 快照

| 方法 / 路径 | 参数 | 返回 | 边界与坑 |
|---|---|---|---|
| `GET /portfolio/snapshots` | `days`（默认 180） | `StockSnapshotSeriesDto` | `days` 钳到 **1..3650**（十年）；`days<=0` 按 180。返回按日期升序、已把多账户汇总成一天一行 |
| `POST /portfolio/snapshots` | — | `StockMutationResult` | 手动补记当天（定时任务每天收盘后自动记） |
| `POST /portfolio/snapshots/backfill` | `StockSnapshotBackfillRequest` | `StockSnapshotBackfillResult` | 历史快照补录；**不可回溯的现金会在 `Warnings` 里显形**，不会补造数据 |
| `DELETE /portfolio/snapshots/{date}` | `date` | `StockMutationResult` | 只删这一天 |

### 3.4 分析与复盘

| 方法 / 路径 | 参数 | 返回 | 边界与坑 |
|---|---|---|---|
| `GET /portfolio/performance` | — | `StockPerformanceDto` | 区间收益 / 净值 |
| `GET /portfolio/rule-review` | `days`（默认 60） | `StockRuleReviewDto` | `days` 钳到 **5..365**；信号最多 **500** 条，超出时 `Truncated=true` + `Notes` 说明（见 §五） |
| `GET /portfolio/ai-review` | `days`（默认 90） | `StockAiReviewDto` | `days` 钳到 **5..365**；建议最多 **500** 条、K 线最多 **40** 个代码；`Notes` 会列出截断与样本不足 |
| `GET /portfolio/rule-tuning` | `days` / `thresholds`（逗号分隔）/ `minHoldings` | `StockRuleTuningDto` | `days` 钳到 **30..730**；信号最多 **1000** 条、快照明细最多 **3000** 条，超出时 `Truncated=true` + `Notes`；`QualityCounts` 给 high/medium/low 三档样本数，每个候选档与基准都带 `HighOnly`（只用 high 样本重算，**只嵌一层**） |
| `GET /portfolio/trade-replay` | `days=120` / `threshold=0.40` / `windowAnchor` | `StockTradeReplayDto` | 逐日回放；窗口起点股数反推为负的代码会**当天不计入**并在 `Notes` 显形；`QualityCounts` + 逐日 `Quality` + high 档六项统计（`HighSampleCount` / `HighFlaggedCount` / `HighMeasured20` / `HighAvgForward20Pct` / `HighBaselineAvgForward20Pct` / `HighDownRate20`） |
| `GET /trade-plan` | `codes`（逗号分隔）/ `maxPositionPct` | `StockTradePlanResponse` | **路径不在 `/portfolio/` 下**；代码数有上限 `MaxPlanCodes` |
| `GET /portfolio/diagnostics` | — | `StockDiagnosticsDto` | 数据体检（现金缺失、流水缺失等） |
| `GET /portfolio/pnl-attribution` | — | `StockPnlAttributionDto` | 盈亏归因 |
| `GET /portfolio/reconciliation` | — | `StockReconciliationDto` | 对账（吃七表全量，**不吃 `?since` 增量**）；每条 `Items` 带回 `HoldingCostValue` / `LedgerCostValue` / `CostValueDiff`，判定同时核对单价与「成本价 × 股数」，容差 `max(0.01, 股数×1e-6)` |
| `GET /portfolio/fees` | — | `StockFeeSettings` | A 股主板 / ETF / 可转债 / 港股通四套费率 |
| `POST /portfolio/fees` | `StockFeeSettings` | `StockFeeSettings` | 保存费率 |
| `POST /portfolio/fees/reset` | — | `StockFeeSettings` | 恢复默认费率 |

### 3.5 流水、备份、导出、恢复

| 方法 / 路径 | 参数 | 返回 | 边界与坑 |
|---|---|---|---|
| `GET /portfolio/trades` | `StockTradeQuery`（见 §四） | `StockTradePageDto` | 四维过滤 + 分页；汇总（买/卖/费用/已实现）按**过滤后全量**算，翻页不变 |
| `POST /portfolio/backup` | — | `StockBackupResultDto` | 写 PascalCase + 缩进的明文备份文件；先写 `.json.tmp` 再原子替换，中途失败不会留下半个可见备份；空账本不写文件 |
| `GET /portfolio/backups` | — | `StockBackupListDto` | 回显 `layout.sameVolume`（`same` / `different` / `unknown`）+ `hint`；Linux 上路径都是 `/`，分不出挂载点时诚实给 `unknown` |
| `GET /portfolio/export` | `since`（UTC，ISO 8601，**需 URL 编码**） | **流式 JSON（camelCase，无缩进）** | `?since=` 只过滤**流水型表**（持仓 / 现金仍全量）；`mode=incremental` 档**禁止 `replace` 恢复**。事务内逐行写、按 64KB 分批异步落流，内存不再 O(全表)；WebUI「账本备份 → 导出范围」可选整本 / 7 天 / 30 天 / 自定义起点 |
| `POST /portfolio/restore` | `StockLedgerRestoreRequest` | `StockLedgerRestoreResult` | `Confirm=false` 只预检不改数据；`replace` 会先清空七表 |

### 3.6 行情与持仓分析报告（2026-12-25 新增）

| 方法 / 路径 | 参数 | 返回 | 边界与坑 |
|---|---|---|---|
| `GET /reports` | `limit`（默认 20，钳到 1~100）/ `format` / `code` / `tag` | `StockReportListDto` | 只回元数据、**不含 `content`**；按 `CreatedAt` 倒序、同毫秒按 `Id` 倒序；`total` 是**过滤后**总数；`code` / `tag` 按逗号分隔精确匹配 |
| `GET /reports/{id:int}` | `id` | 报告正文原文 | `html` → `text/html; charset=utf-8`，`md` → `text/markdown; charset=utf-8`；不存在 404。正文**原样输出、不转义**（研报常带图表与内联脚本，转义会让浏览器打开变纯文本） |

**写面只经 MCP 工具**（`BaihuaStockTools`，工具名 `baihua_stock_report_*`），这里不提供保存 / 删除路由，避免扩大未授权的写入口：

| 工具 | 作用 |
|---|---|
| `baihua_stock_report_save` | 存一份 `md` / `html` 全文；可带 `summary` / `author` / `codes` / `asOf` / `tags` / `sourceTools`；返回带 `id` 的元数据。纯记录型数据，不带 `confirm`；一次保存一条快照，修订另存不覆盖 |
| `baihua_stock_report_list` | 列举元数据（不含全文），支持 `format` / `code` / `tag` 过滤 |
| `baihua_stock_report_get` | 按 `id` 读全文 |
| `baihua_stock_report_delete` | `confirm=false` 预览、`confirm=true` 才删 |

数据落在独立表 `StockAnalysisReports`（`DatabaseInitializer` 自动补表，**不给已有表加列**），
不参与任何组合计算；正文上限 50 万字符，`codes` 只保留 6 位数字、非法项丢弃而非整条报错。
设计取舍见 `docs/superpowers/specs/2026-12-25-stock-analysis-report-storage-design.md`。

## 四、分页口径（`trades` 与 `capital` 共用）

两个查询都实现 `Normalize()`，规则由 `StockPaging` 统一提供，纠正过什么写进返回 DTO 的 `Hint`：

| 项 | 规则 |
|---|---|
| `page` | `< 1` 归 1 |
| `pageSize` | `<= 0` 用默认 **100**；`> 500` 钳到 **500**（要全量请走导出） |
| `from` / `to` | 归一到日历日；反了自动对调；`to` 闭区间 |
| 越界页 | 返回空 `Items`，但 `Total` / `TotalPages` 照报，前端不会把「翻过头」显示成「没有数据」 |
| 排序 | 日期倒序、同日 `Id` 倒序 |
| 汇总 | 按过滤后的全量算，**不是本页** |

`StockTradeQuery` 过滤维度：`code` / `account` / `from` / `to`；汇总：买额 / 卖额 / 费用 / 已实现盈亏。
`StockCapitalFlowQuery` 过滤维度：`account` / `type`（大小写不敏感）/ `from` / `to`；汇总：入金 / 出金 / 净入金（**转账不计入**）。

> **破坏性变更提示**：`GET /portfolio/capital` 的响应从数组变成 `StockCapitalFlowPageDto`（`items` / `total` / `page` / …）。
> WebUI 的 `ApiService` 与 `StockAdvisor.razor` 已同步；第三方调用方需要相应改解析。

## 五、采样上限与截断回显

分析类端点为了控制 K 线请求量会取采样，**以前是静默截断，现在统一回显**（`StockSampling.Trim`）：

| 端点 | 上限 | 回显 |
|---|---|---|
| `rule-review` | 500 条信号 | `Truncated` + `Notes` |
| `ai-review` | 500 条建议 / 40 个代码 | `Truncated` + `Notes`（多条说明） |
| `rule-tuning` | 1000 条信号 / 3000 条快照明细 | `Truncated` + `Notes` |

判定方式是「按 `max+1` 取数，多出一条才算截断」——**恰好等于上限时不能误报**（以前 `ai-review` 用 `>=` 判断，恰好 500 条会谎称只统计了最近 500 条）。
看结论时先看 `Truncated` / `Notes`：为 `true` 时结论只覆盖最近一批样本，不能当全量复盘。

## 五·五、样本可信度分档（`rule-tuning` / `trade-replay`）

两个端点共用 `StockSampleQuality.Of(weightBase, sharesVerified, anchorReliable, sharesMismatch)`：

| 档 | 判定 |
|---|---|
| `high` | 分母是当天快照总资产 **且** 股数被快照明细校验过（对得上） |
| `medium` | 快照分母但当天没明细可校验；或缺现金但股数对得上 |
| `low` | 现金为负 / 只有早期信号（分母不可考）/ **股数对不上** / 窗口锚点反推为负 |

- **「对不上」比「没校验」更低一档**：已知股数是错的，比不知道更不可信。
- 调参的 high 档**只由分母口径决定**（样本股数直接取自快照明细，天然可信）；回放才引入「股数是否被校验」。两个端点的 high 口径因此不完全等价。
- 调参候选的 `HighOnly` **只嵌一层**（内层 `HighOnly=null`），避免序列化无限递归；high 的 `Edge20Pct` 减的是 **high 档自己的基准**，不是全样本基准。
- high 档无样本时计数为 `0`、均值与超额为 `null`（显示「—」），**不用 0 冒充**「涨跌恰好为 0」。
- 真实账本里 high 档通常极少（回放日历含全部 K 线日，没有快照明细的日子一律未校验）。**high 样本 < 10 条时只当方向参考**，`Notes` 会显式提示。

## 六、仍然没有做的

- `GET /portfolio`（组合总览）、`GET /portfolio/diagnostics`、`reconciliation` 等聚合端点仍是全量内存聚合，没有分页概念，也不适合分页。
- 导出事务内**持仓与全量流水仍需读入内存**（自体检 `BuildReconciliation` 要按 (账户,代码) 分组重放，没法逐行算）；其余五表逐行流式写。流式写入让事务持续时间与输出大小成正比，大账本下写事务会比「先取完再写」占得久，换来的就是内存不再 O(全表)。
- 分析类端点的采样上限是固定常量，不能通过查询参数调整。
- `GET /portfolio/capital` 响应由数组变分页对象仍是**破坏性变更**，WebUI 已同步，第三方调用方需改解析；没有做兼容开关。

> 实现提示：`StockPortfolioService.GetExportAsync()` 只是 `WriteExportAsync()` 的薄包装（流式写进 MemoryStream 再反序列化），**生产路径一律走 `WriteExportAsync`**。新增导出字段时只改流式实现一处，测试里的「顶层属性名与 DTO 反射全集比对」会拦住漏同步。

> 本文为代码维护记录，不构成投资建议。
