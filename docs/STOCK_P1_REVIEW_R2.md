# 股票账本 P1 第二轮 Review（`697fa5b` 之后）

> 日期：2026-12-08　范围：`StockPortfolioService` / `StockImportParser` / `StockAdvisorService` / `StockAdvisor.razor`
> 验证基线：`dotnet test tests/Baihua.Family.Tests` → 1439 通过 / 0 失败（含 5 个账本回归类）。
> 判定：**无阻塞级缺陷**；但有 5 处会直接误导决策或丢数据的口径问题（P0），另有若干补强项。

## 已落地（本轮执行）

| # | 改动 | 位置 |
|---|---|---|
| 1 | 集中度规则加「≥3 只持仓」前置，单只/两只不再误报「减回 1/3」 | `StockPortfolioService.ApplyRules(r, holdingCount)` |
| 2 | 卖出取消 100 整数倍校验（买入仍要求整手），可卖零股、可清仓；前端步进改 1、上限=持仓 | `SellAsync`、`StockAdvisor.razor` |
| 3 | 覆盖导入改为「按 (Code,Account) upsert + 只删本次未出现的代码」，保留 `OpenDate`/`CreatedAt` | `ImportAsync` |
| 4 | 导入前探测同代码在其他账户的持仓并给出 `Warnings`；零股提示从 `Errors` 移到 `Warnings`；账户输入加已有账户下拉（`GET /api/stock/portfolio/accounts`） | `ImportAsync`、`StockImportResult.Warnings`、Controller、ApiService、razor |
| 5 | 推荐/评估缓存 key 追加 provider + model；推荐结果只保留本次筛选池内的代码 | `StockAdvisorService.BuildRecommendationCacheKey`、`ParseRecommendations(text, allowedCodes)` |

> 说明：P0-1 只做了规则侧修正；「现金/总资产」字段属于结构性缺口（要新表 + 录入入口 + 权重口径重算），仍留在 P2。
> 测试新增 8 条：单/双持仓不触发、零股卖出、零股清仓、覆盖导入保留建仓日、覆盖只删未出现代码、跨账户导入告警、零股进 Warnings、缓存 key 区分模型。


## P0：应当修正（会误导决策 / 丢语义）

| # | 位置 | 问题 | 影响 | 建议 |
|---|---|---|---|---|
| 1 | `StockPortfolioService.ApplyRules`（124–137） | S5 集中度无条件触发，权重分母只有「持仓市值」，不含现金 | 只有 1 只持仓时权重恒为 100% → 必然弹「超过 40%，应减回 1/3」；5 万本金只买了 1 万股票也判定超配 | 规则加两条前置：`rows.Count >= 3` 才判集中度；权重按「账户总资产（市值+现金）」算，或至少把现金作为一等字段 |
| 2 | `SellAsync`（285）/ `StockAdvisor.razor`（176） | 卖出强制 `Shares % 100 == 0`，前端 `min=100 step=100` | 导入来的零股（送股/卖出余量，如 1037 股）**永远卖不掉**；科创板 250 股这类合法单也拒 | 买入要求整手、**卖出只校验 `≤ 持仓`**；前端去掉 100 步进，改为 max=持仓 |
| 3 | `ImportAsync`（356–404） | `Replace=true` 是「先删后建」，新建行 `OpenDate = DateTime.Today` | 每天用覆盖导入，长期持仓的建仓日被反复重置为当天，持有期/年化全部失真 | 覆盖语义改为「按 (Code,Account) upsert + 只删本次未出现的代码」，保留原 OpenDate/CreatedAt；确无数据时再落 Today |
| 4 | `ImportAsync`（370–375） | 未指定账户导入时按 `Account=""` 建新行 | 已有「招行」600036 时再以空账户导入 → 同票两条持仓，敞口算双倍、卖出要选对行 | 导入前对同代码做跨账户探测，命中即返回警告（「600036 也存在于招行，本次将新增一条空账户记录」）；账户改为下拉（已有账户 + 新建） |
| 5 | `StockAdvisorService`（300、412） | 推荐/评估缓存 key 不含 provider+model | 换模型后仍返回上一个模型的结果，且响应里的 `Model` 字段是旧值 | key 追加 `|{provider.Id}|{model}`；这两处是历史 review 提过但未落地的 |

