# 股票账本：下一阶段值得做的事与应该优化的点

> 基线：第二十二轮（`1063162`）。当前能力：持仓/流水/现金/出入金/快照/快照明细/规则信号七表、按账户口径、真实收益（剔除出入金）、区间收益（TwrPct + 净值回撤）、收益归因、对账、体检、阈值调参（集中度/止损线/最小持仓数三组）、逐日回放、成交明细导入、账本导出/恢复（replace + merge）、收盘自动备份与轮转。单测 1558 条全绿。
>
> 本文只写「接下来做什么、为什么值得做、怎么验收」，不重复已完成的部分。每条都标了优先级与大概工作量，按「先修可信度、再补能力、最后做体验」的顺序。

> **2026-12-09 状态更新（三轮 E2E 全部跑完后）**：P0（1–4）与 P1 前三（5–7）已全部落地，单测 **1642** 条全绿。E2E 验收按每条末尾的「验收」逐字核对并**全部跑通**（第十节六项 + 第十一节补测四项 + 第十二节并发压测与前端点测），过程中修掉五个 bug：K 线单源不可达、`windowAnchor=snapshot` 下 Drift 全部误报、**TWR 把账户间调拨算成净流入**、**并发写入丢更新（20 次成功丢 19 次持仓更新，P0）**、无样本时把 20 日涨跌显示成 `0.00%`（见 12.5）。下文各条的「未做：E2E…」均已兑现；**仍未覆盖**只有两项：部分边界参数（非法值回退等仅单测覆盖）与多实例部署下的并发（写闸门是进程内锁，代码注释已写明边界）。第 8–14 条仍是未开工的功能，不属于测试缺口。

> **2026-12-09 补充（第四轮）**：补上「AI 建议可回测」——此前 AI 推荐只进 10 分钟缓存、过期即失，无法回答「上次推的那批后来涨了没有」。现在每次**真实**模型调用落一批样本（`StockAiRecommendations`，一行一票、`BatchId` 成批；缓存命中不写，避免刷新刷出重复样本），`GET /api/stock/portfolio/ai-review` 按方向统计 5/20 日平均涨跌与**方向命中率**（buy 后涨 / sell 后跌才算命中，无样本返回 `null` 而非 0）。顺带补上**实时行情的腾讯兜底**：东财 `push2` 在本机不可达时，以前推荐会直接抛「行情数据拉取失败」，现在自动降级 `qt.gtimg.cn`。单测 **1666** 条全绿，设计与验证见 `STOCK_REVIEW_2026-12-09.md` 第十三节。

> **2026-12-09 补充（第五轮）**：补上**买入侧的交易计划**——此前只有「买哪只、多急、为什么」，没有「什么价买、买多少、跌到哪止损」，这是「方向建议」与「交易计划」的分界线。现在 `GET /api/stock/trade-plan?codes=…` 用日 K 的 ATR14 + 组合总资产 + 费率算出：入场区间（现价 −0.5~+0.3 ATR）、止损（`max(现价−2×ATR, 近 20 日最低×0.995)`，再夹 −4%~−12%）、2R 机械目标、预算（总资产×10% − 该代码已持有市值，且不超可用现金）、整手股数、预估费用与「止损亏损占总资产比例」。页面推荐表下方新增「算交易计划」按钮。顺带补了 **K 线第三源**（`proxy.finance.qq.com`）：E2E 时东财 kline 与 `web.ifzq.gtimg.cn` 同时挂（连接重置 / WAF 501），三源依次兜底才跑得通。单测 **1686** 条全绿，设计与验证见第十四节。**仍然没做**：目标价估值（只有 2R 机械位）、多账户现金分仓下单、T+1/涨跌停/停牌校验。

> **2026-12-09 补充（第六轮）**：补上 **K 线缓存与并发拉取**（原第 10 条）。日 K 一天只变一次，但此前每展开一次面板就把同一批代码全量重拉；现在 `StockKlineCache` 按代码缓存，新鲜度按「抓取时刻是否已收盘」分两档（盘中 5 分钟、收盘后到次日 09:15，周末不算新交易日），批量拉取改并发、限流 6。实测交易计划 10 只票 **2.937 s → 0.034 s**，AI 复盘 **1.209 s → 0.023 s**。**刻意不做**接口失败回旧值：过期 K 线算出的止损位和命中率错得看不出来，宁可返回空。单测 **1700** 条全绿，见第十五节。

> **2026-12-09 补充（第七轮）**：前端可用性（原第 11 条，**部分完成**）。`StockAdvisor.razor` **3355 → 3056 行**，抽出规则复盘 / AI 建议复盘 / 数据体检三个独立面板（各持自己的加载与错误状态，顺带修掉「多个面板共用 `_panelError`、一个失败全都报错」的旧缺陷）；持仓表与两个复盘表加**「复制表格」**（制表符分隔，粘进 Excel 直接分列）；13 个入口按「资金 / 复盘 / 诊断」分组、与统计数字分行；窄屏修复三处（卡片头按钮不再竖排、分组名在窄屏独占一行、5 张宽表加 `table-responsive`，390px 下 `scrollWidth == clientWidth` 无横向溢出）；加载态改骨架屏；空账本补空态说明。**仍未做**：其余 11 个面板的拆分、面板顺序重排、其余表格的复制。见第十六节。

