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

> 说明：P0-1 的规则侧修正 + 现金字段都已落地（见下节「追加落地」），权重分母现在是「持仓市值 + 现金」。
> 测试新增 8 条：单/双持仓不触发、零股卖出、零股清仓、覆盖导入保留建仓日、覆盖只删未出现代码、跨账户导入告警、零股进 Warnings、缓存 key 区分模型。

## 端到端验证（native release：`bh build` + 重启 8788/5177）

用 `E2E-A` / `E2E-B` 两个临时账户打真实接口，跑完全部删除并清空测试流水，库恢复为 0 行：

| 场景 | 期望 | 实测 |
|---|---|---|
| 2 只持仓、权重 85%/15% | 不触发减仓 | `action=hold`，仅 000858 有「低于 1 万」成本提示 |
| 单只持仓、权重 100% | 不触发减仓（旧逻辑会报） | `action=hold` |
| 覆盖导入同账户（快照只含 600036 2000@45） | 更新数量、删掉快照外的 000858、**保留 2024-01-05 建仓日** | 000858 消失，600036=2000@45，`openDate=2024/1/5` |
| 零股导入 1037 股 | 进 `Warnings`、不进 `Errors` | 成功，Warnings 一条零股提示，Errors 空 |
| 卖 37 股（零股） | 允许，剩 1000 | 成功，实现盈亏 −5.85（含费 5.85） |
| 同代码导入 E2E-B | 跨账户告警 | Warnings：600036 已在「E2E-A」持有，本次另建「E2E-B」 |
| `GET /api/stock/portfolio/accounts` | 200 + 账户列表 | 200，清空后返回 `[]` |

服务端日志中 stock 接口全部 200，无异常（日志里仅 ComfyUI `:5082` 未启动的无关连接拒绝）。

## 追加落地：账户可用现金（原 P2 项提前做）

| 项 | 实现 |
|---|---|
| 存储 | 新表 `StockAccountCash`（Account 唯一 + Cash），启动时由 `CreateMissingTablesAsync` 自动补建 |
| 接口 | `GET /api/stock/portfolio/cash`、`POST /api/stock/portfolio/cash`（Cash=0 即清除该账户记录） |
| 权重口径 | 录了现金 → `TotalAssets = 持仓市值 + 现金`，权重 = 市值 / 总资产；没录 → 退回「占持仓市值」 |
| 新增字段 | `TotalCash` / `TotalAssets` / `CashRecorded` / `PositionRatio` / `Cashes` |
| 规则变化 | `ApplyRules(r, count, cashRecorded)`：录了现金就不再需要「≥3 只」前置，1 只也会按 40% 判；仓位 >90% 时组合级提示「几乎没有回撤缓冲」 |
| UI | 组合页新增「总资产 / 可用现金 / 仓位」一行 + 现金录入面板（账户下拉复用已有账户、× 清除），有持仓或无持仓都能记 |

### 端到端验证（native 重启后实测，跑完已清理，库恢复 0 行）

| 场景 | 期望 | 实测 |
|---|---|---|
| 现金 40000 + 600036 1000 股（市值 42270） | 总资产 82270、权重 51.4% → reduce | `assets=82270`、`weight=0.5138`、`action=reduce`，且 `assets == mv + cash` |
| 现金加到 200000 | 权重 17.5% → hold | `weight=0.1745`、`action=hold` |
| 清除现金（Cash=0） | 退回占持仓市值 100%，单只不误报 | `cashRecorded=false`、`weight=1`、`action=hold` |
| 删空持仓后 | 总资产 = 现金 | `totalAssets=0`（现金已清） |
| 表结构 | 新表自动补建 | `sqlite_master` 中已出现 `StockAccountCash`，接口 200 |

> UI 层只做了编译与启动验证：页面 `/stock-advisor` 需登录才能看到组合区，未做可视截图核对。

### 按账户口径 + 分红登记（第三轮补充）

| 项 | 实现 |
|---|---|
| 权重分母 | 改成**按账户**：每个账户用自己的「持仓市值 + 现金」当分母，集中度也在账户内判。一个账户满仓单票，不会因为另一个账户有现金被稀释成「不超配」 |
| 新增 `Accounts` | 响应带每账户 `HoldingsCount / CostValue / MarketValue / Cash / Equity / PositionRatio / Pnl / PnlPct / CashRecorded` |
| 仓位提示 | `>90%` 的提示改成按账户给（带账户名），不再只看全组合 |
| 分红 | `POST /api/stock/portfolio/dividend`：写一条 `Side=dividend` 流水（`RealizedPnl`=到账金额、`Price`=每股分红），金额计入该账户可用现金；成本价不动，收益通过现金/总资产体现 |
| UI | 持仓行新增「红」按钮 + 分红面板（金额/备注），与卖出面板互斥 |

E2E 实测（同样跑完清理）：

| 场景 | 实测 |
|---|---|
| 招行 1 万股票 + 4 万现金 / 华泰 1 万股票无现金 | `E2E-A position=0.51 equity=82270`、`E2E-B position=1.0 equity=7659`；`totalAssets=89929`（= 市值合计 + 现金） |
| 每股分红推算 | 分红 2000 / 1000 股 → `price=2.00`，`realizedPnl=2000`，现金 40000 → 42000 |
| 跨账户互不干扰 | 华泰单只 100% 只走「≥3 只」前置判 hold；招行的 51% 独立判 reduce |

### 本金 / 出入金 + 买卖自动记账（第四轮补充）