## P1：补强（不改口径，但用完会发现缺）

- **跨账户同码合并敞口**：`GetPortfolioAsync` 逐行算权重，600036 分布在招行 30% + 华泰 25% 时两行都不触发 S5，实际已 55%。建议增加「按代码聚合」视图与聚合级集中度判断，前端在两张行上标注「合计 55%」。
- **减仓目标价/量算不出**：S5 只提示「减回 1/3」，没有给出「卖出多少股、减到市值多少」。补 `TargetShares = ceil(目标权重 × 总资产 / 现价 / 100) * 100`。
- **费用参数硬编码**（427–432）：万 2.5 + 最低 5 元 + 过户 0.001% + 印花税 0.05%。免 5 券商、ETF 免印花税、不同佣金档都会算错。建议进设置（`StockFeeSettings`），回填到 `EstimateBuyFee/EstimateSellFee` 与 1 万元最小单提示。
- **科创板/北交所交易单位**：现规则统一「100 整数倍」，科创板 200 股起、1 股递增，北交所 100 股起、1 股递增，会被误拒。
- **`StockImportResult.Skipped` 恒为 0**（契约里留着但从未赋值），而 `Errors` 里既有跳过行也有零股提示，语义混在一起。建议：跳过行计入 `Skipped`，零股提示单列 `Warnings`。
- **导入差异预览**：现在只有「导入 N 条」的结果回显，没有「新增 2 / 更新 3 / 删除 1」的 diff。覆盖导入是不可逆操作（尤其带 Replace），值得先给 diff 再确认。
- **时间口径混用**：`StockPortfolioResponse.GeneratedAt = DateTime.UtcNow`（49），而推荐/评估用 `DateTime.Now`，`OpenDate`/`TradeDate` 用本地日期。建议统一本地时间并在契约里注明。
- **并发重复卖出**：两次请求同时读到 1000 股，各自扣减并各写一条 sell 流水，`Remove` 第二次是空操作（SQLite 无并发令牌）。单用户 + 前端 `_selling` 锁挡住，但建议加 `UPDATE ... WHERE Shares >= @n` 或行版本。

## P2：结构性缺口（等真要选股/回测再动）

- **现金与总资产缺失**：整个模块没有「本金/可用现金」，所以权重、仓位上限、5 万本金的 3–5 只约束都无法自动核对。
- **分红/送股未登记**：`StockTrade.Side` 已留 `dividend` 位，但没有录入入口，长期持仓的成本与流水会持续对不上。
- **无日终快照**：行情 30s 内存缓存不落库，历史净值曲线、规则有效性验证（P2→P4）都无从谈起。建议至少落「每日持仓+收盘价」一张快照表。
- **持仓与流水的不对称**：`UpdateAsync`/`DeleteAsync` 不改流水，`SellAsync` 改持仓写流水，两套账本随时间必然漂移；建议在 UI 上明确「持仓=券商快照、流水=手工登记」，或加一条期初调整流水。

## 结论

- 数据安全层面（唯一键、事务、回滚、多账户隔离、费用金额级断言）已过关，测试覆盖也够。
- 真正需要动手的是 P0 的 5 条：2 条会给出**错误建议**（集中度、零股卖出）、2 条会**污染长期数据**（建仓日、重复持仓）、1 条是**缓存串模型**。
- 这 5 条都不大：1（规则前置+现金字段）、2（校验放宽）、3（改成 upsert）、4（探测+警告）、5（key 加两个字段），合计约半天到一天，可一次提交。