---

## 一、P0：会让结论「看起来对、其实不对」的问题

这几条不修，面板上的数字本身就可能误导判断，优先级高于任何新功能。

### 1. 权重分母的口径收敛（现金缺失 / 现金为负）

**现状**：`weight = 市值 / (市值 + 现金)`，现金未记（`CASH_MISSING`）时分母偏小、权重虚高；现金为负时权重甚至 >100%（回放里已出现过 `topWeight=1.3827`）。负现金**不是手动录进去的**（`SetCashAsync` 明确拒绝负数），只来自 `AdjustCashAsync` 买入扣款超过已记现金/入金；体检已加 `CASH_NEGATIVE` warn 与差额提示。

**值得做的理由**：集中度规则、阈值调参、回放结论全建立在权重上。分母一错，「40% 是不是太松」这类结论就失去意义。

**做法**：
- 给权重样本加 `WeightBase` 枚举：`snapshot`（有快照总资产）/ `cashMissing`（无现金，分母=市值）/ `cashNegative`（现金<0，权重截断口径）；
- 权重 >100% 时**不截断**但标记，调参与回放统计里把 `cashMissing`/`cashNegative` 样本单独计数，`Notes` 明确「这批样本权重是上限值」；
- `/portfolio/diagnostics` 把「现金为负」升级为 `warn`，并给出「买入金额 − 入金」差额，方便直接补录。

**验收**：单测覆盖三种分母；E2E 用「只买入不记现金」造数，确认 `cashMissing` 标记与 note；再补录现金，标记消失。

**工作量**：0.5 天。

> 2026-12-09 进展：三条均已落地——回放与调参在加载快照时同时取 `Cash`，样本按 `snapshot` / `cashMissing` / `cashNegative` / `signal`（早期信号样本，分母不可考）分档，DTO 新增 `WeightBaseCounts` 与回放逐日的 `WeightBase`；权重保持不截断，`Notes` 明确「缺现金或现金为负的权重是上限值」。负现金的 `CASH_NEGATIVE` warn + 差额提示在 P1-B 已完成。E2E 已验（第十节：只录持仓时权重 100%，补录现金后转 `cashRecorded=true`、600519 权重降到 44.38%）。

### 2. 导出的一致性快照

**现状**：`GetExportAsync` 在同一个 DbContext 里连发 7 条查询，但没有显式事务。SQLite WAL 下每条语句各自取快照，理论上可能导出一份「持仓是新的、流水是旧的」备份。

**值得做的理由**：备份是最后一道兜底，一份自相矛盾的备份比没有更糟——恢复后对账会直接爆。

**做法**：把 7 条查询包在一个只读事务（`BeginTransaction(IsolationLevel.Serializable)` 或直接 `BEGIN DEFERRED` 后首条查询定快照）里；导出完成后顺手跑一次「持仓⇄流水重放」，结果写进 `dto.Warnings`，让备份自己带体检结论。

**验收**：单测用两个 DbContext 模拟并发写入，断言导出内部一致；E2E 导出后 `counts` 与 `restore` 回读一致。

**工作量**：0.5 天。

> 2026-12-09 进展：七条查询已包进 `IsolationLevel.Serializable` 只读事务，导出时对持仓与流水跑一次重放体检，差异写进 `Warnings`（不阻断导出）；对账逻辑抽成 `BuildReconciliation`，与 `/reconciliation` 共用同一口径。仍未做：真实并发写入下的 E2E 一致性验证 → **已完成（第十二节）**：20 路并发导入 + 40 次并发导出，修复前持仓只剩 1100、40 次导出全部自检报不一致；加写闸门后持仓 3000、导出 0 次不一致。「导出 `counts` ⇄ `restore` 回读逐字段一致」在第十一节验过。

### 3. merge 恢复的冲突裁决（同键不同值）

**现状**：merge 一律「库里优先」，同键不同值的备份记录直接丢，只给一条「跳过 N 条」的汇总警告。

**值得做的理由**：用户最常问的是「我这份旧备份里的持仓数量对不对」，而现在无法知道到底哪条被丢、差多少。丢得悄无声息，等于把风险藏起来。

**做法**：
- 输出 `Conflicts`：每张表列出「键 / 库里值 / 备份值 / 建议」（持仓比股数与成本价、现金比金额、快照比总资产）；
- 加 `onConflict=keep|overwrite`（默认 keep），`overwrite` 只在**非唯一键冲突字段**上生效（如持仓的 Shares/CostPrice、现金的 Cash），流水仍然只做去重不做覆盖；
- 预检（`Confirm=false`）就返回 `Conflicts`，让用户先看清单再决定。

**验收**：单测三种场景（纯重复 / 同键不同值 keep / 同键不同值 overwrite）；E2E 造一份「股数改过」的备份，merge 预检能看到差异清单。

**工作量**：1 天。

