# 股票持仓账本 P1 Review 后续建议（已评估）

> 日期：2026-12-08（评估执行同日）　范围：`Baihua.Modules.Family` Stock 子模块 + `Baihua.Web` 的 `/stock-advisor`
> 结论：百花未上线、无外部老库，**不为兼容保留补丁代码**；本轮只做数据安全验证与测试补强，其余建议按需再做。

## 一、已落地

### P1 修复（前一轮 review）

| commit | 内容 |
|---|---|
| `daa07e7` | 覆盖导入同账户同代码误删持仓（数据丢失级）；深市 B 股 `200xxx` secid 前缀 |
| `1ec633e` | 零股（导入/送股）持仓可保持原量编辑；删未用 `ToSymbol` |
| `c788a07` | 行情批量拉取前按代码去重 |
| `f3bd2d8` | 导入命中他账户同代码不再串改（**该语义已被 `e0c17e4` 的「多账户共存」取代**） |
| `e0c17e4` | 持仓唯一键 `Code` → `(Code, Account)`；StockTrade 增 Account；幂等迁移；前端按账户卖出/显示 |

### 本轮评估后执行（2026-12-08）

| 项 | 处理 |
|---|---|
| **兼容迁移代码删除** | `DatabaseInitializer.MigrateStockSchemaAsync`（`e0c17e4` 引入的手写老库迁移）与 `StockSchemaMigrationTests` 一并删除：未上线无外部老库，真实库 `baihua.db` 的股票两张表为 0 行，直接 DROP 重建即到新 schema，无需保留兼容层 |
| **真实库演练** | 实测确认 `baihua.db` 中 `StockHoldings`/`StockTrades` 仍是旧 schema（唯一索引 `Code` 单列、`StockTrades` 无 `Account`）且 0 行数据；DROP 后由新构建启动时按新模型重建（联合唯一索引 + `Account` 列） |
| **测试补强** | 新增：① Import Replace 多账户多代码组合场景（账户隔离 + 跨账户同代码共存 + 新代码追加同时发生）；② 事务回滚失败注入（SQLite 触发器 ABORT 导入中途异常，断言删除被回滚、不留半份账本）；③ 卖出费用口径金额级断言（佣金/过户/印花税逐项到分 + 实际费用覆盖估算） |
| **行情日志降噪** | `FetchQuotesCoreAsync` 区分「停牌/无现价」（`f2` 非数字，Information）与「接口未返回的代码」（代码或前缀错误，Warning 列出具体代码） |

## 二、评估后搁置（按需再做）

### 1. 买入流水费用口径「近似双计」

- **位置**：`StockPortfolioService.AddAsync`
- **现状**：`CostPrice` 为券商摊薄成本（已含买入费用），流水净价由 `EstimateBuyFee` 反推，`Fee` 为近似值。
- **结论**：**搁置**。持仓成本/盈亏不受影响；只有做精确回测（设计文档 P4，标注「可选」）时才值得按「实际成交金额/费用」字段精确化。

### 2. 导入不写交易流水 / Replace 后流水与持仓对不齐

- **位置**：`StockPortfolioService.ImportAsync`
- **结论**：**维持快照语义**（方案 A）。导入是券商对账单快照，历史归因以导入前流水为准；等回测落地时再考虑「期初调整」流水。

### 3. `StockImportResult.Skipped` 语义与回显

- **位置**：`Baihua.Contracts.Stock.StockImportResult.Skipped`；前端 `StockAdvisor.razor`
- **结论**：**搁置**。低风险低收益，与下一次导入 UI 迭代一起做。

### 4. 前端首屏串行加载

- **位置**：`StockAdvisor.razor` 的 `OnInitializedAsync`
- **结论**：**搁置**。收益明显但有 Blazor Server 生命周期踩坑风险（`OnAfterRenderAsync` 内 `InvokeAsync(StateHasChanged)` 自等待死锁，历史有坑）；实际感知到慢再改。

### 5. S2/S3/S4 卖出规则 与 6. 数据落库（P2 地基）

- **位置**：`docs/STOCK_V2_DESIGN.md` §三/§四
- **结论**：**按需投入**。合计 1–2 周工程量；设计文档自身也警告「5 万本金别过度工程」。只有真要用这套规则选股/验证有效性（P2 快照 → P3 规则 → P4 回测）时再启动，启动顺序为先落库后规则。

## 三、健壮性备注（已知，不阻塞）

- **多持仓行情串行分块**：`FetchQuotesCoreAsync` 每 80 个 secid 串行请求；持仓很多时延迟叠加，可并行化分块（注意东财限流）。
- **券商列序强依赖**：`StockImportParser` 以代码列后固定偏移取列（`OffsetShares=2` 等）；不同券商/版本列序不同会错位，应对多家真实样本回归。
- **代码前缀映射边界**：`StockAdvisorService.ToSecId` 覆盖 6/9/5→1，0/3/1/2/4/8→0，其余→1；北交所/新代码段出现时按需扩展并加契约测试（现在缺失代码会以 Warning 列出，便于发现）。

## 四、测试覆盖现状

- 纯函数：解析 / 规则 / 费用估算（`StockLedgerTests`）。
- 真实 SQLite 回归：覆盖导入同账户同代码、**多账户多代码组合覆盖**、**中途失败回滚**、多账户录入/导入共存、卖出按账户隔离、**卖出费用金额级断言**、零股编辑（`StockLedgerImportTests` / `StockLedgerMultiAccountTests` / `StockLedgerSellTests` / `StockLedgerUpdateTests`）。
- 已删除：`StockSchemaMigrationTests`（随兼容迁移代码一起删除）。