| 项 | 实现 |
|---|---|
| 新表 | `StockCapitalFlows`（Account/Type/Amount/FlowDate/Note），启动自动补建 |
| 接口 | `GET` / `POST /api/stock/portfolio/capital`、`DELETE /api/stock/portfolio/capital/{id}`（删除时现金反向冲回） |
| 本金 | `TotalPrincipal = 累计入金 − 累计出金`；新增 `TotalDeposit/TotalWithdraw` |
| 真实收益 | `RealProfit = 总资产(市值+现金) − 本金`，`RealReturnPct = RealProfit/本金`；入金出金不再是“盈利”。每账户也给 `Principal/RealProfit/RealReturnPct` |
| 出入金联动现金 | 入金加到账户现金，出金从现金扣；现金不足直接拒绝（避免账面对不上） |
| **买卖联动现金** | 已记现金的账户：买入自动扣「数量×成本价」，卖出自动回「成交额−费用」；没记现金的账户不动，不凭空造负现金。导入/修改持仓不动现金（保持“导入=快照”） |
| UI | 总资产行新增「本金 / 真实收益(收益率)」+ 「出入金」面板（类型/账户/金额/备注、最近 5 条可删） |

E2E 实测（跑完已清理）：

| 场景 | 实测 |
|---|---|
| 入金 5 万 → 买 1 万 | 现金 50000→40000（自动扣），市值 42270、总资产 82270、本金 50000、真实收益 32270（64.54%） |
| 出金 2 万 | 现金 → 20000，本金 → 30000，**真实收益仍是 32270**（出金不改变收益，这正是本金口径的意义） |
| 现金只剩 2 万时出金 3 万 | 拒绝：`该账户可用现金不足（记录为 20,000 元）` |
| 删除出金记录 | 现金冲回 40000，本金回到 50000，真实收益不变 |

### 日终快照 / 净值曲线（第五轮补充）

| 项 | 实现 |
|---|---|
| 新表 | `StockDailySnapshots`（每日每账户一行：市值/现金/总资产/本金/真实收益/持仓数），启动自动补建，唯一键 `(SnapshotDate, Account)` |
| 定时 | `StockSnapshotScheduler`：工作日 15:10（`Stock:SnapshotHour/Minute` 可配）自动记；当天已记则跳过；收盘后才启动且当天缺快照则启动 2 分钟后补记；周末不记 |
| 接口 | `GET /api/stock/portfolio/snapshots?days=`、`POST .../snapshots`（手动记）、`DELETE .../snapshots/{date}`（删某天） |
| 口径 | 同一天重复执行**按账户覆盖**（盘中跑一次、收盘再跑一次，留下的就是收盘值）；收益率 =（总资产 − 本金）/ 本金，入金出金不会把曲线抬高或压弯；序列给 `DayChangePct` 供看相邻日波动 |
| 只记当天 | 用今天的行情补历史日期会把曲线画错，历史缺口宁缺勿错 |
| UI | 总资产行加「净值 →」面板：SVG 折线（蓝=总资产、灰虚线=本金，共用一个纵轴）+ 最近 8 天表格 + 「记今日快照」按钮 |

**顺带修掉的一处口径漏洞**：`GetPortfolioAsync` 原先在「没有持仓」时直接返回，导致**清仓后账户的现金与本金从总览里消失**（`Accounts` 为空、只剩 `TotalCash`）。现在账户集合 = 持仓账户 ∪ 记了现金的账户 ∪ 有出入金的账户，清仓账户会以 `HoldingsCount=0` 继续列出。

E2E 实测（跑完已清理）：

| 场景 | 实测 |
|---|---|
| 招行 5 万本金 + 1000@10 买 1 万 | 快照 1 行：市值 42270、现金 40000、资产 82270、本金 50000、真实收益 32270（64.54%） |
| 同一天再记一次 | 库里仍是 1 行（覆盖，不新增），序列 1 个点 |
| 全卖清仓 | 账户仍列出：holdingsCount=0、现金 49989.90、真实收益 −10.10（正好是两次手续费），资产 49989.90 |
| 删今日快照 / 删不存在日期 | 分别返回「已删除 1 条」/「该日期没有快照」 |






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

- **现金与总资产缺失**：✅ 已落地（见「追加落地」）。后续可加「本金/出入金」以算真实收益率、以及按账户的独立总资产口径。
- **分红/送股未登记**：✅ 已落地（现金分红写流水 + 计入账户现金）。送股/配股仍无入口。
- **无日终快照**：✅ 已落地（见「日终快照 / 净值曲线」）。基于它的「区间收益/规则有效性验证」还没做。
- **持仓与流水的不对称**：`UpdateAsync`/`DeleteAsync` 不改流水，`SellAsync` 改持仓写流水，两套账本随时间必然漂移；建议在 UI 上明确「持仓=券商快照、流水=手工登记」，或加一条期初调整流水。

## 结论

- 数据安全层面（唯一键、事务、回滚、多账户隔离、费用金额级断言）已过关，测试覆盖也够。
- 真正需要动手的是 P0 的 5 条：2 条会给出**错误建议**（集中度、零股卖出）、2 条会**污染长期数据**（建仓日、重复持仓）、1 条是**缓存串模型**。
- 这 5 条都不大：1（规则前置+现金字段）、2（校验放宽）、3（改成 upsert）、4（探测+警告）、5（key 加两个字段），合计约半天到一天，可一次提交。