> 2026-12-09 进展：已落地——`StockLedgerRestoreRequest.OnConflict=keep|overwrite`（默认 keep，非法值拒绝）；merge 预检即返回 `Conflicts`（表/键/字段/库里值/备份值/建议），Web 备份区加了 replace/merge 与 keep/overwrite 切换、冲突清单表格（最多显示 50 条）。`overwrite` 只改 holdings 的 Shares/CostPrice、cashes 的 Cash、snapshots 的 Equity，键与流水不动；`Overwritten` 分表计数，三场景 + 预检 + 非法策略共 4 条单测。E2E 已验（第十节）：备份 → 改 510300 1000→1200 → `keep` 预检 `applied=false` + 冲突清单（db=1200 / bak=1000），`overwrite` 预检 `overwritten.holdings=1` 且确认后确实回写。

### 4. 已清仓标的在回放里的起点股数

**现状**：`GetTradeReplayAsync` 用「当前持仓 − 窗口内净变化」反推起点。真正会反推成负值的是「窗口内净买入 > 当前持仓」（如窗口买入 1000 股、当前只剩 500 股，说明有卖出发生在窗口外或没记录）；「建仓在窗口外、清仓在窗口内」反而得到正值，不会触发。负值样本整天被跳过（不报错，只是少样本，且 Drift 会显示对不上）。

**值得做的理由**：这是回放样本最大的一处静默损失，且会让 `DriftMismatch` 显得像「数据脏」而不是「窗口不够长」。

**做法**：把「窗口起点股数」改成显式可选：
- 有快照明细的日子优先用明细股数做锚点（而不是只用来校验）；
- 反推出负值时标记 `anchorUnreliable`，并在 `Notes` 列出受影响的代码数；
- 提供 `?windowAnchor=auto|ledger|snapshot` 三档，默认 auto（现有行为，但会标记）。

**验收**：单测构造「窗口内净买入 > 当前持仓」；E2E 用 90 天窗口 + 60 天历史，确认受影响的代码被列出。

> 2026-12-09 进展：三条均已落地——`auto`/`snapshot` 模式用快照明细股数做当天锚点（后续日子从锚点继续重演）；反推为负的代码记入 `AnchorUnreliableCodes`，能被快照锚点修复的会注明；`?windowAnchor=auto|ledger|snapshot` 已透传到 API，默认 auto，非法值回退 auto。`Drift` 仍按纯流水倒推口径校验，快照锚点不会洗掉流水缺口。尚未做前端切换控件（Web 仍固定 auto）；三档行为已在第十一节用真实接口验出分化（auto 用快照修复负锚点、ledger 仍报负、snapshot 裁日历），面板在第十二节点测过能正常展示分档说明。

**工作量**：1 天。

---

## 二、P1：能力补全（按「用户会真的用」排序）

### 5. 历史快照补录接口

**现状**：`POST /portfolio/snapshots` 只写今天；补历史快照只能 `sqlite3` 手工插入（本仓 E2E 一直是这么干的，且踩过一次中文账户名被编码破坏的坑）。

**做法**：`POST /portfolio/snapshots/backfill`，接受 `date + account`，复用 `TakeSnapshotAsync` 的取价逻辑但用该日 K 线收盘价；同日期同账户已存在时走 upsert 并提示。同时提供 `?dryRun=true` 预览。

**验收**：单测 + E2E：补 3 天历史快照 → `/performance` 的 `twrPct` 与 `maxDrawdownPct` 随之变化；重复补同一天不产生重复行。

**工作量**：1 天。

> 2026-12-09 进展：已落地——`POST /portfolio/snapshots/backfill` 接受 `date + account + dryRun`。股数按「当前股数 − 该日之后的净变化」倒推，成本价按该日及之前流水正推加权平均，价格取该日或之前最近一根 K 线收盘价，现金按「当前现金 − 该日之后的买卖/分红/出入金影响」倒推；聚合快照按（日期, 账户）upsert、持仓明细当天该账户整体重写；今天与未来日期直接拒绝（提示用「立即记录」）。降级项显形：倒推为负的代码进 `SkippedCodes` 并在 `Warnings` 列出、成本价还原不了退回当前值并计数、缺 K 线时按成本价估算。规则信号不重建（事后补算会失真），已在返回消息里写明。Web 净值面板加了「日期 + 预览 / 确认补录」与账户清单表格。7 条单测。E2E 已验（第十节）：补前 `periods=[]`，补 11-24/25/26 后 TWR 4.51%、回撤 0.17%，重复补同一天 `inserted=0 updated=2`；第十一节又用「调拨日快照」把区间收益跑了一遍，并因此抓出 TWR 把调拨算成流入的 bug。
>
> 口径说明：现金的历史只能靠「当前现金 − 之后的影响」倒推，前提是买卖与出入金都记全；没记现金的账户补出来的现金是 0，`CashRecorded=false` 会在返回里标明。

### 6. 账户间资金调拨（内部转账）

**现状**：出入金只有 `deposit/withdraw`，两个账户之间挪钱只能记成「A 出金 + B 入金」，结果两边**本金都被改**，账户收益率失真（而组合层面又是对的，因为合计抵消）。

**做法**：新增 `FlowType=transfer_out/transfer_in` 配对（或 `POST /portfolio/capital/transfer` 一次写两条），本金计算里成对抵消、不计入真实收益；UI 出入金面板加「账户间调拨」。

**验收**：单测：A 转 5000 到 B → 各账户 `principal` 不变、`realProfit` 不变、组合汇总不变；E2E 验证 `/portfolio` 与 `/pnl-attribution` 都不受影响。

**工作量**：1 天。

> 2026-12-09 进展：已落地——`POST /portfolio/capital/transfer` 一次写 `transfer_out` / `transfer_in` 两条配对流水，两边现金一减一加，转出账户现金不足直接拒绝；删任一条会把另一条一起删掉并双向冲回现金。Web 出入金面板加了「转出 / 转入 / 金额 / 调拨」一行。
>
> **口径修正（原验收条件不成立）**：原文写的「各账户 `principal` 不变」在数学上做不到——钱真的从 A 到了 B，B 的投入就该增加。正确口径是：**组合本金不变**（两条腿相加为 0，`TotalDeposit/TotalWithdraw` 都不含调拨），**账户本金必须跟着调拨走**（`AccountNetContribution` = 外部出入金 + 调拨进/出），否则 B 会凭空多出 5000 收益、A 显示亏 5000。单测按这个口径断言：转 4000 后两边 `realProfit` 都是 0，组合 `TotalPrincipal` 仍是 2 万。TWR 的期间净流入同样只算外部出入金（`ExternalNetFlow`），否则一次转账会被算成「赚了」。5 条单测。未做：E2E 走一遍 `/pnl-attribution` → **已补（第十一节）**：调拨 5000 前后归因七项（本金/真实收益/总盈亏/浮动/已实现/分红/偏差）全为 0 变化，账户层本金按调拨跟随；顺带发现 TWR 段内净流入漏用 `ExternalNetFlow`。

### 7. 费用口径细化（ETF / 可转债 / 港股通）

**现状**：`StockFeeSettings` 是全局一套（佣金率、最低佣金、过户费、印花税、最低票面），对所有代码一视同仁。

**做法**：按板块覆盖：ETF/LOF 免印花税、可转债免印花税且佣金率不同、港股通有汇率与印花税双向；`StockTradingUnit` 已有板块判定，费用侧复用同一套板块识别即可。另加「按单笔实际手续费录入」的旁路（导入时若给了手续费就以它为准，不再公式重算）。

**验收**：单测逐板块算一遍买卖费用；E2E 用 ETF 与主板各一笔，验证券商费用与面板金额一致。

**工作量**：1～1.5 天。

> 2026-12-09 进展：已落地——`StockFeeMath` 新增 `BoardOf`（沪 51/56/58、深 15/16/18 → ETF/LOF；11/12 → 可转债；5 位数字或 `.HK` → 港股通；其余 A 股），`StockFeeSettings` 新增 `Fund/Bond/HkConnect` 三套覆盖，默认值：ETF 免印花税与过户费、可转债免印花税且佣金万 0.5/最低 0.1 元、港股通印花税 0.1% 双向 + 其他费率 0.0077%。买入/卖出计算与「最低佣金摊薄」提示都按代码取有效费率；未填覆盖时回退主板那套，行为与之前一致。Web 费率面板加了三组覆盖输入与「买 1 万元」的分板块示例。单笔实际手续费旁路本来就有（导入 `row.Fee` 优先，不再公式重算）。22 条单测。E2E 已验（第十节）：主板 600519 卖 100@1500 费用 **114.00**（佣金 37.5 + 印花 75 + 过户 1.5），ETF 510300 卖 20000@4.06 费用 **20.30**（仅佣金），与 `/portfolio/fees` 分板块口径逐项对得上。

### 8. 分红/送转的成本价口径统一

**现状**：现金分红记 `Side=dividend`（金额存在 `RealizedPnl`），送股/转增/配股记 `bonus/rights`（`Shares` 为增加股数，`RealizedPnl=0`），成本价摊薄靠各写入路径各自处理。

**风险**：同一件事（分红到账 → 再买入 vs 分红直接冲减成本）在「成本价」和「已实现盈亏」两条线上可能不一致，导致对账 `diffCount>0` 或归因 `variance` 偏大。

**做法**：把「成本价变更」收敛到唯一入口（`ApplyCostAdjustment`），分红/送转/配股/手工改成本都走它，并在流水的 `Note` 里写清「成本价 a → b」；补一条对账断言「成本价 × 股数 = 摊薄成本」。

**验收**：单测覆盖四种事件任意组合；E2E 造「分红 + 送股 + 配股」后 `/reconciliation` `diffCount=0`。

**工作量**：1 天。

### 9. 调参与回放的样本可信度分层

**现状**：所有样本同权。实际上「有快照总资产做分母 + Drift=0」的样本最可信，「市值做分母 + Drift 对不上」的样本几乎不可信。

**做法**：给样本打 `quality`（`high/medium/low`），调参候选里增加「只用 high 样本」的一列，回放 Notes 里给出各档样本数。这样「结论在干净样本上是否还成立」可以直接看到。

**验收**：单测构造三档样本，断言 high 档筛选后的命中数与均值；E2E 对比全样本 vs high 档结论差异。

**工作量**：1 天。

---

## 三、P2：工程与体验优化

### 10. K 线拉取：并发 + 缓存

**现状**：`LoadKlinesAsync` 对每个代码串行 `await FetchKlineAsync`（最多 20 个代码），回放/调参每次请求都重拉一遍；一次面板点击可能要等十几秒。

**做法**：按代码做进程内缓存（TTL 到当日收盘后失效，key 含 provider + 复权方式，和现有缓存 key 口径一致）；拉取改 `Task.WhenAll` 限流并发（信号量 4～6）；失败降级保留上次成功结果并标记 `stale`。

**收益**：面板响应从「秒级等待」变「常量」，行情接口压力降一个量级。

**验收**：单测注入假 provider 统计调用次数（第二次命中缓存）；E2E 连续两次请求，第二次耗时明显下降。

**2026-12-09 完成（第六轮）**：`StockKlineCache` 按代码缓存日 K，新鲜度按「抓取时刻是否已收盘」分两档（盘中 5 分钟 / 收盘后到次日 09:15），周末不算新交易日；命中还要求当初要到的天数 ≥ 本次。`LoadKlinesAsync` / `LoadBarsAsync` 改 `Task.WhenAll` + 信号量 6。实测 10 只票 **2.937 s → 0.034 s**，AI 复盘 **1.209 s → 0.023 s**，冷热结果逐字段一致。**刻意没做**「失败回旧值标 `stale`」：过期 K 线算出的止损位与命中率错得看不出来，宁可返回空让上层显形。单测 1700/1700。详见 `STOCK_REVIEW_2026-12-09.md` 第十五节。

**工作量**：1 天。

### 11. 前端拆分与可用性

**现状**：`StockAdvisor.razor` 已接近 2000 行，7 个折叠面板挤在一页；结论表格无导出、无空态说明、窄屏溢出。

**做法**：拆成 `Stock/PortfolioPanel`、`Stock/ReviewPanel`、`Stock/DiagnosticsPanel`、`Stock/BackupPanel` 等子组件；表格支持「复制为 CSV」；加载中给骨架屏；面板顺序按「先看结论（持仓/收益）→ 再看体检 → 最后调参」。

**验收**：`dotnet build` 通过 + 浏览器手工过一遍（登录后），每个面板在空账本下有明确空态文案。

**2026-12-09 部分完成（第七轮）**：这一条**没有全做**，只做了三件影响使用的事——① 抽出规则复盘 / AI 建议复盘 / 数据体检三个独立面板（各自持有加载与错误状态，顺带修掉「10 个面板共用一个 `_panelError`」的旧缺陷），页面 **3355 → 3056 行**；② 持仓表、规则复盘、AI 复盘（汇总/批次）加「复制表格」（制表符分隔，可直接粘进 Excel）；③ 窄屏修复：卡片头按钮不再竖排、13 个入口按「资金/复盘/诊断」分组且窄屏下组名独占一行、宽表加 `table-responsive`（390px 无横向溢出）、加载改骨架屏、空账本有空态说明。**未做**：其余 11 个面板的拆分、面板顺序重排、其余表格的复制。详见 `STOCK_REVIEW_2026-12-09.md` 第十六节。

**工作量**：2 天（本轮约半天，剩 11 个面板约 1 天）。

### 12. 大账本的查询与导出

**现状**：`GET /portfolio/trades` 一次返回全部流水；导出把七张表全量塞进一个 JSON。

**做法**：流水加 `?from=&to=&account=&code=&page=&pageSize=`；导出加 `?since=`（增量备份），并把「账本 → JSON」的序列化改为流式（避免大账户下内存翻倍）。

**验收**：单测分页边界；E2E 用 1000 条流水压一遍，响应时间与内存可控。

**2026-12-09 完成（第八轮）**：① 流水改分页接口 `StockTradeQuery`（code / account / from / to / page / pageSize），**汇总按过滤后的全量算**（翻页不变），`to` 用闭区间，非法入参归一化并在 `Hint` 里回显；② 导出加 `?since=` 增量（只过滤流水型表，持仓/现金仍全量），新增 `mode`/`since` 字段，并**拒绝用 replace 恢复增量档**（会删掉此前的历史）；③ 导出与备份改为流式写流，不再拼完整 JSON 字符串；④ 补上前端「交易流水」面板（筛选/分页/复制），此前流水只进不出。顺带修掉全局 `enhanced-select.js` 的缺陷：Blazor 用 property 改值时下拉显示不刷新（点「重置」后仍显示上个账户）。另纠正一处文档事实：原写「`/portfolio/trades` 一次返回全部流水」不准确，它一直有 `Take(200)`，真正无上限的是导出。实测 1000 条：单页 23ms、越界页 7ms、全量导出 200KB/79ms。详见 `STOCK_REVIEW_2026-12-09.md` 第十七节。

**2026-12-09 补齐（第十二轮）**：第 12 条当时只做了 `trades`，其余列表里 `GET /portfolio/capital` 仍是「倒序 `Take(200)`」——**第 201 条起的本金记录会静默消失**，而本金决定真实收益，比丢流水更危险。本轮把它改成与 trades 同风格的分页（`StockCapitalFlowQuery` / `StockCapitalFlowPageDto`），汇总按过滤后全量算，且明确口径：只有 `deposit` / `withdraw` 计本金，`transfer_in` / `transfer_out` 是账户间调拨不计入净入金。前端出入金卡片从「只显示最近 5 条」改成真实翻页 + 总数 + 净入金。同时把 `rule-review` / `ai-review` / `rule-tuning` 的采样上限从「静默截断」改成回显 `Truncated` + `Notes`，并修掉「恰好等于上限也误报截断」的 `>=` 判断；三处共用 `StockPaging` / `StockSampling`，不再各写一套。单测新增 18 个（全量 **1753**），反向验证 3 处变红；真实接口 12 项断言 + Playwright 翻页 E2E（含空账本分支）；七表清到 0、备份目录清空。详见 `STOCK_REVIEW_2026-12-09.md` 第二十一节、`docs/STOCK_API_REFERENCE.md` §四/§五。

**2026-12-09 收尾（第十三轮）**：把第 21.5 节里「导出 DTO 构建仍是七表全量 `ToList`」与「增量导出无 UI 入口」两条一起收掉。① `WriteExportAsync` 改成**取数与写 JSON 同一份流式实现**（Serializable 事务内 `Utf8JsonWriter` 逐行写、按 64KB 分批异步落流），`GetExportAsync` 退化为薄包装消除双实现漂移；HTTP（camelCase）与备份（PascalCase + 缩进）共用，仅口径不同。② 备份改走同一实现 + `.json.tmp` 原子替换（流式是边查边写，中途失败不能留半个可见备份），空账本不写文件。③ Web `ApiService.ExportStockLedgerAsync(sinceUtc)` 暴露 since，备份卡片加「整本 / 7 天 / 30 天 / 自定义起点」与增量档必须 merge 的警示，文件名带 `-incremental`。④ 单测用**反射比对 DTO 属性全集**（防手写外层属性名漏同步）、两种口径 round-trip、以及模拟 Kestrel 的「禁止同步 IO」流回归。**真实接口才暴露的坑**：`JsonSerializer.Serialize(Utf8JsonWriter, ...)` 内部会调 `writer.Flush()`（同步），而 ASP.NET Core 的 `Response.Body` 默认 `AllowSynchronousIO=false` → 导出 500 且响应中断；单测用 `MemoryStream` 完全测不出来，改成 writer 挂 `IBufferWriter<byte>`、再异步分批写目标流才解决。顺带修 `enhanced-select.js`：新增 `data-enhanced-mode="native"` 显式跳过（否则 4 个短选项的下拉也会被增强隐藏），以及 `stock-capital.spec.ts`「不足一页时翻页按钮整块不渲染」导致的超时。全量单测 **1769/1769**；真实接口 full 18 条 / 增量只带第二批 3 笔 / 备份 PascalCase 缩进无 `.tmp` / 增量档 replace 被 400；两条 Playwright E2E（含有数据与空账本）；七表清 0、备份目录空。详见 `STOCK_REVIEW_2026-12-09.md` 第二十二节。

**工作量**：1 天（本轮约半天）。

### 13. 运维与可观测

- `bh build` 会用源 `appsettings.json` 覆盖发布目录配置（本仓踩过），建议加 `--keep-config` 或在覆盖前备份并打印 diff。
- `/api/stock/portfolio/*` 统一加耗时埋点（超过 2s 记 warn），行情失败率单独计数，便于判断「慢是行情慢还是算法慢」。
- 备份目录与 `db` 同盘：建议支持 `Stock:BackupDirectory` 指向另一块盘 / NAS，并在 `GET /portfolio/backups` 回显「备份与库是否同盘」。

**2026-12-09 完成（第九轮）**：① 纠正一处事实——`ServiceMetricsMiddleware` 已经在给全站计时，缺的是**维度**（没有路径/端点标签），所以慢在哪查不出来；新增 `StockMetricsService`（Meter `Baihua.Stock`），按 `endpoint`/`source`/`outcome` 出序列，行情与 K 线三源各自计成功率，缓存命中单独计；② `StockTimingFilter` 只挂 `StockPortfolioController`，超 `Stock:SlowRequestMs`（默认 2000ms）记 warn，指标记录放 `finally`（否则成功路径不计、成功率算成 0），错误判定取「状态码 ≥ 400 或 Exception 未处理」；③ `GET /portfolio/backups` 回显 `layout.sameVolume`（same/different/**unknown**）+ 人话 hint，前端同盘时用警示色；Linux 上路径都是 `/` 分不出挂载点，宁可给 unknown 也不猜；④ `bh build` 在 publish 前后比对 `appsettings.json` 指纹，被模板顶掉就还原并另存 `.new`。单测 17 个，反向验证三次都变红；全量 1735。

**2026-12-09 补齐（第十轮）：指标导出端到端验证**。第九轮留的缺口是「本机 OpenObserve 没开，导出链路没验过」。现在 OpenObserve 也改用 wslc 容器承载（`bh openobserve`，容器 `bh-openobserve`，:5082 → 容器内 5080，数据卷 `bh-openobserve-data`，与 ovms-gpu / bh-open-webui 同一模式），验证结果：

| 检查 | 结果 |
|---|---|
| 容器健康 | `GET /healthz` → 200 |
| 日志导出 | server 日志 `POST /api/default/v1/logs` → 200，OpenObserve `default` 流有记录 |
| 指标导出 | 落表 34 个，含 `stock_api_requests` / `stock_api_duration_ms{,_sum,_count,_max,_min,_bucket}` |
| 维度正确 | 打 4 个接口 → 恰好 4 条序列，`endpoint=StockPortfolio.{GetAccounts,GetTrades,ListBackups,GetFees}`、`outcome=ok`、`service_name=Baihua.Server` |
| 耗时 | GetTrades 136.42ms、GetAccounts 119.63ms（含首调 EF 预热）、GetFees 6.39ms、ListBackups 3.92ms |
| 反向验证 | 停容器 → `bh doctor` 报 `[WARN] 观测栈 openobserve … OTLP 导出静默失败`、`bh openobserve status` 报「容器未创建」；重启后 34 个流仍在（卷保留） |

过程中踩到两个必须记住的点：① **口令强度**——OpenObserve v1.2.0 要求 root 口令同时含大小写、数字、特殊字符，不满足时容器不是报错退出而是**线程 panic 后反复重启**，而 OTLP 侧只表现为「导出不成功」，极易误判成网络问题；历史 `openobserve-password.txt`（2026-08 生成，24 位无特殊字符）正是这种，已被 `bh` 自动重写。② **口令必须与 `bh-server` 注入的来源同一份**（`%BAIHUA_HOME%\openobserve-password.txt`），否则「服务用 A 推、容器认 B」→ 全 401 而界面无感。

顺带修掉一个既有 bug（不在本条范围内，但被这次重启暴露）：`Resolve-ServiceList` 在**只指定一个服务**时 `return @(x)` 被 PowerShell 展开成单个 hashtable，导致 `$targets.Count` 变成键数 4、`$targets[$i]` 取到 `$null`——`bh stop server` 打印「[stop] done」却什么都没停、`bh restart server` 报「端口 15s 未释放 → 已在运行，跳过」。改为一律 `return ,@(...)` 并同步修正 `Invoke-Build` 里的 `@(Resolve-ServiceList …)` 包裹（否则会变成嵌套数组）。实测 `bh stop server` 真停、webui 不受影响，`bh restart webui` 只重启 webui。

**仍未做**：OpenObserve 的仪表板/告警规则没有预置（现在只有一个空库 + 原始指标）；`bh start` 不会自动拉起 openobserve（与 open-webui 一致，属可选组件，靠容器 `--restart always` 与 WSL 一起活）；`stock.quote.*` / `stock.kline.*` 还没在真实行情调用下验收（本轮接口都是账本类，未触发外部行情源）。

**工作量**：1 天（本轮约半天）。

**2026-12-09 补齐（第十一轮）：`bh` 启停健壮性**。第十轮收尾时记录了一个未修的竞态（`bh stop webui` 后立刻 `start`，`Start-One` 见端口未释放就跳过，服务已死却报成功、pid 文件写成空值）。本轮先做 6 次连续停启均通过，确认它是 1~2s 的窄窗口，于是从代码路径找**与时序无关也成立**的确定性缺陷：端口被外来进程占用时 `Start-One` 仍 `return $true`、`Wait-StartedService` 只看端口开、`Update-RealPid` 在 `$conn` 为空时写出空 pid 文件、单服务 `stop` 没等端口释放就打印 `done`。统一改为：新增 `Get-PortOwnerInfo` 分类 `closed/ours/dotnetrun/foreign`（枚举全部监听者并优先认 `bh-*`，因为 Windows 允许 `0.0.0.0` 与 `127.0.0.1` 同时绑同端口）；外来进程占位 → start 报失败、stop 不越权杀它；本服务但 pid 未登记 → 等 5s 后认领而不误杀；`stop` 一律等到端口真正释放才报 `done`。验证矩阵含外来 `node` 独占 5177、删 pid 文件后认领、幂等快路径、单服务/全服务 stop/start/restart，以及真实接口 200；全量单测 1735/1735。详见 `docs/STOCK_REVIEW_2026-12-09.md` 第二十节、`tools/bh/README.md`「启停语义」。

> 该轮只改 `tools/bh/win/native/bh.ps1` 与文档，未动 C# 代码；linux/mac 的 native 脚本是另一套，未同步。

### 14. 文档与 API 参考

把 `appsettings.json` 的 `Stock` 段（`SnapshotHour/SnapshotMinute/BackupEnabled/BackupKeep/BackupDirectory`）与全部 `/portfolio/*` 端点整理成一页表（路径 / 参数 / 返回要点 / 边界），放进 `docs/`，省掉每次翻代码。

**2026-12-09 完成（第十二轮）**：产出 `docs/STOCK_API_REFERENCE.md`，含六节——通用约定、**6 个 `Stock` 配置键**（比原需求多了 `SlowRequestMs`）、39 个端点分五组的表、两张分页口径表、采样上限与截断回显表、仍未做清单。整理时纠正两处容易踩的事实：① `appsettings.json` 里**没有显式 `Stock` 段**，六个键全靠代码默认值，要改得自己加段或用 `Stock__Xxx` 环境变量；② `GET /api/stock/trade-plan` 不在 `/portfolio/` 前缀下，按前缀搜端点会漏掉它。另外把本轮 `capital` 的**破坏性变更**（数组 → 分页对象）单独标注，提醒第三方调用方改解析。

**工作量**：0.5 天（本轮约 1 小时）。

---

## 四、明确不建议做的（附理由）

| 想法 | 为什么不做 |
|---|---|
| 让最小持仓数「自动学习」 | 样本量是「快照天数 × 持仓条数」，几十条样本上做拟合必然过拟合，得到的门槛会让规则时开时关 |
| 用 AI/模型预测来调阈值 | 这是「用未来数据选参数」的变种，结果无法验证；调参的价值是**事后核对**，不是预测 |
| 对调参结论宣称「统计显著」 | 样本非独立（同一天多只票、同一票跨多天）、且只覆盖拍过快照的日子，任何显著性检验前提都不成立 |
| 把 `StopLossRatio` 做成按板块不同 | 止损是仓位纪律，不是交易规则差异；分板块调只会让人找借口不执行 |
| 回放里「补造」缺失的现金历史 | 现金历史不可回溯，任何补造都是编数据；正确做法是标记不可信 + 让用户补录 |

---

## 五、建议的推进节奏

| 顺序 | 内容 | 产出物 | 预估 |
|---|---|---|---|
| 第 1 周 | P0 全部（1–4） | 权重口径标记、导出事务、merge 冲突清单、回放锚点 | 3 天 + 回归 |
| 第 2 周 | P1 前三条（5–7） | 历史快照补录、账户调拨、费用分板块 | 3 天 + 回归 |
| 第 3 周 | P1 后两条（8–9） | 成本价收敛、样本分层 | 2 天 + 回归 |
| 第 4 周 | P2（10–14） | 缓存并发、前端拆分、分页、埋点、文档 | 4 天 |

每一轮的固定收尾（沿用前二十二轮的做法，不要省）：**真实落地代码 → `dotnet test` 全绿 → `bh stop/build/start` → 真实接口 E2E（含空账本与边界参数）→ 七表清到 0 行并核验 → 更新本文档与 `STOCK_P1_REVIEW_R2.md` → commit → 中文结论先行、带表格与边界说明**。

> **2026-12-09 更正（E2E 前置条件，此前记录有误）**
>
> 1. `bh` **在 PATH 里**：`C:\Users\lumin\.local\bin\bh.ps1`（自包含定位器，转发到仓库 `tools\bh\bh.ps1`）。之前记的「bh 不在 PATH」是误判——用 bash 的 `which bh` 检查，而 bash（MSYS）不解析 `.ps1` / `.cmd`，只有 PowerShell / cmd 能解析。**结论：在 PowerShell 工具里直接 `bh <cmd>` 即可，不要再用 bash 判断。**
> 2. 真实障碍不是 PATH，而是**运行中的二进制陈旧**：8788 由 `out\native\server\bh-server.exe` 提供（`bh status` 报 release），该产物构建于 10:34，而当天三轮改动落在 11:25–11:56（P0-2/4、P0-1/3、P1-5/6/7）。判定证据：`GET /api/stock/portfolio/fees` 只返回 5 个平铺字段，没有源码里已有的 `fund` / `bond` / `hkConnect` 分板块块。
> 3. 因此**任何真实接口 E2E 前必须先 `bh stop` → `bh build` → `bh start`**，否则测的是旧代码，结论无效（Windows 下 `out\native` 被占用时 build 会因文件锁失败，必须先 stop）。
> 4. 该实例的股票账本是空的（`/portfolio/accounts` 与 `/portfolio/cash` 均返回 `[]`），写接口在此库上跑风险很低；但仍按惯例「造数 → 验证 → 七表清 0」。

---

## 六、验收底线（写给未来的自己）

1. **口径必须能一句话说清**：任何权重、收益、回撤数字，都要能回答「分子是什么、分母是什么、缺数据时退化成什么」。
2. **缺数据要显形，不能默认 0**：现金未记、本金未记、K 线缺日、快照稀疏，都要在返回值里带标记，而不是悄悄算出一个漂亮数。
3. **结论要有样本量**：任何「均值 / 命中率」旁边必须写条数；样本 < 10 时只当方向参考。
4. **测试数据必须清干净**：七表逐表 `count=0`，备份目录不留测试文件；清完再复述一遍条数。
