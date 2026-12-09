# 股票账本第三轮 Review（基线：第二十二轮 `1063162` + 规划文档 `430fcc1`）

> 日期：2026-12-09　范围：`StockPortfolioService`（3088 行）/ `StockAdvisorService` / DTO 契约 / 控制器 / `StockTradeReplayTests`
> 验证：`dotnet test tests/Baihua.Family.Tests -p:BaseOutputPath=bin/Review/` → **1558 通过 / 0 失败**；东财 K 线返回顺序实测为升序。
> 判定：**发现 1 个此前被 E2E 误判通过的 P0 取价 bug**（回放市值/权重全错），2 个新口径 bug，规划文档另有 3 处描述与实现不符。建议先修 P0 再谈调参结论。

---

## 一、P0：会让结论系统性错误

### P0-A【新发现，最严重】逐日回放取价取的是「最早一根 K 线」，不是当天

**位置**：`StockPortfolioService.GetTradeReplayAsync` L1046–1050

```csharp
if (klines.TryGetValue(code, out var k))
{
    var idx = k.FindIndex(x => x.Date <= day);   // ← 升序数组里返回第一个满足条件的，即最早那天
    if (idx >= 0) price = k[idx].Close;
}
```

`LoadKlinesAsync`（L1189）拉的是 `days + 60` 根、按东财返回顺序 `Add`，而东财 `klines` 实测为**升序**（`2026-12-07, 12-08, 12-09`）。`FindIndex(Date <= day)` 在升序序列里必然命中索引 0（最老的一根，约半年前），于是**回放窗口内每一天的价格都是同一个值**。

**为什么前几轮 E2E 没发现**：第二十一轮的记录写着「11-29 之后 700 股 × 37.80 = 26,460，之前 1000 股 × 37.80 = 37,800，股数与成交完全对得上」——它只核对了股数，价格恒定 37.80 恰好是这个 bug 的症状，却被当成正常结果盖章。

**影响链条**：`RecentDays.MarketValue/TopWeight` 失真 → `samples` 里的权重失真 → `FlaggedCount` 错 → `AvgForward20Pct/AvgForward5Pct/DownRate20` 全错 → 第二十二轮的「短窗均值 −0.30%」等结论不可信。注意 `ForwardReturn` 用的是 `FindIndex(Date >= signalDate)`（L1213），那是对的，**只有回放取价这一处错**，前瞻收益本身没被污染。

**修复**：`FindLastIndex(x => x.Date <= day)`；并在 `LoadKlinesAsync` 解析后显式 `parsed.Sort((a,b) => a.Date.CompareTo(b.Date))`，把「升序」从隐式假设变成契约。

**验收**：单测注入可预测的升序 K 线（如 D-3=10、D-2=11、D-1=12），断言回放最近三天的 `MarketValue` 分别是 `shares×12 / shares×12 / shares×12` 中对应值而非同一值；E2E 用真实行情核对 `recentDays` 里相邻两天价格确实不同。

### P0-B【新发现】`minHoldings` 筛选后，baseline 与候选样本口径不一致

**位置**：`GetRuleTuningAsync` L733、L736–751、L784、L878、L890

```csharp
var rawSamples = samples;                       // L733：未筛选全集
if (minHoldings > 1) { ... samples = filtered; }// L747：samples 变成筛选后
var baselineStat = Measure(samples);            // L784：baseline 用筛选后样本
...
var flagged = rawSamples.Where(s =>            // L878：minholdings 组却用未筛选全集
    eligible.Contains((s.Date, s.Account)) && s.Weight > MaxSingleWeight);
...
Edge20Pct = stat.f20 - baseline.AvgForward20Pct // L890：两者相减，基准不同口径
```

传 `minHoldings>1` 时，`baseline.AvgForward20Pct` 来自筛选后的小样本，`minholdings` 候选的 `stat.f20` 来自全集子集，`Edge20` 是「两个不同样本集的均值之差」，没有解释力。集中度/止损两组用的是筛选后 `samples`（L810、L829），只有 `minholdings` 组漏了。

**修复**：把 baseline 拆成两份——各组用各自样本集的基准；或统一规定 `minholdings` 组也用筛选后的 `samples`。更干净的做法是 `Measure` 内部自带 baseline，`Edge20` 不再跨样本集相减。

**验收**：单测构造「4 只/3 只/2 只持仓」三档样本，传 `minHoldings=3`，断言 `minholdings` 组 `Edge20 = 候选均值 − 同源基准`，而不是减去筛选后的基准。

### P0-C【新发现】短窗兜底制造「虚假超额」

**位置**：`Measure()` L756–782 + L822/853/890

`baseline` 的 `AvgForward20Pct` 只统计**完整 20 日**（L776 `f20s.Count`），短窗值单独放 `shortAvg`。当基准的 `measured=0`（样本太近）时 `baseline.AvgForward20Pct = 0`，而某个候选若有 1 条完整样本，`Edge20 = stat.f20 − 0 = stat.f20`，被显示成一个正的超额——其实是基准缺失。第二十二轮给候选加了 `MeasuredShort/AvgForward20ShortPct`，但没有解决基准这一侧。

**修复**：`Edge20Pct` 仅在 `baseline.measured > 0 && stat.measured > 0` 时计算，否则返回 `null`（DTO 用 `decimal?`），UI 显示「—」。

**验收**：单测构造「基准 0 条完整、候选 1 条完整」，断言 `Edge20 == null` 而非正数。

---

## 二、P1：描述与实现不符 / 口径待收敛

| # | 位置 | 问题 | 建议 |
|---|---|---|---|
| P1-A | L870 `Enumerable.Range(1, Math.Max(4, Math.Min(5, maxDayCount)))` | 文档写「候选 1/2/3/4，按历史最大持仓数封顶」，但表达式下限恒为 4：历史最多 2 只时仍给 1/2/3/4，其中 3/4 永远命中 0 条；历史 10 只时也只到 5。描述与实现都不自洽 | 要么真的按 `maxDayCount` 封顶（`Range(1, Math.Min(4, maxDayCount))`），要么把文档改成「固定 1–4，历史不足 4 只时高档命中 0 条」 |
| P1-B | `AdjustCashAsync` L3078–3085 | 现金可以为负（买入直接 `Cash += delta` 无下限）。规划文档 P0-1 写「现金为负（**手动录现金小于买入金额**）」，但 `SetCashAsync` L1489 明确拒绝负数——负现金只可能由买入扣款产生 | 在 `AdjustCashAsync` 扣款后若 `Cash < 0` 记 warning 并在 `/diagnostics` 加 `CASH_NEGATIVE`；文档改成「买入扣款超过已记现金」 |
| P1-C | `ApplyRules` L1336–1337 | 最低佣金提示写死 `5m / MarketValue`，费率可配后 `MinCommission` 可能不是 5，提示失真 | 把 `fees.MinCommission` 传进 `ApplyRules`（现签名只传了 `minTicketValue`） |
| P1-D | L1157–1161 | 规划文档 P0-4 描述「建仓在窗口外、清仓在窗口内 → 起点反推成负值」，核对代码 L982 `shares[k] = -kv.Value`：该场景 `netDelta = -清仓量`，反推为正，**不会出负值**。真正出负值的是「窗口内净买入 > 当前持仓」（如窗口买 1000、窗口外卖 500、当前 500 → 起点 −500） | 修正文档触发条件；负值样本不要只跳过，按规划文档原意加 `anchorUnreliable` 标记并在 Notes 列代码数 |
| P1-E | L2822–2827 vs L2320–2330 | 成交导入去重键只有「代码+日期+方向+数量+价格(±0.01)」，而 merge 恢复的 `TradeSignature` 是 9 字段全字段。同日同价同量但费用不同的两笔真实成交会被误吞 | 统一到同一签名函数，或至少把 `Fee` 纳入导入去重键 |

---

## 三、规划文档核对意见

| 规划项 | 核对结论 |
|---|---|
| P0-1 权重分母口径 | **成立**，但成因描述要改（见 P1-B）。建议连同 `CASH_NEGATIVE` 体检一起做 |
| P0-2 导出一致性快照 | **成立**。`GetExportAsync` L2005–2072 七条查询确无事务，SQLite WAL 下各自取快照 |
| P0-3 merge 冲突裁决 | **成立**。L2141–2213 一律「库里优先」跳过，只给汇总 warning，无逐条冲突清单 |
| P0-4 回放起点股数 | **问题真实但描述反了**（见 P1-D），且优先级应低于 P0-A——取价错了，锚点修得再准权重还是错的 |
| P1-5 历史快照补录 | 成立，且与 P0-A 的验收互相依赖（补录需要正确的价格口径） |
| P1-6 账户间调拨 | 成立。注意 `GetPerformanceAsync` L505–507 的 `netFlow` 按 `deposit/withdraw` 二值算，届时 transfer 必须成对抵消 |
| P1-7 费用分板块 | 成立。另注意 `ApplyRules` 的 5 元硬编码（P1-C） |
| P2-10 K 线并发+缓存 | 成立，且能顺手解决 P0-A：缓存层应强制升序排序 |

**节奏建议调整**：原计划第 1 周做 P0-1~4，建议把 **P0-A 提到最前单独一个提交**（约半天），因为第二十一/二十二轮所有回放与短窗结论都需要基于修复后的取价重跑一遍；否则在错误市值上叠加口径优化，等于把结论修得更精致但更错。

---

## 四、验证记录

- 全量单测：`1558 / 1558` 通过（含 5 个账本回归类、`StockTradeReplayTests` 5 条）。
- 东财 K 线顺序：`curl push2his.eastmoney.com/...kline/get?lmt=3` 返回 `2026-12-07, 12-08, 12-09`，确认升序。
- 工作区未改动任何代码；本文仅为 review 结论。

> 本文为代码审查记录，讨论的是功能实现口径，不构成任何投资建议。

---

## 五、修复记录（2026-12-09，用户确认后执行）

- `978348d`（**P0-A 单独提交**）：`LoadKlinesAsync` 解析后显式升序排序；回放取价改 `FindLastIndex(Date <= day)`；抽出 `protected virtual FetchKlineRawAsync` 便于单测注入 K 线；新增升序/倒序两组回归，断言逐日市值分别为 `1000×10 / 1000×11 / 1000×12`。
- `e7e7acf`（P0-B + P0-C）：`minholdings` 候选改用筛选后的 `samples`，与 baseline 同源；`Edge20Pct` 改 `decimal?`，基准或候选无完整 20 日样本时为 `null`，Web 表格显示「—」；新增注入 K 线的口径回归（断言 `Edge20 = 10% − 2.5% = +7.5%`，旧实现为 −7.5%）。
- 验证：家庭模块全量单测 **1561/1561** 通过（新增 3 条）；`Baihua.Web` 编译 0 错误。DTO 改为 nullable 后，仓库内无其他消费方（移动端/插件均未引用 `Edge20Pct`）。
- **仍需重跑**：第 21/22 轮 E2E 的回放与短窗结论需在正确取价下重跑（本次单测用注入 K 线，未连真实行情）。

---

## 六、P1 修复记录（同日继续处理）

| # | 改动 | 验证 |
|---|---|---|
| P1-A | 最小持仓候选改 `1..min(4, 历史最大持仓数+1)`，历史最多 2 只时不再给永远 0 命中的 3/4 档；同步修订第二十二轮文档描述 | 新增 `Tuning_MinHoldingsCandidates_CappedByHistory`，断言候选 1/2/3 |
| P1-B | 负现金只来自 `AdjustCashAsync` 买入扣款：`SetCashAsync` 拒负数，扣款后现金为负记 warning；`/diagnostics` 新增 `CASH_NEGATIVE` warn 与差额；修订规划文档 P0-1 成因 | 新增 `Diagnostics_FlagsNegativeCashFromBuyDeduction` |
| P1-C | `ApplyRules` 新增 `minCommission` 参数并传给提示文案，调用点传 `fees.MinCommission` | 新增 `ApplyRules_MinCommissionHint_UsesConfiguredFee`（10 元 / 8000 市值 → 0.13%） |
| P1-D | 回放新增 `AnchorUnreliableCodes` + Notes 列出反推为负的代码；修订规划文档 P0-4 触发条件（负值来自「窗口内净买入 > 当前持仓」，不是「窗口外建仓、窗口内清仓」） | 新增 `NegativeAnchor_IsMarkedAndExplained` |
| P1-E | 成交导入去重改用 `TradeImportSignature`（账户+代码+日期+方向+股数+价格按分取整+费用），与 merge 的全字段签名分工明确 | 新增 `Import_DifferentFee_IsNotTreatedAsDuplicate`；原有重复粘贴测试仍通过 |

- 验证：家庭模块全量单测 **1566/1566** 通过（较 P0 修复后 +5 条），Web 编译 0 错误（仅既有 Settings.razor 一条 warning）。
- `AnchorUnreliableCodes` 是新增 DTO 字段，仓库内无其他消费方；Web 的回放 Notes 区域会直接显示新加的说明。
- 规划文档 P0-4 的第 1/3 条随后也已完成，见第七节。

---

## 七、规划文档 P0-2 / P0-4 收尾（同日继续）

| 项 | 改动 | 验证 |
|---|---|---|
| P0-2 | `GetExportAsync` 七表查询包进 `IsolationLevel.Serializable` 只读事务；对账逻辑抽成 `BuildReconciliation` 供接口与导出共用；导出自带 `Warnings`（差异摘要 + 前 3 条原因，不阻断备份） | 新增 `Export_SelfCheck_WarnsWhenHoldingsDoNotMatchTrades`；原导出/恢复 10 条全过 |
| P0-4 | `auto`/`snapshot` 用快照明细股数做当天锚点并延续到后续日子；`?windowAnchor=auto\|ledger\|snapshot` 透传控制器与 Web API（默认 auto、非法值回退 auto）；`AnchorUnreliableCodes` 中可被快照修复的会注明；**Drift 仍按纯流水倒推口径校验**，新增 `WindowAnchor`/`SnapshotAnchorDays` 回显 | 新增 `SnapshotAnchor_OverridesLedgerReverse`（3 组）与 `SnapshotMode_OnlyReplaysDaysWithSnapshotDetail`；原 `DetectsDrift_WhenHoldingsHaveNoTrades` 保持通过 |

- 验证：家庭模块全量单测 **1571/1571** 通过（较 P1 阶段 +5 条），Web 编译 0 错误。
- 边界：`snapshot` 模式下没有快照明细的窗口日会被排除；Web 面板仍用默认 auto，未加三档切换控件。
- 规划文档 P0 剩余：**P0-1 的 `WeightBase` 分层标记**、**P0-3 的 merge 冲突清单 + `onConflict=overwrite`**。

---

## 八、规划文档 P0-1 / P0-3 收尾（同日继续）

| 项 | 改动 | 验证 |
|---|---|---|
| P0-1 | 回放与调参加载快照时同时取 `Cash`，样本按 `snapshot`/`cashMissing`/`cashNegative`/`signal` 分档；DTO 新增 `WeightBaseCounts`、回放逐日 `WeightBase`；权重**不截断**（负现金那天的 1.25 保持原值），Notes 明确「口径不完整的权重是上限值」；负现金的 `CASH_NEGATIVE` warn + 差额提示此前已在 P1-B 完成 | 新增 `WeightBase_SplitsSnapshotMissingAndNegativeCash`、`Tuning_CountsWeightBasesAndWarnsOnIncompleteDenominator`；回放 13/13、调参 11/11 通过 |
| P0-3 | `StockLedgerRestoreRequest.OnConflict=keep\|overwrite`（默认 keep，非法值直接拒绝）；merge 预检返回 `Conflicts`（表/键/字段/库里值/备份值/建议），`Overwritten` 分表计数；`overwrite` 只改 holdings 的 Shares/CostPrice、cashes 的 Cash、snapshots 的 Equity，键与流水不动；Web 备份区加了模式/策略切换与冲突清单表格（上限 50 条） | 新增 `Restore_MergePreview_ListsConflicts_WithoutWriting`、`Restore_MergeKeep_DoesNotOverwriteConflictingValues`、`Restore_MergeOverwrite_UpdatesOnlyNonKeyFields`、`Restore_RejectsUnknownConflictPolicy`；原 6 条恢复测试保持通过 |

- 验证：家庭模块全量单测 **1577/1577** 通过（较上轮 +6 条），Web 编译 0 错误。
- 规划文档 P0（1–4）现已全部落地；未做的只剩 E2E 层：真实并发一致性、三档锚点前端控件、`cashMissing` 随补录现金消失、`merge` 预检清单走真实备份——均已在规划文档标注。
- 仍需提醒：第 21/22 轮 E2E 的回放与短窗结论是在 P0-A 修取价之前得出的，需基于修复后的口径连真实行情重跑，单测的注入 K 线不能替代这一步。

---

## 九、规划文档 P1-5 / P1-6 / P1-7（同日继续）

| 项 | 改动 | 验证 |
|---|---|---|
| P1-5 历史快照补录 | `POST /portfolio/snapshots/backfill`（`date + account + dryRun`）：股数「当前 − 该日之后净变化」倒推、成本价按该日及之前流水正推加权平均、价格取该日或之前最近一根 K 线、现金「当前 − 该日之后买卖/分红/出入金影响」倒推；只有现金、无持仓/流水的账户不进历史（现金录入没有时间轴）；聚合快照按（日期,账户）upsert、明细整体重写；今天/未来直接拒绝；负锚点进 `SkippedCodes`、成本还原不了计数、缺 K 线按成本估算，全部写进 `Warnings`。Web 净值面板加日期 + 预览/确认补录与账户清单 | 新增 `Backfill_ReversesTradesAndUsesThatDayClose`（1000 股、该日收盘 11、现金 39995、真实收益 995）、`Backfill_DryRun_DoesNotWrite`、`Backfill_RejectsTodayAndFuture`、`Backfill_NegativeAnchor_IsSkippedAndReported`、`Backfill_SameDayTwice_UpsertsInsteadOfDuplicating`、`Backfill_WithoutTrades_FallsBackToCurrentCostWithWarning`、`Backfill_AccountFilter_OnlyTouchesThatAccount`、`Backfill_CashOnlyAccount_IsNotInventedIntoHistory`，8 条全过 |
| P1-6 账户间调拨 | `POST /portfolio/capital/transfer` 写 `transfer_out`/`transfer_in` 两条配对流水；删一条连另一条一起删并双向冲回；`RecordCapitalFlowAsync` 拒绝 transfer 类型并提示走调拨入口；Web 出入金面板加调拨一行 | 新增 5 条（搬现金后两边 `realProfit` 都是 0、组合本金仍 2 万；同账户/超额/负数拒绝；删除成对回滚；出入金总额不含调拨；单笔记账拒绝 transfer）；**修正原验收条件**——账户本金必须跟着调拨走，否则 B 凭空多 4000 收益 |
| P1-7 费用分板块 | `StockFeeMath.BoardOf` 按代码段识别 ETF/LOF（51/56/58、15/16/18）、可转债（11/12）、港股通（5 位或 `.HK`）；`StockFeeSettings` 加 `Fund/Bond/HkConnect` 覆盖（默认：ETF 免印花税与过户费、可转债万 0.5/最低 0.1、港股通印花税双向 0.1% + 其他 0.0077%）；买入/卖出与「最低佣金摊薄」提示都按有效费率；未填覆盖回退主板 | 新增 `StockFeeMathTests` 22 条（含板块识别 14 组 InlineData、A 股 5.1/10.1、ETF 双向 5、可转债 0.5、港股通双向 15.77、自定义覆盖、空覆盖回退、无代码等价 A 股） |

- 验证：家庭模块全量单测 **1612/1612** 通过（较上轮 +35 条），Web 编译 0 错误。
- 口径要点（写给未来的自己）：
  - 补录的现金流倒推依赖「买卖/出入金都记全」，没记现金的账户补出来是 0，`CashRecorded=false` 会显形；规则信号**不重建**。
  - 本金有两套口径：组合用 `ExternalNetFlow`（只算外部出入金，调拨两条腿抵消），账户用 `AccountNetContribution`（含调拨，保证账户真实收益不失真）。
  - 费用按代码取有效费率，`ApplyRules` 的佣金摊薄提示也用该板块的最低佣金。
- 未做（都在规划文档标注）：E2E 层——补 3 天快照看 TWR/回撤变化、调拨后过一遍 `/pnl-attribution`、ETF 与主板各一笔核对券商费用。

---

## 十、E2E 层补齐（同日，真实接口跑通）

前九轮所有验证都在单测层，E2E 一直是「写着验收条件但没跑」。这次把 release 实例重建后，用真实 HTTP 接口把积压的 6 项一次跑完，并因此发现两个真问题。

### 10.1 前置：`bh` 与「跑的到底是哪份代码」

| 误判 | 事实 |
|---|---|
| 记过「`bh` 不在 PATH」 | 在。`C:\Users\lumin\.local\bin\bh.ps1`（自包含定位器 → 仓库 `tools\bh\bh.ps1`）。用 bash 的 `which bh` 检查必然失败，因为 MSYS 不解析 `.ps1`/`.cmd`；PowerShell 里 `Get-Command bh` 正常。**以后判断 CLI 是否可用要按形态选 shell。** |
| 以为「8788 没实例，所以跑不了 E2E」 | 有实例，且 `out\native\server\bh-server.exe` 在跑；真实障碍是**产物陈旧**——构建于 10:34，而当天三轮改动在 11:25–11:56。判定证据：`/portfolio/fees` 只返回 5 个平铺字段，缺源码里已有的 `fund`/`bond`/`hkConnect`。 |

- 顺带确认：`bh stop` 是 `bh build` 的前置。Windows 下 `out\native` 被运行进程锁着，不 stop 直接 build 会因文件锁失败。
- 该实例股票账本为空（accounts/cash 均 `[]`），写接口在此库上跑风险很低，「不愿在真实账本上跑写接口」的顾虑不成立。

### 10.2 本轮新发现并修复的两个问题

| # | 问题 | 影响 | 修复 |
|---|---|---|---|
| 1 | **K 线只有东财单源，且该源在某类网络下不可达**。实测同一主机 `push2.eastmoney.com`：`/api/qt/ulist.np/get`（实时行情）返回 200，`/api/qt/stock/kline/get` 被重置连接；`push2his.eastmoney.com` 同样被重置（换 UA / 强制 HTTP1.1 / 走 http 均无效，curl exit 52/56）。表现是补录快照时「2 条持仓没有该日的 K 线，市值按成本价估算」、回放 `measured20=0` | 补录、逐日回放、阈值调参、区间收益**四条链路全部失去行情**，只退化成成本价估算——数字看着正常但没有行情参与 | 新增 `StockKlineSources`（纯函数：地址构造 / 腾讯符号映射 / 两源解析归一），`FetchKlineAsync` 东财失败自动降级腾讯 `web.ifzq.gtimg.cn` 前复权日线；两源统一成「日期,开盘,收盘,…」位置约定，上层 `parts[0]`/`parts[2]` 解析零改动。覆盖股票/ETF/可转债（北交所腾讯无数据，自动继续降级） |
| 2 | **`windowAnchor=snapshot` 下 Drift 全部误报**。snapshot 模式把展示日历裁成「只剩快照日」，而 Drift 对照用的「纯流水倒推」也走这条裁剪后的日历，于是窗口起点到第一个快照日之间的建仓成交不再被重演，倒推股数停在起点值（通常 0） | 一本流水**完整**的账被报成「倒推股数与快照明细 8/8 全部对不上」，恰好会把「流水有缺口」这个真信号淹没 | 把「纯流水倒推」与展示日历解耦：另存 `ledgerCalendar`（未裁剪），单跑一遍只产出逐日倒推股数供 Drift 对照；顺带把重复三处的股数增量算法抽成 `ShareDelta`，避免口径再分叉 |

- 回归：新增 `StockKlineSourcesTests` 23 条（符号映射 15 组、两源解析、空响应/坏 JSON 降级）、`SnapshotMode_DriftStillReplaysTradesBeforeFirstSnapshot`、`SnapshotMode_DriftStillDetectsRealGap`（反向保护：真缺流水仍要报）。
- 修复前后实测：`windowAnchor=snapshot` 的 `drift` 由 **8/8 → 8/0**；补录 11-24 的市值由「成本价 150000」变成「真实收盘 146000（100×1460）」。

### 10.3 E2E 逐项结果

| 验收项 | 结果 |
|---|---|
| `cashMissing` 随补录现金消失 | ✅ 只录持仓不录现金时 `cashRecorded=false`、仓位 100%；`POST /portfolio/cash` 后转 true，权重分母含现金（600519 权重 100% → 44.38%，合计口径 42.99%） |
| 账户调拨 | ✅ A→B 5000 写入 `transfer_out`/`transfer_in` 两条配对流水；组合层 `totalPrincipal` 175000、`realProfit` 不变；账户层本金按 `AccountNetContribution` 跟着走（170000→165000、5000→10000），与修正后的验收条件一致 |
| 补 3 天快照看 TWR/回撤 | ✅ 补前 `periods=[]`；补 11-24/25/26 后 TWR 4.51%、最大回撤 0.17%；重复补同一天 `inserted=0 updated=2` 且总资产不变（无重复行） |
| 三档锚点 | ✅ `auto`/`ledger` 走 14 天、`snapshot` 裁到 4 个快照日；`weightBaseCounts` 从 `{snapshot:0, cashMissing:2}` 变为 `{snapshot:8, cashMissing:0}` |
| merge 预检走真实备份 | ✅ 备份 28 条 → 改 510300 1000→1200 → `mode=merge&onConflict=keep` 预检返回 `applied=false`、`skipped` 七表 28 条、`conflicts=holdings E2E-B/510300 Shares db=1200 bak=1000 keep`；换 `overwrite` 预检 `overwritten.holdings=1`，`confirm=true` 后确实回写 1000 |
| ETF 与主板各一笔核对费用 | ✅ 主板 600519 卖 100@1500（15 万）费用 **114.00** = 佣金 37.5 + 印花 75 + 过户 1.5；ETF 510300 卖 20000@4.06（8.12 万）费用 **20.30** = 佣金 20.3，印花与过户为 0。与 `/portfolio/fees` 分板块口径逐项对得上 |

- 收尾：七表逐表 `count=0`（`StockHoldings`/`StockTrades`/`StockAccountCash`/`StockCapitalFlows`/`StockDailySnapshots`/`StockSnapshotHoldings`/`StockRuleSignals`），备份目录清空，`out/e2e` 临时文件删除，接口层复核 `holdings=0`、`periods=[]`。
- 全量单测 **1637/1637** 通过（1612 + 23 K 线源 + 2 回放），Web 与服务端均编译 0 错误。

### 10.4 仍留的边界（不修，但要记住）

1. **行情与 K 线都可能被网络环境掐断，且是间歇性的**：本轮 12:02 行情通、12:12 起 `ulist` 也连续 000。K 线有腾讯兜底，**实时行情没有兜底**——一旦被拦，市值全部退回成本价、盈亏记 0，只靠 `warnings` 里那句「N 只标的未取到行情」显形。若要再加一层，可照 `StockKlineSources` 的样式补腾讯 `qt.gtimg.cn` 行情源。
2. `merge` 只增不删：`overwrite` 改写 `holdings.Shares` 不会同步流水，恢复后 `/reconciliation` 会报「流水比台账多 200 股」——这是**正确行为**（对账本来就该点出脱节），但恢复后应先看对账再动手。
3. `windowAnchor` 三档目前只有接口透传，Web 面板仍固定 auto，没有切换控件。

---

## 十一、E2E 补测（同日第二轮）：把「验收条件写了但没跑」的四项跑掉

第十节跑完六项后，按 `STOCK_NEXT_STEPS.md` 每条末尾的「验收」逐字核对，发现还有四项只是写在文档里、实际没测。补测过程中又抓到一个真 bug。

### 11.1 补测清单

| 验收条件（原文） | 结果 |
|---|---|
| P0-4「E2E 用 90 天窗口 + 60 天历史，确认受影响的代码被列出」 | ✅ 造出「窗口内净买入 1000 > 当前持仓 400」→ 三档均返回 `anchorUnreliableCodes=['600036']` 并给出条数说明；补一天快照后 **auto 自动修复（`unreliable=[]` + 「其中 1 个代码已用快照明细股数做锚点修正」）、ledger 仍报、snapshot 裁到 1 天也修复** —— 三档分化符合设计 |
| P1-6「E2E 验证 `/portfolio` 与 `/pnl-attribution` 都不受影响」 | ✅ 调拨 5000 前后：组合 `totalPrincipal` 110000→110000、`realProfit` 0→0；归因 `principal/realProfit/totalPnl/unrealized/realized/dividend/variance` **七项全为 0 变化**；账户层本金按 `AccountNetContribution` 跟随（N 100000→95000、M 10000→15000），两边 `realProfit` 均为 0 |
| P0-2「E2E 导出后 `counts` 与 `restore` 回读一致」 | ✅ 导出 `counts={holdings:1,trades:1,cashes:2,capitalFlows:4,...}` → replace 预检（`confirm=false`）返回同一组 counts 且 `applied=false`；`confirm=true` 真恢复后再导出，**counts 与四张表内容逐字段完全一致**（持仓/流水/现金/出入金的键值排序后全等） |
| 调拨是否污染 TWR（第十节没覆盖，属 P1-6 附带） | ❌→✅ **发现新 bug，见 11.2**。`netFlow=0` 正确，但 `twrPct` 虚增 |

### 11.2 第三个 bug：TWR 把账户间调拨算成净流入

**现象**：补 11-25 / 12-01（调拨日）/ 12-02 三天快照后，`/performance` 返回：

```
期初 114695 → 期末 113485，netFlow = 0，profit = -1210
returnPct = -1.055%（对的）      twrPct = +7.637%（错的，方向都反了）
```

同一区间没有外部资金进出时，TWR 必须与区间收益一致。**+7.637% 是凭空多出来的。**

**根因**：`GetPerformanceAsync` 里 TWR 那段（`for (var i = 1; i < window.Count; i++)`）手写了净流入：

```csharp
var segFlow = flows
    .Where(f => f.FlowDate.Date > prevDate && f.FlowDate.Date <= cur.Date)
    .Sum(f => f.Type == "deposit" ? f.Amount : -f.Amount);   // ← 错在这
```

`transfer_in` 与 `transfer_out` 都不是 `deposit`，双双落进 else 分支各记 `-Amount`，一次 5000 的调拨让段内净流入变成 **−10000**，于是 `sub = (113835 + 10000) / 114695 = 1.0794`，两天连乘得 +7.61%。

P1-6 做口径修正时，`returnPct` 与回撤净值指数都改成了 `ExternalNetFlow`，**唯独 TWR 这一段漏了**——典型的「同一口径改了两处、漏了第三处」。

**修复**：改用 `ExternalNetFlow`（只算 deposit/withdraw，调拨计 0），并在注释里写明「一次转账会让 TWR 凭空多出 7.9%」。

**验证**：
- 真实接口复测：`twrPct` 由 **+7.637% → −1.0550%**，与 `returnPct`、`maxDrawdownPct` 三者一致。
- 新增 `TransferBetweenAccounts_DoesNotChangeTwr`：三天快照总资产不变 + 两条配对调拨流水，断言 `netFlow/profit/twr/mdd` 全为 0。
- **反向验证防假测试**：把实现临时改回旧写法，该测试报 `Expected 0, Actual 100` 并失败；改回后通过。这条测试不是空跑。
- 全量单测 **1638/1638**。

### 11.3 仍未测的（诚实说明）

1. **Web 面板没有手工点过**：`/stock` 需要登录（302 → `/login`），本轮所有验证都走 HTTP 接口。补录面板、调拨行、费率三组覆盖、merge 的 keep/overwrite 切换、各面板空态文案，目前只有「编译通过 + 对应接口已验」两层保证，**没有浏览器里的实际点击验证**。
2. **真实并发写入下的一致性**：P0-2 的单测用两个 DbContext 模拟，真实并发（多请求同时写 + 同时导出）没压过。
3. **边界参数只覆盖了一部分**：非法 `windowAnchor` 回退、未来日期补录拒绝、转出超额拒绝、`dryRun` 不落库都在单测里，E2E 层只验了 `dryRun`（补录预检）。

### 11.4 本轮造数踩的两个坑（记下来避免重犯）

1. **改持仓股数会自动补 `adjust` 流水**：`POST /portfolio/holdings/{id}` 把 1000 改成 700，服务会写一条 `adjust −300` 保证流水与持仓一致。所以「用改持仓的方式造负锚点」造不出来——净变化同步被抵掉了，必须直接改库模拟「漏记卖出」。
2. **`SetCash` 与 `deposit` 叠加会重复计现金**：先 `POST /portfolio/cash` 记 100000，再 `POST /portfolio/capital` 入金 100000，现金变 200000，`realProfit` 虚增 76900。`SetCash` 是**绝对值覆盖**、`capital` 是**增量并入**，两者语义不同，造数时只能选一条路。这不是代码 bug，但是用户手动录入时很容易踩的坑。

---

## 十二、并发压测与前端点测（同日第三轮）

第十一节末尾列的「仍未测」剩两项：真实并发一致性、Web 面板手工点测。这轮把两项都做了，并发压测直接炸出一个比前三轮都严重的 bug。

### 12.1 第四个 bug（P0）：并发写入丢更新，持仓与现金被静默覆盖

**压测方法**：造一本干净账本（1 账户、1000 股、20 万现金），然后

- 20 路并发 `POST /portfolio/trades/import`，每路买 100 股（价格各不相同，避免被去重签名判成重复粘贴）；
- 同时循环 40 次 `GET /portfolio/export`，每次校验「导出里的持仓股数 == 流水累计增减」。

**修复前结果**：

```
并发写入：20 路，成功 20，失败 0          ← 全报成功
并发导出：40 次，HTTP 异常 0 次
导出内部不一致次数：40                    ← 40 次全部不一致
最终：持仓 1100.0 / 流水累计 3000.0 / trades 21 条
warnings：流水比台账多 1,900 股
```

**20 次请求全部返回 `success=true`，却丢了 19 次持仓更新**——这是最坏的一类 bug：不报错、不告警，用户只能靠事后对账发现，而那时已经不知道少了哪几笔。

**根因两层**：

1. 所有写操作都是「读持仓/现金 → 内存里改 → `SaveChanges`」，EF 发出的是 `UPDATE StockHoldings SET Shares = 1100`（绝对值），**不是** `Shares = Shares + 100`；
2. `holdings` 是在 `BeginTransactionAsync` **之前**读的，SQLite 的写锁没拿到。20 路各自读到同一个 1000、各自算出 1100，最后一个提交把前面的全盖掉 —— 典型 lost update。

**修法**：加进程内写闸门 `WriteGate`（`SemaphoreSlim`），把 16 个对外写方法的「读-改-写」整体串行。实现上把原方法体改名 `*CoreAsync`，公开方法用 `RunExclusiveAsync` 包一层 —— **方法体零改动**，且已验证这些方法之间没有嵌套调用（否则会死锁）。读操作完全不受影响。

覆盖的 16 个写入口：`TakeSnapshot` / `BackfillSnapshot` / `DeleteSnapshot` / `RecordCapitalFlow` / `TransferCapital` / `DeleteCapitalFlow` / `SetCash` / `RecordDividend` / `Restore` / `Add` / `Update` / `Sell` / `Delete` / `Import` / `ImportTrades` / `RecordBonus`。

**验证**：

| 验证 | 结果 |
|---|---|
| 单测 `StockConcurrencyTests`（临时文件库 + `Task.Run` 真并行） | 并发导入断言持仓 = 3000、并发入金断言现金 = 20000 |
| 反向验证（去掉锁） | 两条分别报 `Actual 1100` / `Actual 1000`，确认测试抓得住 |
| 修复后真实压测 | 20 路全成功、**40 次导出内部不一致 0 次**、warnings 全空、最终持仓 3000 = 流水 3000、21 条流水 |
| 全量单测 | **1640/1640** |

**为什么单测一开始假通过**：`Microsoft.Data.Sqlite` 的异步 API 是同步实现，直接 `await` 20 个调用会在同一线程上串行跑完，根本制造不出竞争；必须 `Task.Run` 才能真正并行。这一条已写进测试注释，避免以后有人把它「简化」掉。

**边界**：写闸门只在单进程内有效。若将来多实例部署，需要改成数据库级原子增量（`ExecuteUpdate(h => h.Shares + delta)`）或乐观并发令牌；已在代码注释里写明。另一个代价是写操作排队——读不受影响，补录这种秒级操作会让并发的写请求等一下。

### 12.2 Web 面板点测（登录后逐面板过）

登录走的是本机一次性令牌（`POST /api/auth/cli-token` 拿 token → `/stock-advisor?cli-token=…`），不需要密码。顺带纠正一个记错的路径：**股票页是 `/stock-advisor`，不是 `/stock`**（`/stock` 会先被中间件 302 到登录页，登录后 404，容易误判成路由不存在）。

| 面板 | 验证内容 | 结果 |
|---|---|---|
| 我的持仓 | 3000 股 / 成本 38.57 / 权重 57.8% / 规则结论「减仓…建议卖 1,300 股」/ 跨账户合计表 / 行情缺失告警 | ✅ 与接口数据一致 |
| 净值 | 「记今日快照」、补录日期选择器（年/月/日）、预览、确认补录 | ✅ **预览未写库**（按钮初始 disabled，预览后解锁）；点确认后返回「已补录 2026-12-08 快照：1 个账户新增、0 个覆盖；总资产 211,115.00（市值 126,810.00 + 现金 84,305.00），真实收益 11,115.00」，库里确实多一行 |
| 出入金 | 入金/出金表单 + 「账户间调拨（内部转账，不改本金）」的转出/转入/金额/调拨 | ✅ 控件在位，文案与口径一致 |
| 费率 | 主板四项 + **ETF/LOF 佣金·最低·过户、可转债佣金·最低、港股通佣金·最低·印花·其他** 共九项 + 分板块示例 | ✅ 「买 1 万元：A 股 ≈ 5.10 元 · ETF ≈ 5.00 元 · 可转债 ≈ 0.50 元」 |
| 账本备份 | 整本替换 / 合并补缺切换；切到合并后出现「库里优先 / 备份覆盖」；立即备份 | ✅ 备份返回「已备份 29 条数据 → …manual.json（9,988 字节）」，磁盘上确有该文件 |
| 逐日回放 | 天数/样本/超阈值/20 日/短窗/股数偏差 + 分档说明 | ✅ 「2 条用快照总资产做分母、9 条无现金记录、0 条现金为负」「倒推股数与 2 条快照明细全部对得上」 |

**一个显示口径的小问题（已修，见 12.5）**：逐日回放在「样本之后不足 20 个交易日」时，头部摘要显示「20 日 0.00%（基准 0.00%）」，而下方备注又说「完整 20 日结论为空」。接口层 `Edge20Pct` 已是 `decimal?`（调参面板会显示「—」），但回放摘要这里把空值渲染成了 0.00%，容易被读成「20 日收益为 0」。**不影响计算，只影响阅读**。

### 12.3 收尾

- 七表逐表 `count=0`，备份目录清空（点测产生的 1 份已删），浏览器已关闭。
- 提交：`107d273`（并发修复 + 两套并发回归测试）、文档提交随后。

### 12.4 四轮 E2E 累计修掉的四个 bug

| # | bug | 严重度 | 为什么单测没发现 |
|---|---|---|---|
| 1 | K 线只有东财单源且被网络拦截，补录/回放/调参/区间收益四条链路失去行情 | P0 | 单测不连真实行情，provider 是注入的假实现 |
| 2 | `windowAnchor=snapshot` 下 Drift 全部误报（8/8） | P1 | 单测的日历裁剪路径没覆盖到「快照日之外的建仓成交」 |
| 3 | TWR 把账户间调拨算成净流入，一次转账虚增 +100% | P0 | 单测只覆盖 deposit/withdraw，没有 transfer 样本 |
| 4 | 并发写入丢更新，20 次成功丢 19 次持仓更新 | P0 | 单测是串行调用，SQLite 的同步实现也让「假并发」跑不出竞争 |

四个都不是靠读代码看出来的，全是「真跑一遍」才现形 —— 这也是为什么每条验收条件都值得真的执行一次。

### 12.5 第五个 bug：无样本时把 20 日涨跌显示成 0.00%

12.2 节末尾记的那个「只影响阅读」的显示问题，这轮修掉了 —— 它不是纯前端问题，接口层也在用 0 冒充空值。

**现象**：账本里有持仓、但没有任何一条样本走满 20 个交易日（新账本、行情被拦、或标的本就没有 K 线）时：

```
头部：20 日 0.00%（基准 0.00%）
备注：没取到 K 线…涨跌结论为空
```

两句话互相矛盾。用户看到「0.00%」会读成「20 日没涨没跌」，而不是「算不出来」。

**根因**：`StockTradeReplayDto.AvgForward20Pct` / `BaselineAvgForward20Pct` 都是 `decimal`，服务端在无样本时写 `0m`，前端再原样 `ToString("F2")`。调参表也有同一处：`AvgForward20Pct` 与 `DownRate20` 在 `Measured == 0` 时仍渲染成 `0.00%` / `0%`。

**修法**（沿用 `Edge20Pct` 已有的「不能用 0 冒充」约定）：

- 回放 DTO 两个字段改 `decimal?`，无完整 20 日样本时写 `null`；这两项没有配套计数，必须靠 null 才能区分「恰好为 0」与「算不出来」。
- 回放摘要渲染改为「20 日 —（无走满 20 日的样本；基准 —）」，并加 `FmtOptPct(decimal?)` 统一处理空值。
- 调参表不改契约：该 DTO 本身带 `Measured`（能算出 20 日涨跌的条数），有计数就不必再靠 null；改为 `Measured == 0` 时 20 日涨跌与下跌率都显示「—」，并用 `title` 说明原因。
- 同一面板的 **5 日列**与**规则复盘表**也有同一毛病（无行情时显示 `0.00%`）：这两处 DTO 都缺 5 日计数，各补一个计数字段（`StockThresholdCandidateDto.Measured5`、`StockRuleReviewSummaryDto.Measured20`），前端按计数判空。**定下的规则**：DTO 已带配套计数就用计数判空，没有计数的才用 `decimal?` 把「空」编码进契约 —— 不为统一而改契约，也不为省字段而用 0 冒充。

**验证**：

- 新增 `NoFull20DaySample_ReturnsNullNotZero`（3 根 K 线 → `Measured20=0`、两个字段为 null）、`Full20DaySamples_ReturnsValue`（80 根 K 线 → 非 null，防止「一律返回 null」也能过测试）；`Tuning_...` 无行情那组补 `Measured5 == 0` 断言。
- 反向验证：把实现临时改回 `: 0m`，第一条测试报 `Assert.Null() Failure: Value of type 'Nullable<decimal>' has a value / Actual: 0`，改回后通过。
- 真实接口：建一个无 K 线的标的（`999999`）跑 `/portfolio/trade-replay`，JSON 返回 `"avgForward20Pct":null`、`"baselineAvgForward20Pct":null`，备注同时给出「没取到 K 线…涨跌结论为空」。
- 浏览器复核同一账本：回放摘要为「回放天数 1 · 样本 1 · 超阈值 1 · **20 日 —（无走满 20 日的样本；基准 —）**」；调参表基准行四列全为「—」；规则复盘表「条数 1 / 可测 0 / 5 日后 — / 20 日后 —」。
- 全量单测 **1642/1642**；Web 与服务端编译 0 错误。

---

## 十三、补上「AI 建议可回测」（同日第四轮）

### 13.1 为什么先做这一条

此前能回答「今天推了哪 10 只」，不能回答「上次推的那批后来涨了没有」：推荐结果只进分布式缓存（10 分钟 TTL），换条件或过期就没了。规则信号（`hold/review/reduce`）早就有落库 + 复盘，AI 那一路一直是断的——这正是「建议」与「可验证建议」的分界线。

### 13.2 设计取舍

- **一行 = 一批里的一只票**，`BatchId` 串起同一次模型调用。没有存成「一批一行 + JSON」：复盘要按代码取 K 线、按行算前瞻收益，一行一票才能直接复用已有的 `ForwardReturn` 口径。
- **只在 AI 真实返回后写**；缓存命中在方法开头就 `return`，不落库。否则刷新 10 次就是 10 份重复样本，命中率会被自己刷歪。
- **解析为空不写**：模型输出不可解析时写空批次，会把「批次命中率」的分母弄虚。
- **方向命中定义**：buy 之后 20 日涨、sell 之后 20 日跌算命中；**持平的算没命中**（不涨不跌不能算猜对）。没有 20 日样本 → `HitRate20 = null`，不是 0。
- **名称/行业不用接口返回值**：腾讯行情是 GBK，解错会把分隔符一起解坏；候选池里的名称是人工维护的，直接取池里的。
- **不进账本导出/备份**：AI 建议是「建议日志」而非账本数据；并入导出会把备份格式从七表扩到八表，恢复的冲突裁决也要跟着改，收益不匹配。

### 13.3 顺手补的前置缺口：实时行情没有兜底

跑 E2E 时东财实时行情 `push2.eastmoney.com` 在本机不可达（`curl` 返回 `http=000`），而 `quotes.Count == 0` 会让推荐直接抛「行情数据拉取失败」。**在这个网络环境下新功能一条样本都产生不了**。K 线早就有腾讯兜底，行情一直没有——正是之前列的第四个缺口，补 `StockQuoteSources`（纯函数）：

- 地址 `qt.gtimg.cn/q=sh600036,sz000001`，一次最多 60 个代码；
- 字段位置按真实响应逐项核对（不是照抄文档）：1 名称 / 3 现价 / 32 涨跌% / 37 成交额（**万元**）/ 38 换手率 / 39 PE / 45 总市值（亿）/ 46 PB；
- 成交额单位是万元，换算成亿要 `/1e4`（东财是元 `/1e8`），两边口径才对得上；
- GBK 解码走 `CodePagesEncodingProvider`（.NET 共享框架自带 `System.Text.Encoding.CodePages`）；解码器不可用时刻意让名称为空，而不是写入乱码。

### 13.4 验证

**单测（+24，全量 1666/1666）**

| 覆盖点 | 断言 |
|---|---|
| `BuildAiRecommendationRows` | 字段映射、批次号、`Rank` 1..N、方向兜底 buy、空列表不产行 |
| `IsDirectionHit` | buy/sell × 涨/跌/持平 + 无样本返回 `null` |
| 复盘汇总 | buy 涨 + sell 跌 → 命中率 1；反向 → 0（**有样本的 0%**）；今天刚推 → `HitRate20=null` 且备注「还看不出来」；行情缺失 → 不算 0；批次分组独立；无记录给提示 |
| `ParseTencent` | 字段位置、万元单位换算、停牌不算行情、字段不足跳过、名称不可用、多行、URL 前缀 |

**反向验证**：把 `IsDirectionHit(null)` 改成返回 `false`、`HitRate20` 无样本改成 `0m`，3 条测试转红；改回后全绿。

**真实接口（8788）**

- `GET /api/stock/recommendations?strategy=value&direction=buy&refresh=true` → 200、10 条、耗时 20.5s，日志出现 `行情改用腾讯源`（说明兜底生效）；
- 库里 1 批 10 行，`Rank` 1–10，`Model=deepseek-flash`；
- 同条件去掉 `refresh` → **0.03s 命中缓存，行数仍是 10 行 / 1 批**（缓存不重复落库得到真实验证）；
- `direction=sell&strategy=technical` → 第二批 10 行，`Direction=sell`；
- `GET /portfolio/ai-review?days=90` → 2 个方向汇总、2 个批次、20 条明细，`hitRate20` 全为 `null`，备注「目前没有一条建议走满 20 个交易日…不是 0%」。

**前瞻收益用真实 K 线验一遍**：另造 3 条回溯样本（2026-10-30）跑完后删除——招商银行 20 日 −2.23%（buy → 未命中）、贵州茅台 +5.77%（buy → 命中）、海康威视 −0.84%（sell → 命中）；汇总 buy 命中率 0.5、sell 1.0、平均 20 日 +1.77% / −0.84%，与手算一致。

**前端**：Playwright 登录 `/stock-advisor?cli-token=…` → 点「AI 建议复盘」→ 汇总表 2 行（买入/卖出各 1 批 10 条、可测 0、三列「—」）、批次表 2 行、明细 20 行，无 JS 错误。

### 13.5 边界（写清楚，别当成 bug）

- 复盘只统计最近 500 条、最多 40 个代码的 K 线、最长 365 天；超出会在 `Notes` 里写明，不静默截断。
- 命中率只按 20 日算；5 日只给平均涨跌，不给命中率（样本一密容易被当成结论）。
- AI 建议不进账本导出/备份：恢复后历史样本仍在库里，但换机器会丢。
- 记一条造数教训：用 `sqlite3` CLI 从 bash heredoc 插中文会写坏（编码混淆），造数改用 Python 的 `sqlite3` 模块；这批乱码一度让人误以为是接口解码问题。

---

## 十四、补上买入侧：交易计划（价位 / 仓位 / 止损）

### 14.1 为什么是这一条

第十三节补完「AI 建议可回测」后，功能上最后一个明显缺口是**买入侧没有价位**：卖出侧早就算得出「减多少股、减到多少权重、跌破成本 −15% 强制复核」，买入侧只有「买哪只、多急、为什么」。这不是模型该答的问题——模型给的价位每天不一样、事后无法复算，所以整条计划用规则算，输入只有 K 线波动、总资产和费率。

### 14.2 口径（每条都能手算复核）

| 项 | 公式 | 为什么这么定 |
|---|---|---|
| 参考价 | 有实时行情用行情价，否则最后一根日 K 收盘 | 盘中用市价，收盘后回落到收盘价，不编 |
| ATR14 | TR = max(高−低, \|高−昨收\|, \|低−昨收\|)，取近 14 日均值 | 跳空也要算波幅：只看 high−low 会把「一字板后跳空」当成没波动，止损就会贴得太近 |
| 入场区间 | 现价 − 0.5×ATR ~ 现价 + 0.3×ATR | 回踩买、有限追高；区间宽度跟着波动走，波动大的票自然给更宽的窗口 |
| 止损价 | max(现价 − 2×ATR, 近 20 日最低 × 0.995)，再夹在 −4% ~ −12% | 取更靠近现价的那个：两者都表示「跌破就不是原来的走势」，先保小亏才谈拿住。夹上下限见下 |
| 目标价 | 现价 + 2 ×（现价 − 止损） | 2R 机械口径，只用来判断「值不值得为这点风险出手」，不是估值结论 |
| 预算 | min(总资产 × 10% − 该代码已持有市值, 可用现金) | 已持有的要扣掉，否则「加仓」会把单票推到上限之外 |
| 股数 | floor(预算 / 价格 / 100) × 100 | A 股买入必须整手，宁可少一手也不超预算 |
| 费用 | `StockFeeMath.BuyFee`：佣金 max(费率×金额, 最低佣金) + 过户费（港股通再加印花税） | 复用已有费率设置，5 元最低佣金摊薄这件事不能只在卖出侧体现 |
| 风险 | (现价 − 止损) × 股数，并折算占总资产 % | 回答「这一笔亏得起吗」，比「止损几个点」更有用 |

两个阈值单独说明：

- **单票上限 10%，不是沿用 40% 的减仓线**：40% 是「已经拿着能忍多少」，10% 是「新开仓敢押多少」，两个数说的不是一件事。
- **止损夹在 −4% ~ −12%**：不夹下限，ATR 小的票止损贴着现价，一个日内波动就被打掉；不夹上限，波动大的票一笔亏掉总资产的几个点，仓位纪律形同虚设。被夹时一定在 `Notes` 里写明「已兜底 / 已截断」，不静默改数。

### 14.3 实现

- **DTO**：`StockTradePlanDto`（价位 + 股数 + 费用 + 风险 + `CanBuy` + `Notes`）、`StockTradePlanResponse`（附总资产、可用现金、是否录了现金、单票上限，便于核对「为什么是这么多股」）。
- **服务**：`StockPortfolioService.GetTradePlansAsync(codes, maxPositionPct)`。刻意**不复用** `GetPortfolioAsync`：那条路要拉全量持仓行情并算规则信号，而这里只需要「总资产」和「每只代码已持有多少市值」；行情取不到就退回成本价估值并在 `Notes` 写明（股数会因此保守，不会变成 0）。
- **接口**：`GET /api/stock/trade-plan?codes=600036,600519&maxPositionPct=10`（逗号/中文逗号/分号都认，超过 10 只截断）。
- **前端**：推荐表下方「算交易计划（什么价买 / 买多少 / 跌到哪止损）」按钮，展开计划表：参考价（实时/收盘）、入场区间、止损（幅度）、2R 目标、建议股数、预算、预估占用（含费用）、止损亏损（占资产）、说明；不可执行的行整行标黄，口径说明折叠在底部。默认不自动算——每次都要多打 10 次 K 线接口。

### 14.4 验证

**单测 +18 条**（`StockTradePlanTests`），全量 **1686** 全绿。覆盖：整手向下取整、10% 预算上限、已持有市值抵扣、已达上限拒绝加仓、现金不足时按现金给、未录现金标注理论值、买不到 1 手、K 线缺失、K 线不足 25 根、止损被 −4% 兜底、止损用 20 日低点、止损被 −12% 截断、2R 目标、风险金额与占比、最低佣金、自定义上限（含 0 / 120 非法值回落）、空代码、超过 10 只截断、负现金按 0 预算。

**反向验证两次**（确认断言不是恒真）：
1. 整手改成 `Math.Ceiling`（向上取整）→ **8 条转红**；
2. 去掉 −4% 兜底（只在备注里写、不真正改 stop）→ **3 条转红**；
改回后全部恢复绿色。

**真实接口**（临时录 10 万现金，测完即删）：

| 代码 | 参考价 | ATR14 | 入场区间 | 止损 | 2R 目标 | 预算 | 股数 | 费用 | 占用 | 权重 | 止损亏损 |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 600036 招商银行 | 42.79 | 0.842（1.97%） | 42.37 ~ 43.04 | 41.08（−4.00%，被兜底） | 46.21（+7.99%） | 10,000 | 200 | 5.09 | 8,563.09 | 8.56% | 342（0.34%） |
| 600519 贵州茅台 | 1,527.13 | 35.697（2.34%） | 1,509.28 ~ 1,537.84 | 1,455.74（−4.67%） | 1,669.91（+9.35%） | 10,000 | 0 | — | — | — | — |
| 000001 平安银行 | 12.16 | 0.246（2.02%） | 12.04 ~ 12.23 | 11.67（−4.03%） | 13.14（+8.06%） | 10,000 | 800 | 5.10 | 9,733.10 | 9.73% | 392（0.39%） |

- 招行：200 股 × 42.79 = 8,558；费用 = max(5, 2.14) + 8,558×0.001% = 5.09（触发 5 元最低佣金），占用 8,563.09。300 股会超 1 万预算，所以只能 200 —— 整手取整正确。
- 茅台：1 手 152,713 元 > 预算 10,000，返回 0 股并标注「买不到 1 手」，而不是硬凑 100 股。
- `maxPositionPct=5` → 预算 5,000 → 100 股。
- **手算核对**：用真实 K 线（腾讯 proxy 源）单独算茅台 ATR14 = **35.697**，与接口返回值完全一致；20 日最低价 1,388.11 → 技术位止损 1,381.17 远低于 2×ATR 止损，所以取了后者（−4.67%），符合「取更靠近现价者」。

**前端**：Playwright 登录 `/stock-advisor?cli-token=…` → 点「算交易计划」→ 10 行计划、可执行 7/10、无 JS 错误。首版「名称」列被挤成两行（「贵州茅 / 台」），加 `text-nowrap` 后复测正常。

### 14.5 顺带修的：K 线第三源

跑 E2E 时两个 K 线源**同时**挂了：东财 `push2his` 连接被重置（curl 直接 `http=000`），`web.ifzq.gtimg.cn` 被 WAF 拦成 **501**（返回一个跳转页）。后果是交易计划全部退回「只有参考价、不能买」——功能在，但一条有用结论都出不来。

排查发现 `proxy.finance.qq.com/ifzqgtimg/appstock/app/newfqkline/get` 同一时刻返回 200，且数据结构与 `fqkline` 完全一致（`qfqday`）。于是把 `FetchKlineAsync` 改成三源依次尝试（东财 → 腾讯 → 腾讯 proxy），解析逻辑共用。**+2 条单测**：proxy 地址的 `param` 必须与主腾讯源逐字一致（否则列位置会对不上）、proxy 响应能正确解析出收盘/最高/最低。

### 14.6 边界（别当 bug）

- 它回答「按纪律能买多少」，**不回答「该不该买」**；标的优劣仍来自 AI 推荐与规则引擎。
- 预算按**组合总资产**（跨账户合并）算，不区分哪个账户里有钱：多券商分仓时，实际下单要看那个账户的现金够不够。
- **未录现金**时预算只是「单票上限」的理论值，界面会写明；别当成「买得起」。
- ATR 用日线：涨跌停、停牌复牌那几天会让止损偏宽或偏窄；`ATR = 0` 时按现价 2% 兜底并标注。
- 不含 T+1、涨跌停、停牌校验：算得出股数不代表那时能成交。
- 一次最多 10 只（每只一次外部 K 线请求）；目标位是 2R 机械口径，不是目标价预测。

## 十五、K 线缓存与并发拉取（同日第六轮）

### 15.1 为什么现在做

第十四节的交易计划一上线就撞到这个：10 只票串行拉 K 线，实测单次 **2.9 秒**；AI 复盘上限 40 个代码，冷启动也要 1.2 秒。更麻烦的是**重复**——面板收起再展开、换个参数再点一次，同一批代码全部重拉。日 K 一天只变一次，这些请求绝大多数是白打的，而打多了会被接口反制（东财重置连接、腾讯 WAF 返 501，这两件事在本轮 E2E 里都真实发生过）。

### 15.2 缓存口径：按「交易日」判新鲜，不是按「多久以前」

日 K 的「新鲜」不是时间问题：

- 收盘后（≥15:05）抓到的当日 K 线已经定稿，次日开盘前再拉也是同一份；
- 盘中抓到的，当日那根还在变，几分钟后最高/最低就换了 —— ATR 和止损位跟着漂。

所以分两档（`StockKlineCache.IsFresh`）：

| 抓取时刻 | 有效期 | 理由 |
|---|---|---|
| 盘中 / 盘前（< 15:05） | 5 分钟 | 当日 K 线仍在变动 |
| 收盘后（≥ 15:05） | 到次日 09:15 | 已定稿，隔夜不变 |

配套细节：

- **周末不算「又开盘」**：周五收盘后抓的能一直用到周一 09:15，不会因为周六零点就失效；
- 命中还要求「当初要到的天数 ≥ 这次要的」：30 日的缓存不能拿去满足 150 日的调用；
- **空结果不写缓存**：把「拉不到」存成「没有」，会让一次失败在 TTL 内持续显形为「无数据」；
- 时钟回拨（抓取时间晚于当前时间）一律当失效 —— 宁多重拉一次，也不能把「来自未来」的条目当新鲜；
- 容量 512 条，超了先清过期、再丢最早抓的。访问分布是「一批代码一起用」，LRU 区分不出冷热。

### 15.3 刻意不做：接口失败时回旧值

常见缓存会在上游失败时返回上一份数据并标 `stale`。这里**不做**，因为错的代价不对称：过期 K 线算出的止损位、前瞻收益、方向命中率都会错，而且**错得看不出来**——用户看到的是一张「正常」的表。

宁可返回空，让上层把「没行情」显形：交易计划会写「无 K 线，只有参考价」，复盘会把该样本剔除。这和账本侧「缺数据不能默认 0」是同一条底线。

### 15.4 并发：上限 6，不是越高越好

`LoadKlinesAsync` / `LoadBarsAsync` 由串行 `await` 改为 `Task.WhenAll`，共用一把信号量限流：

- 放开打会被反制：东财在高频下直接重置连接（`http=000`），腾讯 WAF 返 **501**。这是实测，不是理论风险。
- 取 6：10 个代码从「10 个来回」压到「2 轮」，实测总耗时降到原来的 1/80。
- 闸门是**实例字段**而非静态：本服务注册为单例，实例即全站共享；若将来改 Scoped 需改回静态（代码注释已写明）。
- 单只失败只记日志并返回 `null`，不影响整批；**取消例外照常上抛**，避免用户切走后还在打接口。

### 15.5 实测（本机，2026-12-09 13:40，盘中）

| 场景 | 冷（首次） | 热（缓存命中） |
|---|---|---|
| 交易计划 10 只票 | **2.937 s** | **0.034 s** |
| AI 复盘（50 条样本 / 数十个代码） | **1.209 s** | **0.023 s** |

- 冷热两次的 `price / atr / stopPrice / shares / budget` 逐字段一致，连跑三次完全相同（缓存不改变结论）；
- 10 只票全部拿到 ATR（10/10，`hasQuote=10`）：并发没有让任何一只被限流掉；
- 单测 **+14**，全量 **1700/1700** 全绿；
- **反向验证三次**：闸门容量改 1 → 并发测试红（峰值 1）；`IsFresh` 去掉「又开盘了」判定 → 2 条红；去掉天数检查 → 1 条红。改回后全绿。

### 15.6 边界

- 缓存是**进程内**的：重启即空；多实例部署各存各的（不共享，但也不会读到别人的旧数据）。
- **法定节假日**仍按「开过盘」处理：节后第一次请求会重拉。方向安全——多拉一次只是慢，少拉一次就是拿旧数据算新价位。
- 只覆盖日 K。**实时行情**是另一个 30 秒缓存（`QuoteCacheTtl`），两者口径不同，别混。
- 不做预取与后台刷新：只在有人请求时拉，空转不占带宽。

## 十六、前端拆分与可用性（同日第七轮，只做了第 11 条的一部分）

### 16.1 做到哪一步（先说没做什么）

待办第 11 条原方案是把 14 个折叠面板**全部**拆成子组件，并把面板顺序整体重排。这一轮**没有全做**，理由是风险与收益不成比例：

- 拆 `@code` 里那 1000 多行状态成本极高：每个面板的加载、刷新、错误文案、与持仓表的联动都挂在父组件上，一次性全拆会让「刷新一次页面」这种基础路径失去可回归的验证手段；
- 真正影响使用的是三件事——**看得到（窄屏不挤）、复制得走（导出）、空账本时有话说**，它们不需要全拆也能做。

所以这轮的实际范围：

| 项 | 做了什么 |
|---|---|
| 组件拆分 | 抽 3 个耦合最低的独立面板：规则复盘、AI 建议复盘、数据体检（各带自己的加载/错误/空态） |
| 共用口径 | `StockUiText`：动作名、可空百分比、命中率、条件文本、表格转义 |
| 导出 | `StockCopyButton`：持仓表、规则复盘、AI 复盘（汇总 / 批次） |
| 加载态 | `StockSkeleton`：骨架屏替代「加载中…」 |
| 入口分组 | 13 个入口按「资金 / 复盘 / 诊断」分组，与统计数字分行 |
| 窄屏 | 卡片头按钮不再竖排；分组名在窄屏独占一行；5 张宽表加 `table-responsive` |
| 空态 | 空账本时说明「录完持仓后会看到什么」，而不是只写「还没有持仓」 |

结果：`StockAdvisor.razor` **3355 → 3056 行**，抽出的组件共 665 行。**剩余 11 个面板仍未拆**（含持仓表、导入、备份、回放、调参）。

### 16.2 为什么拆的是这三个

判据是「依赖父组件状态的多少」：

- 规则复盘 / AI 复盘 / 体检都是**点开才拉、拉完只读**，不参与持仓编辑，不触发账本写入；
- 它们各自只有一组 `DTO + Loading + Error`，拆走后父组件只剩一个 `bool` 开关；
- 顺带修掉一个既存缺陷：这三个面板原先和另外 10 个面板**共用一个 `_panelError`**，任何一个失败都会让别的面板显示同一句错误。现在各报各的。

### 16.3 拆分后如何保证「行为不变」

子组件用 `Visible` 参数由父组件控制显隐，`OnParametersSetAsync` 里判断「从隐藏变可见」才请求一次，可见期间父组件重渲染不重复拉。这与拆分前的行为逐条对齐：

- 打开 → 请求；关掉再打开 → 重新请求（原实现同样每次都拉）；
- 首次进入页面不请求（原实现也是点开才拉，避免页面初始化就打几十个接口）。

## 16.4 过程中撞到的三个坑

1. **Razor 把 CSS 的 `@media` 当 C# 表达式**：`<style>` 块里必须写 `@@media`，否则报 `当前上下文中不存在名称"media"`。已在代码里留注释。
2. **窄屏下卡片头按钮被压成竖排**：`粘贴导入` 变成「粘 / 贴 / 导 / 入」四行一个字。原因是标题与按钮组争宽、按钮可收缩。修法是头部 `flex-wrap` + 按钮组 `flex-shrink-0` + `text-nowrap`。
3. **两个「复制表格」按钮分不清**：AI 面板里有汇总和批次两张表，同名按钮用户不知道点哪个。加了 `Text` 参数，改成「复制汇总 / 复制批次」。

## 16.5 导出的格式选择

复制出去的是**制表符分隔**而不是逗号 CSV。原因：粘进 Excel / Numbers 时制表符直接分列，而逗号 CSV 在中文环境下常要走一次「导入向导」（分隔符、编码）。文件名参数只用于 tooltip 说明，不落盘。

单元格转义按 CSV 规则（含制表符/换行/引号时包双引号），空样本写「—」而不是空串——粘到 Excel 里空串会变成 0 或空白，看不出「这里本来就没有数」。

剪贴板失败（非 localhost 的 http 环境、权限被拒）会把按钮文案变成「复制失败」，**不静默失败**：静默的话用户以为复制成功，粘出来是空的。

## 16.6 验证

- `dotnet build`：0 错误；全量单测 **1700/1700**（前端改动不影响单测，跑一遍是确认没连带编译问题）。
- 浏览器点测（Playwright，1440px + 390px 两档）：
  - 三个分组标签可见，入口按组换行；
  - AI 复盘面板 2 个复制按钮 → 点击后变「已复制」，读剪贴板得到 3 行制表符文本，表头与数值正确、空样本为「—」；
  - 规则复盘在空账本下显示空态文案（不是空白，也不是报错）；
  - 390px 下 `document.scrollWidth == clientWidth == 390`，**无横向溢出**；
  - 无 console error / pageerror。
- 截图逐张核对：桌面两行布局、AI 面板三张表对齐、窄屏分组名独占一行。

## 16.7 仍然没做

- 剩余 11 个面板的拆分（持仓表、新增/编辑、粘贴导入、成交导入、卖出、分红、送转、出入金、现金、净值、备份、回放、调参、费率）；
- 面板顺序的「先结论、后诊断」重排（现在只做了分组，顺序基本保持原样）；
- 复制只覆盖 4 处表格，净值/业绩/调参/回放等表还没加。

---

## 十七、大账本的查询与导出（同日第八轮，待办第 12 条）

### 17.1 先纠正一处事实

待办第 12 条写的是「`GET /portfolio/trades` 一次返回全部流水」。读代码后发现**不准确**：它一直有 `Take(200)`，真正没有上限的是另外两处——

- `GetExportAsync`：七张表各 `ToListAsync()` 全量读进内存；
- 备份服务 `JsonSerializer.Serialize(ledger)` 再拼出一份**完整 JSON 字符串**才落盘。1000 条流水时文件 200KB，十万条时这份字符串就是几 MB 的额外分配。

所以这一轮的重点从「加个分页」挪到了「分页 + 导出不再双份内存」。

### 17.2 流水分页（`GET /portfolio/trades`）

参数收进 `StockTradeQuery`：`code / account / from / to / page / pageSize`，返回 `StockTradePageDto`。

三个决定值得记：

1. **汇总按「过滤后的全量」算，不是本页**。`buyAmount / sellAmount / fee / realizedPnl` 用一次 `GroupBy(_ => 1)` 聚合出总数与四个和，与分页查询共用同一个 `IQueryable`。若按本页算，翻到第 3 页手续费就变了个数，用户只会得出「账错了」的结论。测试 `Summary_CoversWholeFilteredSet_NotJustCurrentPage` 专门钉这条：250 笔、看第 2 页，汇总仍是全量 250,000。
2. **`to` 是闭区间**。实现用 `TradeDate < to.AddDays(1)` 而不是 `<= to`——后者会把 `to` 当天 09:30 的成交漏掉，而漏一条成交在 100 行里几乎看不出来。
3. **非法入参归一化而不是报 400**。`page<1` 归 1、`pageSize` 钳到 1..500、`from>to` 自动对调；纠正了什么写进 `Hint` 字段回显，避免用户以为查的是原始条件。翻页翻过头（`offset >= total`）返回空页但**保留 total**，否则前端会把「翻过头」渲染成「这个条件没有流水」。

`Side` 有四种取值（buy / sell / dividend / adjust）。汇总只把 `buy`、`sell` 计入成交额；`adjust`（送转调整，价格 0）不参与金额但计入总笔数；`dividend` 的金额在 `realizedPnl` 里。

### 17.3 增量导出与它的护栏

`GET /portfolio/export?since=<UTC>` 只带 `CreatedAt >= since` 的记录，响应里多两个字段：`mode`（full / incremental）与 `since`。

- **只过滤「流水型」表**（trades / capitalFlows / snapshots / snapshotHoldings / ruleSignals）；holdings 与 cashes 是「当前状态」，增量时仍取全量，否则恢复出来是一个残缺账本。
- **对账仍吃全量流水**。`BuildReconciliation(holdingRows, tradeRows)` 里的 `tradeRows` 没有过滤——用增量窗口去对账，会把所有老持仓判成「缺买入流水」，导出的自体检结论就成了噪音。测试 `IncrementalExport_ReconciliationStillSeesOldTrades` 钉这条。
- **增量档禁止 replace 恢复**。增量档只有一个窗口内的记录，`replace` 会先清空七表再灌——等于把这个时点之前的历史删干净。这不是用户能自己发现并修正的错误，所以直接在 `RestoreCoreAsync` 里拒绝，返回「只能用 merge，或用当时的全量备份」。`Mode` 缺省是 `replace`，所以「不填模式直接点恢复」这条最可能踩的路也被拦住。

不带 `since` 时行为与原来完全一致，`mode=full`，`since=null`。老备份文件里没有 `mode` 字段，反序列化得默认值 `full`，照旧可恢复。

### 17.4 导出改成流式

`WriteExportAsync(Stream)` 内部仍是先 `GetExportAsync()` 取完数据（失败还能回 500），再 `JsonSerializer.SerializeAsync` 直写目标流。备份服务也从「序列化成 string 再 `WriteAllTextAsync`」改成直接写 `FileStream`，省掉一份与文件等大的字符串。

顺带踩到一个**格式口径**的坑：`JsonSerializer` 默认是 PascalCase，而 MVC 的 `Ok(dto)` 输出 camelCase。改成手写流之后，同一个 DTO 在两个通道上长出两种字段名。最后的约定是：

- **HTTP 响应用 camelCase**（`LedgerApiJson`，`JsonSerializerDefaults.Web`），与页面其它接口一致；
- **备份文件保持 PascalCase**（`LedgerFileJson`）。

后者不是「懒得改」：备份文件是给人和外部脚本读的，用最朴素的 `JsonSerializer.Deserialize`（**大小写敏感**）读 PascalCase 能直接读出来，读 camelCase 会静默得到一堆空集合——静默失败比报错难查得多。这个选择被 `StockLedgerBackupServiceTests.Create_WithData_WritesJson_WithCounts` 意外钉住了：改成 camelCase 后它立刻红（`Holdings[0]` 索引越界），正好当了护栏。

### 17.5 补上「流水只进不出」

分页做好之后发现一个产品缺口：前端**根本没有流水列表**。导入接口有、对账在用，但用户在界面上看不到自己记了哪些成交——账对不上时只能翻数据库。

新增 `Components/Stock/StockTradeListPanel.razor`（独立组件，页面只加一行引用 + 一个入口按钮，仍属「运维」组，与「流水对账」相邻）：账户/代码/日期三组筛选 + 查询/重置 + 汇总行 + 表格 + 翻页 + 每页条数 + 复制为制表符文本。

列头沿用持仓表会出错，所以单独给了三个键：`成交价`（不是「现价」）、`已实现`（不是「浮动盈亏」）、`成交额`。流水里的 `RealizedPnl` 是已实现盈亏，标成「浮动盈亏」是实打实的误导。

**账户下拉用 dropdown 而不是 chip**：项目全局的 `enhanced-select.js` 会把 ≤6 个选项的 `.form-select` 渲染成水平 chip 按钮组。账户名长度不定，chip 平铺会把代码/日期/按钮挤到下一行；`StockAdvisor.razor` 里已有 `data-enhanced-mode="dropdown"` 的先例，这里沿用。另外 `.enhanced-select-wrapper` 是 `width:100%`，宽度必须设在**包裹层**上（select 自己已被脚本 `display:none`）。

### 17.6 顺手修掉一个全局缺陷

点「重置」后数据回到全量（1000 笔），但账户下拉仍显示「华泰」——**数据对、显示错**。用户看到的是「重置没生效」。

根因在 `enhanced-select.js`：Blazor 用 property 改值（`select.value = ""`），既不派发 `change`，也不改 `value` attribute。脚本原来靠 `change` + `MutationObserver(attributes:['value'])` 两种方式感知变化，两条都收不到。

修法是给每个被增强的 select 包一层 `value` setter（`hookValueChange`），程序化赋值后触发一次显示刷新。chip 模式同样受益（程序化改值后 chip 高亮不更新的问题一并解决）。

这不是流水面板的局部问题——所有用了增强下拉的页面，在「重置 / 表单回填 / 联动清空」时都会出现同类错位，只是要盯着界面才看得出来。

### 17.7 实测

压测数据用脚本直接写库造了 1000 条（3 个账户 × 5 只票 × 200 天，之后按 `Note` 前缀精确删除）：

| 场景 | 耗时 | 说明 |
|---|---|---|
| 第 1 页（50 条） | 23ms | 含四维过滤 + 汇总聚合 |
| 第 20 页 | 11ms | 翻到末页 |
| 第 999 页（越界） | 7ms | 返回空页，total 仍 1000 |
| 账户筛选 | 23ms | 334 笔 |
| 11 月区间 | 17ms | 150 笔 |

导出（1000 条流水）：全量 200KB / 79ms；`since` 之后 0 条时 1.6KB / 21ms。加汇总后单页响应体仍在 9KB 量级。

### 17.8 验证

- 新增 `StockTradePaginationTests` 18 个用例：分页边界（空账本 / 末页余数 / 超末页 / page=0 / pageSize=0 / pageSize 超限）、排序（日期倒序 + 同日 Id 倒序）、过滤（账户+代码组合 / 闭区间 / 区间反了）、汇总口径（跨页恒定 / adjust 不计入金额）、增量导出（只带窗口内记录 / 对账仍用全量）、恢复护栏（replace 拒绝 / 缺省模式拒绝 / merge 放行）。
- **反向验证**（确认这些断言不是摆设）：
  - `to.AddDays(1)` 改成 `<= to` → 3 红（闭区间、区间对调，外加一条连带）；
  - 买入额去掉 `Side == "buy"` 判断 → 1 红（adjust 被算进成交额）；
  - 删掉增量档护栏 → 2 红（replace 与缺省模式都漏过）。
- 全量单测 **1718/1718**。
- 接口实测：`?account=招行` 用未编码中文会 400（Kestrel 拒绝非法请求目标），改用 `--data-urlencode` 后正常——是验证脚本的问题，不是接口的。
- E2E（`tests/e2e/tests/family-mode/stock-trades.spec.ts`，新写且**不依赖数据量**）：有 1000 条时验证 100 行/页、翻页换行、筛选后总数变化、重置后回到原值且下拉显示同步；数据清空后同一条用例走空态分支照样通过。390px 下 `scrollWidth - clientWidth == 0`，分页控件可点击。
- `enhanced-select.js` 是全局脚本，改完把 `family-mode` 整套 e2e 跑了一遍：16 通过，3 个失败均在 `server-manage.spec.ts`（`/devices` 已 404，属既有失败，与本次无关）。

### 17.9 仍然没做

- `/portfolio/*` 其它列表（出入金、快照、规则信号）仍是全量，部分还有 200 条硬上限，尚未分页；
- 导出的 **DTO 构建**仍是全量 `ToList`，流式只省掉了「序列化出来的字符串」；要做到「边查边写」得把七张表改成 `IAsyncEnumerable` 并手写 JSON writer，收益在十万级记录时才明显；
- 增量档没有 UI 入口（当前只能拼 URL），因为手工备份的价值主要在「整本带走」；
- `bh start` 在 `bh build` 刚结束时偶发失败一次（apphost 报 framework 版本不匹配），再执行一次即恢复——与本文改动无关，已记入待办观察。

---

## 十八、运维与可观测（同日第九轮，待办第 13 条）

### 18.1 先纠正一处事实

待办第 13 条写「`/api/stock/portfolio/*` 统一加耗时埋点」。读代码发现**已经有一半**：`ServiceMetricsMiddleware` 对全站每个请求都计时，写进 `http.request.duration_ms`。它的问题不是没有，而是**没有维度**——只有「耗时 + 是否错误」，没有路径/端点标签。于是「今天复盘页加载慢」这件事在指标里和「登录慢」是同一串数字，查不出结论。

所以这一轮不是「加埋点」，而是「加维度」：端点、数据源、成败各成一条可聚合的序列。

### 18.2 `Baihua.Stock` 这套指标

新增 `StockMetricsService`（Meter 名 `Baihua.Stock`，与既有 `Baihua.AI` / `baihua.family` 并列，已登记进 `Program.cs` 的 `meterNames`）：

| 指标 | 类型 | 标签 | 用来回答 |
|---|---|---|---|
| `stock.api.duration_ms` | Histogram | `endpoint` `outcome` | 哪个端点慢 |
| `stock.api.requests` | Counter | `endpoint` `outcome` | 各端点错误率 |
| `stock.quote.duration_ms` | Histogram | `source` `outcome` | 东财/腾讯谁慢 |
| `stock.quote.requests` | Counter | `source` `outcome` | **行情源失败率** |
| `stock.quote.records` | Counter | `source` | 一次拿到多少条行情 |
| `stock.kline.duration_ms` | Histogram | `source` `outcome` | 三个 K 线源各自状态 |
| `stock.kline.attempts` | Counter | `source` `outcome` | 一次拉 K 线重试了几次 |
| `stock.kline.records` | Counter | `source` | 返回多少根 |
| `stock.cache.requests` | Counter | `kind` `result` | 进程内缓存命中率 |

两个刻意的设计：

1. **失败/成功是标签，不是两个指标名。** 拆成 `stock.quote.success` / `stock.quote.failure` 之后，算比率还得在两个名字间对齐时间窗；同一指标按 `outcome` 分组是一条查询就能出的事。
2. **`records` 单独记条数，而不是塞进 Histogram 的 value。** 「请求成功但只回来 3 条」和「一条没回来」在业务上完全不同（前者可能是部分停牌/代码写错，后者是源挂了），只有条数能区分。`count == 0` 时不记，否则「0 条」会被平均进正常批次，反而看不出来。

打点位置在 `StockAdvisorService` 的一级取数层：`FetchQuotesCoreAsync` 里分别给东财、腾讯计时（**只在真正打到外部接口时计**，缓存命中走 `stock.cache` 那条），`FetchKlineAsync` 的三源尝试逐个计。

### 18.3 慢请求告警放在 `finally` 里

`StockTimingFilter`（`IAsyncActionFilter`，只挂在 `StockPortfolioController`）超过阈值写一条 warn：

```
[17:24:22 WRN] 股票接口慢请求：StockPortfolio.ListBackups 2ms（status=200）
```

三个细节：

- **指标记录放在 `finally`。** 成功路径 `return` 也要计，否则只有失败进指标，成功率会算成 0——这和 K 线打点是同一个坑。
- **错误判定不只看状态码。** 本项目多数端点自己 `try/catch` 后返回 500，此时 `Response.StatusCode` 是 500，能捕获；但「异常已被上游处理、状态仍是 200」的情况只有 `ActionExecutedContext.Exception` 看得出来，两者取或。
- **阈值可配（`Stock:SlowRequestMs`，默认 2000）。** 不只是为了运维调参：测试要验证「超阈值会告警」，若不开放配置，单测就得真等两秒。

端点名用 `Controller.Action`（如 `StockPortfolio.GetTradePlans`）而不是原始路径——路径里带查询参数会变成高基数标签，直接把指标存储打爆。

### 18.4 备份与库是否同盘

`GET /portfolio/backups` 新增 `layout`：

```json
{ "databasePath": "C:\\Users\\lumin\\.baihua\\db\\baihua.db",
  "backupDirectory": "C:\\Users\\lumin\\.baihua\\backups",
  "sameVolume": "same",
  "hint": "备份与数据库在同一块盘：盘坏了两者一起丢，建议把 Stock:BackupDirectory 指到另一块盘或 NAS。" }
```

`sameVolume` 取 `same` / `different` / `unknown`。**`unknown` 是必要的一档，不是偷懒**：Linux 上所有挂载点在路径上都表现为 `/`，只比较 `Path.GetPathRoot` 分不出来，要分辨得 `stat` 设备号。这种场景下给出 `same` 是错的（可能吓人），给 `different` 更糟（让人以为安全）——只能说不知道。判定逻辑抽成 `ClassifyVolume(dbRoot, backupRoot)` 的纯函数，专门为了能脱离文件系统测三态。

前端在备份目录行下面加一行提示，`same` 时用警示色。这件事必须让用户看见：备份防的是误删和误操作，防不了盘坏，而多数人默认「有备份就安全」。

### 18.5 `bh build` 会顶掉发布目录里的配置

待办写「本仓踩过」，机制值得记清楚：`dotnet publish` 对 `appsettings.json` 是内容文件 + `PreserveNewest`，比的是 **mtime**。`git pull` 或重新 checkout 都会把源文件的 mtime 刷新成「现在」，于是下一次 `bh build` 就会用模板覆盖用户改过的端口、密钥、备份目录——而且是静默的。

改法（`tools/bh/win/native/bh.ps1`）：publish **前**把目标 `appsettings.json` 的 SHA256 存下来，publish **后**比对；不一致就把新版本另存为 `appsettings.json.new`、把原文件写回，并打一条 warning。

为什么不是「直接 `--keep-config` 跳过复制」：那样 `git pull` 带来的**新增**配置项（如本轮之前的 `Stock:BackupDirectory`）就永远进不了发布目录。现在的做法是「保住用户的、留下模板的、让他自己合并」，代价是用户得看一眼 warning。

实测（`bh.ps1` 含中文，改完确认 UTF-8 BOM 仍在）：往发布目录的配置里塞一个 `BuildConfigProbe: keep-me`，`touch` 源文件让 mtime 变新，再跑 `bh build`——warning 如期出现，probe 仍在，`.new` 已生成。

### 18.6 验证

- 新增 `StockObservabilityTests` 17 个用例：六条指标的标签与数值、`count == 0` 不记 rows、慢/快请求的告警取舍、未处理异常记为 error、`ClassifyVolume` 七种组合（含 Windows 大小写、UNC、Linux 双 `/`、空根）。
- **反向验证三次**（每次都确认变红后再还原）：
  - 去掉 `count > 0` 守卫 → `RecordQuote_AllSourcesFailed_RecordsFailureWithoutRows` 红；
  - 去掉 Linux 双 `/` 特判 → `ClassifyVolume` 的 `("/","/") → unknown` 红（返回了 `same`，正是「给假结论」）；
  - 去掉 `executed.Exception` 判定 → `UnhandledException_MarksOutcomeError` 红。
- 全量单测 **1735/1735**。
- 真实服务：`/portfolio/backups` 返回 `sameVolume=same` 且 hint 正确；把 `Stock:SlowRequestMs` 临时设为 1 后重启，日志出现 `股票接口慢请求：StockPortfolio.ListBackups 2ms（status=200）`，随后恢复配置。
- 前端：Playwright 打开备份面板，提示行可见、警示色、无截断（截图核对）。

### 18.7 没做到的

- **OTel 导出未端到端验证**：本机 OpenObserve（:5082）没运行（`http=000`），指标只在进程内聚合。`Baihua.Stock` 已登记进 `meterNames`，走的是与 `Baihua.AI` 完全相同的导出路径，但「在 OpenObserve 里能看到 `stock.api.duration_ms`」这句话现在还不能说。
- `ServiceMetricsMiddleware` 仍然不带路径标签。给它加 `http.route` 是通用改进（不止股票），但会影响既有看板与指标基数的算法，没在本轮顺手改。
- 慢请求只写日志，没有告警通道（邮件/IM）。日志能被日志采集捞到，对单机部署够用。

---

## 十九、把 OpenObserve 也交给 wslc，并补上导出链路的端到端验证（同日第十轮）

### 19.1 为什么是 wslc 容器，而不是「装个 exe」

第十八节留的缺口是「本机 :5082 没开，导出链路没验过」。补它的第一条岔路就是形态选择：Windows 上装个 OpenObserve 的 exe / 注册成服务，还是容器。

答案由仓库的既有约束直接决定，不需要重新论证：

- `AGENTS.md` 写明 Windows 侧**只有 native 一种运行形态**（dotnet 进程 + SQLite），**不引入 Docker Desktop**；
- 但 WSL3 自带的 `wslc.exe` 是允许的运行时——`ovms-gpu`（:8000）与 `bh-open-webui`（:8080）已经这么跑了两年；
- OpenObserve 是纯服务端组件，没有「必须在本机进程里」的理由。

所以它和 open-webui 完全同构：镜像 + 数据卷 + 回环端口映射 + `--restart always`，由 `bh openobserve` 管。好处是三件事一起拿到：不新增安装形态、不污染 PATH、数据在卷里（删容器不掉历史）。

### 19.2 容器参数里几个不是随手写的

| 参数 | 值 | 为什么 |
|---|---|---|
| 端口 | `127.0.0.1:5082:5080` | `appsettings.json` 的 `OpenObserve:WebUrl` 早就是 `http://localhost:5082`，容器内默认监听 5080——映射完**配置一行都不用改**。只绑回环：指标里带端点名与错误信息，不该出现在局域网 |
| 数据卷 | `bh-openobserve-data:/data` | `ZO_DATA_DIR=/data`。卷在则历史指标在，`stop` 只删容器 |
| 重启策略 | `always` | 与 open-webui 一致：WSL 起来就跟着活，不依赖 `bh start` |
| `ZO_TELEMETRY` | `false` | 不自报遥测 |
| `TZ` | `Asia/Shanghai` | **只影响容器内系统时区**。OpenObserve 自己的日志行仍是 UTC（实测 `bh openobserve logs` 输出 `+00:00`），UI 按浏览器时区渲染——别指望这行能把日志时间掰正 |

`bh openobserve` 子命令与 `bh open-webui` 逐字对齐：`install / start / stop / restart / status / logs [n] / open`，另加 `bh start|stop openobserve` 走同一套 `SpecialServices` 分派。

### 19.3 口令：两个坑，都表现为「导出不成功」而不是「起不来」

**坑一：强度。** OpenObserve v1.2.0 要求 root 口令 8–128 位且**同时含小写、大写、数字、特殊字符**。不满足时容器不是打印错误退出，而是：

```
thread '<unnamed>' (22) panicked at src/jobs/src/job/mod.rs:513:13:
ZO_ROOT_USER_PASSWORD is too weak: Password must be 8-128 characters and contain at least one
lowercase letter, one uppercase letter, one digit, and one special character.
Error: backend job init failed: channel closed
```

`--restart always` 让它**反复重启**，而 OTLP 侧只表现为「导出没成功」，很容易误判成网络/端口问题。仓库里那份 `%BAIHUA_HOME%\openobserve-password.txt` 是 2026-08 生成的 24 位「大小写+数字、无特殊字符」——正好不合格。现在 `bh` 读到不合格的口令会**自动重写**并打 warning。

生成字符集也收紧过：只取 `@ # $ * + - _ ? ~` 这几个特殊字符，避开 `%`（cmd 的 `set "K=V"` 会二次展开）、`& | < > ^ ( )`（截断命令）、`"`（破引号）、`!`（延迟展开吞掉）；且只含 ASCII——`Start-One` 把变量写进 cmd 文件，PS 5.1 对无 BOM 文件按 ANSI 解码，一旦非 ASCII 就会「生成时一个口令、注入时另一个」。

**坑二：两边必须是同一份口令。** `bh start` 启动 `bh-server` 时从同一个文件读出注入 `OpenObserve__Password`；容器首启用同一个值建 root。**只要分叉过一次**（比如换了文件里的口令但卷里的 root 没变），就是「服务用 A 推、容器认 B」→ 全部 401，而界面和日志里都看不出是口令问题。所以这里刻意复用同一文件，并在代码里写明 `ZO_ROOT_USER_*` 只对**空库首启**生效：改了文件不会改已初始化库里的口令，要换得进 UI 改或删卷重来。

### 19.4 端到端验证（这一节就是第十八节缺的那句话）

服务重启 → 打 4 个账本接口 → 等一个导出周期（OTLP 指标默认 60s）→ 查 OpenObserve：

| 检查 | 结果 |
|---|---|
| 容器健康 | `GET /healthz` → **200** |
| 认证 | Basic auth 通过，`GET /api/default/streams` 返回 34 个流 |
| 日志导出 | server 日志 `POST /api/default/v1/logs` → **200**，`default` 流有记录 |
| 指标导出 | `stock_api_requests`、`stock_api_duration_ms{,_bucket,_count,_max,_min,_sum}` 全部落表 |
| **维度正确** | 4 个接口 → 恰好 **4 条**序列：`endpoint=StockPortfolio.{GetAccounts,GetTrades,ListBackups,GetFees}`，`outcome=ok`，`service_name=Baihua.Server`，`instrumentation_library_name=Baihua.Stock` |
| 平均耗时 | GetTrades 136.42ms、GetAccounts 119.63ms（含首调 EF 预热）、GetFees 6.39ms、ListBackups 3.92ms |
| 反向验证 | 停容器 → `bh doctor` 变 `[WARN] 观测栈 openobserve … OTLP 导出静默失败`，`bh openobserve status` 报「容器未创建」；重启后 **34 个流仍在**（卷保留生效） |

查指标走的是 Prometheus 兼容端点 `/api/{org}/prometheus/api/v1/query`。

这里顺带记一条踩坑记录：`_search` 接口对 metrics 类型的流一律返回 `Search stream not found`（加 `?type=metrics` 也一样），PromQL 路径 `/api/{org}/promql/query` 返回 404 `Organization not found`——只有 `/prometheus/api/v1/query` 能查。想用 SQL 查指标表会白费时间。

### 19.5 顺带修掉：`bh stop <单个服务>` 一直是假成功

这次要「重启 server 让新口令生效」，才发现 `bh restart server` 报「端口 15s 未释放 → 已在运行，跳过」，而 `bh stop server` 打印 `[stop] done: server` 却什么都没停。

根因不在 stop，在参数解析：`$Services` 的元素是 **hashtable**，`Resolve-ServiceList` 的 `return @(...)` 在**只匹配到一个服务**时被 PowerShell 展开成单个 hashtable。于是调用方拿到的是 hashtable 本身：

- `$targets.Count` → hashtable 的**键数 4**（不是 1）；
- `$targets[$i]` → 用整数索引 hashtable，取到 `$null`；
- `Stop-One $null` → `Get-PidFile $null` 拼出 `...\pids\.pid` → `Test-Path` false → 静默什么都不做；
- 但 `$targets.Name` 对单个 hashtable 又能返回 `server`，于是**照样打印「done: server」**。

传两个服务时 `@(...)` 是 object[]，索引正常，所以只有单服务路径中招——这也是它藏了这么久的原因。诊断时加的临时输出正好打了 4 次 `Stop-One name=[]`，和 hashtable 的 4 个键一模一样。

改法：三条 `return` 全部用一元逗号 `return ,@(...)`，让函数**恒定返回数组**；同时把 `Invoke-Build` 里的 `@(Resolve-ServiceList …)` 去掉包裹（外面再套 `@()` 会变成「1 个元素、该元素是数组」的嵌套结构）。

反向验证：修复前 `stop server` 后 `port8788=True`、pid 文件仍在；修复后 `port8788=False`、pid 文件删除、`webui` 仍 `True`；`bh restart webui` 只重启 webui。

### 19.6 没做的

- **没有预置仪表板与告警**。现在是一个空库 + 原始指标，看板要自己搭。`docker/ImportDashboards` 那套是给 compose 形态用的，与 wslc 不是一条路。
- `bh start` 不自动拉起 openobserve（与 open-webui 一致，属可选组件），靠 `--restart always` 与 WSL 一起活。
- `stock.quote.*` / `stock.kline.*` 还没在真实行情下验收：本轮打的全是账本类接口，没触发外部行情源。
- `stop` 会 `remove` 容器（与 open-webui 一致，卷保留）。改口令要「删卷重来」时没有任何守卫，只能靠文档提醒。

---

## 二十、`bh` 启停健壮性：不再谎报成功、不再越权杀进程

第十九节收尾时留了一个未修的问题：验证 `bh stop webui` 后立刻 `bh start`，撞上端口尚未释放的窗口，`start` 跳过启动，服务实际已死、pid 文件写成空值，而命令照样报成功。这一轮把它连同几个同源缺陷一起处理。

### 20.1 复现先纠正了预期

先连续做 6 次 `stop webui` → `start webui`，**六次全部正常**，pid 文件每次都有值。说明这不是必现 bug，而是 `stop` 后 1~2 秒的窄窗口。于是改为从代码路径找确定性缺陷，而不是继续撞运气。

读代码发现三条**与时序无关也成立**的错误：

| 缺陷 | 旧行为 | 后果 |
|---|---|---|
| `Start-One` 端口分支 `else { Write-Warning "already in use, skip"; return $true }` | 外来进程占端口也返回成功 | `bh start` 打印 `ready on 5177`，服务一个没起 |
| `Wait-StartedService` 只看 `Test-PortOpen` | 端口开着就算就绪 | 同一场景，`status` 却写 `PORT-OPEN (foreign:…)`，同一个工具给出两种结论 |
| `Update-RealPid` 写 `Set-Content -Value $conn.OwningProcess` | `$conn` 为空写出**空文件** | `status` 判「外部启动」，`stop` 按 pid 找不到人 → 报 `done` 却没停 |

另有一条时序缺陷：单服务 `stop` 分支杀完进程立刻打印 `done`，**没有等端口释放**（全服务 `Stop-Services` 和 `restart` 都等了 15 秒，唯独单服务漏了）。

### 20.2 改法

1. 新增 `Get-PortOwnerInfo`：把端口占用者分成 `closed / ours / dotnetrun / foreign`。**枚举全部监听者**并优先认 `bh-*`——测试时发现 Windows 允许 `0.0.0.0` 与 `127.0.0.1` 同时绑 5177（`bh-webui` + 外来 node 共存），旧 `Get-PortOwnerProcess` 的 `Select -First 1` 取到谁是不确定的。
2. `Start-One`：
   - pid 文件记录的 pid == 占用者 → 幂等跳过；
   - 占用者是本服务但 pid 未登记 → **先等 5 秒**看它是否自行退出（覆盖 stop 后的退出窗口）；仍在则写回真实 pid 并跳过，**不杀**。杀掉会误伤用户从 VS / 另一个终端起的健康实例，注释里本来也明确禁止这一点；
   - 外来进程 → 报警并 `return $false`，不再谎报。
3. `Wait-StartedService` 用 `Get-PortOwnerInfo` 复核，`foreign` 一律报「服务并未就绪」。`Update-RealPid` 只在 `ours / dotnetrun` 时写文件，且用 `WriteAllText` 避免空文件。
4. `Stop-One` 自己 `Wait-PortClosed 15` 并返回真假；**外来进程不杀**（越权），只报「未完全停止」。pid 文件解析改 `[int]::TryParse`，空文件/垃圾内容不会再在 `EAP=Stop` 下抛异常把 stop 半路打断。
5. 单服务 `stop` 分支按返回值打印 `done` 或告警；`restart` 分支复用 `Wait-StartedService`，未停下的服务明确跳过启动，不再硬起。

### 20.3 验证矩阵

| 场景 | 结果 |
|---|---|
| `stop webui` → `start webui` × 3 | 均 `ready on 5177`，pid 文件非空；`stop` 后端口已释放 |
| 删掉 pid 文件但服务在跑 → `start webui` | 打印「外部启动，pid 未登记，跳过启动」，pid 文件补回正确值，**进程未被杀** |
| 外来 `node` 独占 5177 → `start webui` | 两行告警「未启动」「服务并未就绪」，**无 `ready`**、无 pid 文件；`status` = `PORT-OPEN (foreign:node)` |
| 外来 `node` 独占 5177 → `stop webui` | 「bh 不会杀它」+「15s 内未释放」+「未完全停止」，node 仍存活 |
| `restart webui` / `stop`（全部）/ `start`（全部） | 全部成功；`webui HTTP 200`、`/portfolio/fees 200` |

断言用 `*>&1` 合并全部输出流后做文本匹配——`2>&1` 不包含 PowerShell 的 warning 流，最初两次「告警没打印」是**验证脚本的假阴性**，不是代码问题（这条弯路也值得记）。

### 20.4 没做的

- 没有给 `bh.ps1` 加自动化回归测试：仓库里没有 Pester/单测框架接 PowerShell 脚本，本轮仍靠实机跑命令验证，矩阵写在本节。`windows native` 与 `linux/mac native` 是两套脚本，本次只改了 `tools/bh/win/native/bh.ps1`。
- `bh launch-v3` 启动器进程在多次启停后会残留（本次观察到 4 个），不占端口、不影响功能，未在本轮处理。

---

## 二十一、大账本收尾：出入金分页、采样截断显形、API 参考表

上一轮（第二十节）结束时挂着两个候选：「其余 `/portfolio/*` 分页」与第 14 条「API 参考」。这两件都要核对全部端点，本轮一起做掉。

### 21.1 先纠正事实：真正会丢数据的不是「全量」，是 `Take(200)`

第八轮把 `trades` 改成分页后，遗留写的是「其余列表仍全量未分页」。逐个核对 `StockPortfolioService` 后，实况更细：

| 端点 | 旧行为 | 是否真的会丢 |
|---|---|---|
| `GET /portfolio/capital` | 倒序 `Take(200)` | **会**：第 201 条起的出入金静默消失，而累计净入金就是本金，真实收益全靠它 |
| `GET /portfolio/snapshots` | `days` 已 `Clamp(1, 3650)` | 不会，早有上界 |
| `rule-review` / `ai-review` / `rule-tuning` | `Take(500/500/1000+3000)` | **会静默截断**，且用户以为看到了全量复盘 |
| `accounts` / `cash` | 全量 | 不会，按账户去重，天然有界 |

所以本轮没有「给所有列表加分页」这种一刀切：聚合分析类端点分页没有意义，正确做法是**把截断显形**，呼应第六节「缺数据要显形，不能默认 0」。

### 21.2 改法

1. `capital` 改成与 `trades` 同风格的分页：`StockCapitalFlowQuery`（账户 / 类型 / 起止 / 分页）+ `StockCapitalFlowPageDto`（`Items` / `Total` / 分页标志 / 入金 / 出金 / 净入金 / `Hint`）。汇总按**过滤后全量**算，翻页不变。
2. **口径写死**：只有 `deposit` / `withdraw` 计入本金；`transfer_in` / `transfer_out` 是账户间内部调拨，仍是可见流水，但不进 `DepositAmount` / `WithdrawAmount` / `NetAmount`。实体注释只写了前两种，容易踩。
3. 抽出 `StockPaging`（页码 / 每页 / 日期区间归一化）与 `StockSampling.Trim`（按 `max+1` 取数、多出一条才算截断），让 `trades`/`capital` 与三个复盘端点共用，**不再各写一套**。
4. 三个复盘端点按 `max+1` 取数，超限时 `Truncated=true` + `Notes` 说明。顺带修掉 `ai-review` 的 `rows.Count >= MaxAiReviewRows`——**恰好等于上限时一条没丢却谎报截断**。
5. 前端出入金卡片从「只显示最近 5 条」改成真实翻页（每页 10 条）+ 共 N 条 + 净入金 + 归一化提示；新增/删除/调拨成功后回到第 1 页，翻页只重拉这一张表。
6. 产出 `docs/STOCK_API_REFERENCE.md`（第 14 条）：6 个配置键、39 个端点、分页口径、采样上限、未做清单。

### 21.3 一个差点误判的坑：反向验证后的增量编译

三处反向验证（把 `to` 退化成开区间、把 `transfer_in` 计入本金、把 `Trim` 的 `<=` 改成 `<`）都按预期 exit=1 变红，还原后**过滤测试 18/18 全绿，全量却报 2 红**：

```
Expected: 1000  Actual: 1500.0   (Transfers_DoNotCountTowardsNetCapital)
失败: 2，通过: 1751，总计: 1753
```

根因是反向验证脚本用 `Copy-Item` 还原源码时**保留了备份文件的时间戳**，源码 mtime 早于改坏时编译出的 DLL，MSBuild 判定「无需重编」，全量测试加载的是反向验证期间的坏 DLL。把三个源文件 `LastWriteTime` 刷成当前时间后重跑：**1753/1753 全绿**。与第九轮「0 警告假象」同源——**增量编译状态不能当结论**，做完临时改坏/还原必须强制刷新时间戳或用 Rebuild。

### 21.4 验证矩阵

| 检查 | 结果 |
|---|---|
| 编译 | `dotnet build` 0 警告 0 错误 |
| 单测 | 新增 18 个；全量 **1753/1753** |
| 反向验证 | 3 处改坏全部变红，还原后复跑全绿 |
| 真实接口 | 造 12 笔（含一笔当天 09:30）：`total=12`、`deposit=6499`、`withdraw=250`、`net=6249`；第 3 页 2 条、`type=DEPOSIT` 大小写不敏感、账户过滤、`to` 闭区间含 09:30、`page=0&pageSize=9999` 归一化提示、日期反了对调提示、越界页空但保留 total；`trades` 未回归 |
| 浏览器 | Playwright 翻页 E2E 通过（首页 `共 12 条 · 第 1/2 页`、净入金 6,249 元、上一页禁用 / 下一页可点、翻页后净入金不变、390px 无横向溢出）；截图确认顶部「本金 6,249」与 API 净入金一致 |
| 空账本 | 清完数据后复跑同一条 E2E 仍通过（走空态分支，不假装有数据） |
| 数据清理 | 七表逐表 `count=0`；删掉含测试数据的自动备份 `baihua-stock-ledger-20261209-181633-close.json`，备份目录空 |

整理文档时纠正两处事实：`appsettings.json` 里**没有显式 `Stock` 段**（六键全靠代码默认值，要改得自己加段或用 `Stock__Xxx` 环境变量）；`GET /api/stock/trade-plan` **不在** `/portfolio/` 前缀下，按前缀搜会漏。

### 21.5 没做的

- `GET /portfolio`、诊断、对账等聚合端点仍是全量内存聚合，没有分页概念，也不适合分页。
- 导出 DTO 构建仍是七表全量 `ToList`；流式只省掉了「拼一个巨大 JSON 字符串」。
- 增量导出（`?since=`）仍无 UI 入口；分析类采样上限仍是固定常量，不能通过参数调。
- `capital` 是**破坏性变更**（响应从数组变分页对象），WebUI 已同步，第三方调用方需改解析——只在 API 参考文档里标注，没有做兼容开关。

---

## 二十二、导出链路收尾：真流式 + 增量 UI（同日第十三轮）

### 22.1 先纠正遗留里的说法

21.5 写「导出 DTO 构建仍是七表全量 `ToList`；流式只省掉了拼一个巨大 JSON 字符串」——当时的实现确实如此：`WriteExportAsync` = `GetExportAsync()`（事务内七表 `ToListAsync` 成一个 DTO）+ `SerializeAsync(stream, dto)`。直写流省掉了字符串，DTO 还是全量常驻。

本轮把**取数与写 JSON 合成一份流式实现**：`WriteExportAsync` 成为唯一实现，`GetExportAsync` 退化成「写进 MemoryStream 再反序列化」的薄包装（只给既有测试 / 内部调用用）。这消除了双实现字段漂移，但也带来一个必须说清的后果：**薄包装不能再当对照基准**（自己比自己没有意义）。所以新测试改用三重独立断言，见 22.4。

### 22.2 改了什么

| 位置 | 改动 |
|---|---|
| `StockPortfolioService.WriteExportAsync` | Serializable 事务内用 `Utf8JsonWriter` 逐行写七表；行对象交给 `JsonSerializer.Serialize(writer, row, options)`，字段命名与 DateTime 格式自动跟口径走，不手写几十个字段名。返回 `StockLedgerExportMeta`（counts / mode / since / warnings），取数方不必再持有整本 DTO |
| 口径 | 新增 `StockLedgerExportStyle.Api`（camelCase 无缩进）/ `.File`（PascalCase 带缩进）。外层 15 个属性名按口径转换，行内字段靠 options；恢复端大小写不敏感，两种都能灌回来 |
| `GET /portfolio/export` | 传 `Api` 口径；控制器取值失败仍能返回 500（取数在写流之前），已开始写流后失败按既有分支记日志 |
| `StockLedgerBackupService.CreateAsync` | 改走同一实现 + `.File` 口径；**先写 `.json.tmp` 再原子替换**——流式是边查边写，中途失败会留下半个 JSON，`.tmp` 不匹配 `ListFiles()` 的 `*.json` 过滤，用户永远看不到不完整备份；失败删 tmp；空账本不写文件 |
| Web 层 | `IApiService.ExportStockLedgerAsync(DateTime? sinceUtc)`；`since` 用 `Uri.EscapeDataString` 拼 ISO 8601 UTC（Kestrel 会拒绝未编码冒号） |
| 前端 `StockAdvisor.razor` | 备份卡片加「导出范围」：整本 / 最近 7 天 / 最近 30 天 / 自定义起点（`datetime-local`）；增量时醒目警示「必须选合并补缺，不能用整本替换」；导出消息回显档类型，文件名带 `-incremental` |
| `enhanced-select.js` | 新增 `data-enhanced-mode="native"` 显式跳过。原脚本接管所有 `select.form-select`，4 个短选项的下拉也会被隐藏，Playwright 无法用 `selectOption`；只对显式声明的控件生效 |

两个例外如实说明：**持仓与全量流水仍需读入内存**（导出自体检 `BuildReconciliation` 要按 (账户,代码) 分组重放，没法逐行算），其余五表尤其按天膨胀的快照明细逐行写。另外流式写入让事务持续时间与输出大小成正比，大账本下写事务会比「先取完再写」占得久——换来的是内存不再 O(全表)。

### 22.3 真实接口才暴露的同步 IO 坑（本轮最值钱的一条）

单测全绿、`bh build/start` 成功，第一次调 `GET /portfolio/export` 却拿到 `The response ended prematurely`。服务端日志：

```
System.InvalidOperationException: Synchronous operations are disallowed. Call WriteAsync or set AllowSynchronousIO to true instead.
   at System.Text.Json.Utf8JsonWriter.Flush()
   at System.Text.Json.JsonSerializer.Serialize[TValue](Utf8JsonWriter writer, ...)
```

根因：`JsonSerializer.Serialize(Utf8JsonWriter, ...)` 内部会调 **`writer.Flush()`（同步）**。writer 若直接挂在 `Response.Body` 上，Kestrel 默认 `AllowSynchronousIO=false`，直接抛异常；异常处理又撞上 `StatusCode cannot be set because the response has already started`，连接被重置。而单测用 `MemoryStream`（不禁同步 IO），**14 个测试全绿也完全测不出来**。

修法不是给请求开 `AllowSynchronousIO`（那会让每行都同步写流），而是让 writer 挂在 `ArrayBufferWriter<byte>` 上：`Flush()` 只写内存 buffer，再按 64KB 阈值 `await stream.WriteAsync(...)` 分批落目标流，最后 `await stream.FlushAsync(ct)`。这样既保持真流式（内存 O(批)），又全程没有同步 IO；副作用是取数阶段失败时响应还没开始，能正常返回 500，比旧实现更好。

并补了一条专门的回归测试：`SyncIoForbiddenStream` 重写 `Write` / `WriteByte` / `Flush` 直接抛异常，只允许 `WriteAsync` / `FlushAsync`，验证两种口径都能完整写完。以后谁把 writer 改回直接挂流，这条立刻红。

### 22.4 验证矩阵

| 检查 | 结果 |
|---|---|
| 编译 / 单测 | 0 警告 0 错误（先修掉 5 个 xUnit2013）；新增 16 个；全量 **1769/1769** |
| 反向验证 | 3 处改坏全部 `exit=1`：① `"RuleSignals"` → `"RuleSignalsX"`（顶层属性名漏同步）② 去掉出入金 `CreatedAt >= cutoff`（增量过滤失效）③ 增量档 `Mode` 写死 `full`。还原后刷新 `LastWriteTime`，避开第十二轮的增量编译假红 |
| 单测设计 | 反射比对 DTO 15 个属性与输出顶层字段（两种口径）；文本口径与中文不转义；Counts 与每个数组行数一致；两种口径都能被 `RestoreAsync(Confirm=false)` 接受；增量档 replace 被拒、merge 通过；禁止同步 IO 流回归；备份文件 PascalCase + 无 `.tmp`；空账本不留文件 |
| 真实接口 | 造两批数据（中间 2 秒窗口）：full `mode=full`、18 条、camelCase、无换行、中文原样、15 个顶层字段；`?since=` 增量 `mode=incremental`、15 条、`capitalFlows` 从 6 降到 3 且只含 `e2e-new-4/5/6`、持仓 2 / 现金 2 仍全量、警示含 merge；备份 PascalCase + 缩进 + 无 `.tmp`；增量档 `replace` 恢复 → 400 |
| 浏览器 | 新 `stock-export.spec.ts`（整本 / 7 天 / 自定义、警示、消息回显、390px 无溢出）+ `stock-capital.spec.ts` 回归，含有数据与空账本两种状态各跑一遍，2/2 通过 |
| 清库 | 七表逐表 `count=0`；删掉两份含测试数据的备份，备份目录空；空账本导出仍返回 15 字段 / 0 条，备份正确报「账本还是空的」；服务 5/5 健康 |

顺带修了 `stock-capital.spec.ts` 一个**上一轮留下的脆弱点**：只有 6 笔出入金（不足一页）时 `@if (HasPrev || HasNext)` 整块不渲染翻页按钮，测试无条件调 `isDisabled()` 会一直等到 60 秒超时；改成先判 `count() > 0`。这与本轮改动无关，是「数据量变了就暴露」的假失败。

### 22.5 没做的

- 聚合端点（`GET /portfolio` / `diagnostics` / `reconciliation`）仍是全量内存聚合。
- 导出事务内持仓与全量流水仍常驻内存（对账重放所需），没有把 `BuildReconciliation` 改成流式累积。
- `GetExportAsync` 薄包装仍会在内存里持有整份 JSON 字节 + DTO，但生产路径（HTTP / 备份）都不走它。
- 分析类采样上限仍是固定常量；`capital` 破坏性变更仍无兼容开关。
- WebUI 导出仍是「拿 DTO → 前端重新序列化成 PascalCase 文件」，没有改成直接下载后端流；前端仍会拼一份完整 JSON 字符串，只是不再影响服务端内存。

---

## 二十三、成本价口径统一：唯一推演入口 + 成本总额断言（同日第十四轮）

### 23.1 先纠正待办第 8 条的现状描述

原文写「成本价摊薄靠各写入路径各自处理，风险是同一件事在成本价与已实现盈亏两条线上可能不一致」。核对后，真正的分叉比这更具体，而且**已经能造出确定性的错**：

| 分叉点 | 旧行为 | 后果 |
|---|---|---|
| `UpdateCoreAsync` 只改成本价、股数不变 | **完全不写流水**，对账 Note 还写「手工改过成本价，流水不会跟着变」 | 两套账永久漂移、`diffCount` 恒 ≥1；用户按券商对账单修正一次成本，反而被告知账不对 |
| `BuildReconciliation` 手写 switch 重放 | 各写入路径另写一份加权平均算式 | 三套算式并存，改一处漏两处 |
| 快照补录 `CostAt` 的 `case "bonus" or "adjust"` | 把 `adjust` 当成「成本总额不变，只加股」 | 与对账里 `adjust`「带成本总额增量」**对同一条流水算出不同成本价**，补完历史快照后回放/调参拿到错的成本基准 |
| 对账只比单价 `costDiff <= 0.01` | 不核成本总额 | 100 万股差 0.005 元 = 5000 元成本差，被判成「完全对得上」 |

也就是说，第 8 条不是「统一一下写法」的重构，是修一个「按券商快照改个成本价就把账改坏」的真 bug。

### 23.2 改了什么

| 位置 | 改动 |
|---|---|
| 新增 `StockCostLedger.cs` | 纯函数唯一入口：`State(Shares, TotalCost)` + `Event(Buy/Sell/Bonus/Rights/Adjust/Dividend)` + `Apply`；`FromTrade` 把落库流水还原成同一个 Event，`ToAdjustFields` 把 Adjust 事件落成 `(Shares, Price)`，`Describe` 生成「成本价 a → b」可追溯文案 |
| 写入路径 | `AddAsync` / `UpdateAsync` / `DeleteAsync` / `RecordBonusAsync` / `RecordDividendAsync` / `ImportTradesAsync`(buy) 全部改走 `Apply`；录入 / 分红 / 送转 / 配股 / 台账修正五类流水 Note 统一追加 `Describe`（成交导入与删除不追加——前者是成交明细、后者是撤销整组，都已有独立说明） |
| 纯改成本价 | 新增 `Side=adjust, Shares=0` 流水：`Price` **直接存成本总额增量**（不能再当「增量 / 股数增量」，分母为 0）。`FromTrade` 按 `Shares==0` 特判还原，股数不动、成本总额跟着变 |
| 对账 | `BuildReconciliation` 删掉手写 switch，改 `Apply(FromTrade(...))`；DTO 新增 `HoldingCostValue` / `LedgerCostValue` / `CostValueDiff`，判定从「只看单价」改成「单价 + 成本总额双口径」 |
| 快照补录 | `CostAt` 改用同一入口重放，消除 `adjust` 口径分叉 |
| Web | 对账卡片加「成本总额 X / Y」，差额超 1 分时标红；本地化加 `Stock2_ReconCostValue` |

**重放契约**（改 `FromTrade` 必须同步改写入侧）：`buy` → `Shares/Price/Fee`；`sell` → 按卖出前移动加权成本结转；`bonus` → 只加股、成本总额不变；`rights` → 认购花费进成本总额；`adjust` → `Shares≠0` 时 `Price` 是「成本总额增量 / 股数增量」，`Shares==0` 时 `Price` 就是成本总额增量；`dividend` → 刻意不动成本（现金分红只进现金与已实现）。

**成本总额容差**：`max(0.01, 股数 × 1e-6)`。下限 1 分钱，上限按股数放大，专门覆盖写入时把成本价取整到 6 位带来的噪声（实测 1300 股组合的尾差 0.0004 元）。不能用固定 0.01：100 万股下 6 位取整噪声最多 1 元会被误判；也不能无限放宽，否则 0.004 元/股 × 100 万股的 4000 元真差异又被放过去。

### 23.3 验证矩阵

| 检查 | 结果 |
|---|---|
| 编译 / 单测 | Release 全量 Rebuild 0 警告 0 错误；Web 编译 0 警告 0 错误；新增 11 条，全量 **1780/1780** |
| 反向验证 | 3 处改坏全部变红并还原：① `FromTrade` 的 `Shares==0` 分支改回 `shares*price` → 3 红；② `costOk` 去掉成本总额判定 → 1 红；③ 纯改成本价分支改回 `adjust.Shares != 0` → 1 红。还原后强制 `-t:Rebuild`，避开第十二轮「mtime 未刷新加载坏 DLL」的坑 |
| 单测覆盖 | 七类事件「写入状态 == 流水重放状态」逐事件精确相等；Adjust 字段 round-trip（含 `Shares=0`）；买入+分红+送股+配股组合 `diffCount=0`；纯改成本价写出 `Shares=0` 的 adjust 且对账闭合；股数+成本同改；单价差 0.005 × 100 万股被成本总额断言抓出；6 位取整噪声不误报；分红 Note 明确「不摊薄成本」 |
| 真实接口 | `bh stop → build → start` 后 27 项断言全通过：空账本 `checkedCount=0`；买入后 `holdingCostValue=10000`；分红+送股+配股后 1300 股 / 成本总额 10800 / `diffCount=0`；纯改成本价到 9.5 后单价 9.5、总额 12350、`diffCount=0`；5 条流水方向齐全且 Note 都含「成本价 a → b」，`adjust` 为 `Shares=0, Price=1550.0004` |
| 真实接口反向场景 | 直接把台账成本价改成 9.504（单价只差 0.004，在旧阈值 0.01 内）→ `status=cost`、`costValueDiff=5.1996`、Note「股数一致、单价只差 0.0040，但成本总额差 5.20 元」；旧实现会判 `ok` |
| 清库 | 股票八表逐表 `count=0`（含 `StockAiRecommendations`）；删掉 E2E 期间自动生成的收盘备份，备份目录 0 个账本文件；空账本对账 `checkedCount=0`；服务 5/5 健康 |

### 23.4 边界与没做的

- **流水格式只能存单价，除不尽时必然有 decimal 尾差**：写入侧把成本价取整到 6 位，重放得到的是未取整的「总额 / 股数」，两者差 ≤ `1e-6 × 股数`。容差覆盖它，但没把尾差彻底消掉——要消得给流水表加 `CostAmount` 列，会牵动七表导出 / 备份 / 恢复，收益不值。
- `GetTradeReplayAsync` 的股数倒推、`ShareDelta` 仍是独立实现：它们推的是**股数**不是成本，且回放成本价取快照明细，不参与本轮口径。
- 聚合端点仍是全量内存聚合；导出事务内持仓 / 流水仍常驻内存（对账重放所需）。
- **待办第 9 条（调参与回放的样本可信度分层）仍未开工**——这是 `STOCK_NEXT_STEPS.md` 里唯一还没动过的一条。→ **已完成，见第二十四节**
- WebUI 导出仍走前端重新序列化；`capital` 破坏性变更无兼容开关；21 处 BL0016 待逐处处理。

---

## 二十四、样本可信度分层（待办第 9 条）

### 24.1 原本的问题

`STOCK_NEXT_STEPS.md` 第 9 条写的是「所有样本同权」。核对代码后确认这句话是真的，而且比文档描述更具体：

- 调参 `GetRuleTuningAsync` 与回放 `GetTradeReplayAsync` 都只按 `WeightBase`（分母口径）分档，**分档只用于计数与提示，从不影响统计**——`Measure(...)` 拿到什么样本就全量算均值。
- 「股数对不上」这件事在回放里只体现为全局 `DriftMismatch` 计数，**没有落到具体样本上**。于是「市值做分母 + 倒推股数对不上」这种几乎不可信的样本，和「快照分母 + 股数校验过」的样本被混在一起算均值。
- 调参的每个候选档只有一列结论，无法回答「结论在干净样本上是否还成立」。

### 24.2 做法

**分档规则抽成一处**（`StockSampleQuality.Of`，Contracts 层），调参与回放共用：

| 档 | 判定 |
|---|---|
| `high` | 分母是当天快照总资产 **且** 股数被快照明细校验过（对得上） |
| `medium` | 快照分母但当天没明细可校验；或缺现金但股数对得上 |
| `low` | 现金为负 / 只有早期信号（分母不可考）/ **股数对不上** / 窗口锚点反推为负 |

关键取舍：**「对不上」比「没校验」更低一档**。已知股数是错的，比不知道更不可信——这一条最初漏了，把 mismatch 归进「未校验」后只降到 medium，是被单测抓出来的。

**调参**：`StockThresholdCandidateDto` 增加 `HighOnly`（同结构嵌套，只用 high 样本重算），基准行同样带。**high 档的 Edge 必须减 high 档自己的基准**，不是全样本基准——否则是两个不同样本集的均值之差。`HighOnly` 只嵌一层（内层 `HighOnly=null`），避免序列化无限递归。high 档无样本时计数为 0、超额为 `null`（显示「—」，不用 0 冒充「超额恰好为 0」）。

**回放**：把 Drift 校验从主循环末尾**提到循环之前**统一算，产出 `verifiedKeys` / `mismatchKeys` 两个集合——原来只在循环末尾统计，样本早已加完，「这条样本的股数有没有被校验过」反而拿不到。DTO 补 `QualityCounts`、逐日 `Quality`（取当天最差一档）、以及 high 档的 `HighSampleCount` / `HighFlaggedCount` / `HighMeasured20` / `HighAvgForward20Pct` / `HighBaselineAvgForward20Pct` / `HighDownRate20`。全样本与 high 档结论**方向相反**时在 Notes 里给警示。

前端：调参表加三列 high 对照（点名条数 / 20 日 / 相对基准），回放卡片显示三档计数、high 档结论与逐日可信度列。

### 24.3 验证

| 项 | 结果 |
|---|---|
| 编译 / 单测 | Release 全量 Rebuild 0 警告 0 错误，Web 编译 0 警告；新增 13 条，**1793/1793** |
| 反向验证 | 3 处改坏全红（1 / 2 / 2 条）：缺现金未校验不再降 low、high Edge 错用全样本基准、股数对不上不再降 low；还原后强制 `-t:Rebuild` |
| 真实接口 | `bh stop → build → start` 后 **33 项断言全通过**：三档计数之和 = `sampleCount`；`high=1 / medium=1 / low≥1` 且逐日 `quality` 与预期一致；`Drift` 口径不变（2 校验 / 1 对不上）；每个候选档都带 `HighOnly` 且只嵌一层；high 点名数 ≤ 全样本点名数；空账本 `qualityCounts={}`、high 字段为 0 / `null` |
| 结论差异 | 造 2 个远期 high 样本日（90/70 天前）+ 真实行情：**81 条样本里只有 2 条 high**，全样本 20 日 2.66%（61 条走满）、high 档 2.61%（2 条走满）——数值接近但样本量差 30 倍，这正是「结论要有样本量」的意义 |
| 清库 | 股票八表逐表 `count=0`；删掉 E2E 期间自动生成的收盘备份，备份目录 0 个账本文件；空账本对账 `checkedCount=0`；服务 5/5 健康 |

### 24.4 边界与没做的

- **high 档在真实账本里通常极少**：回放日历是「成交日 ∪ 快照日 ∪ K 线日」，没有快照明细的日子一律未校验，81 条样本里 79 条落 low。这不是缺陷而是诚实结论——可信样本本来就只存在于「拍过快照且流水对得上」的日子。但它意味着**多数情况下 high 档样本不足 10 条，只能当方向参考**（Notes 已显式提示）。
- 分档是**规则判定**，不是统计检验；样本非独立（同一天多只票、同一票跨多天），任何显著性检验前提都不成立（与第四节「明确不建议做的」一致）。
- 调参的 high 档**只由分母口径决定**（样本股数直接取自快照明细，天然可信），回放才引入「股数是否被校验」。两个接口的 high 档口径因此不完全等价，DTO 注释已写明。
- 没有做「按 quality 过滤样本」的查询参数：`?quality=high` 之类会让调用方只看一半结论反而更危险，现在只给对照列，由人判断。
- 聚合端点仍全量内存聚合；WebUI 导出仍前端重新序列化；`capital` 破坏性变更无兼容开关；21 处 BL0016 待逐处处理。

---

## 二十五、真实行情验收与指标三态（`stock.quote.*` / `stock.kline.*`）

### 25.1 原本的欠账

第十三节留了一句「`stock.quote.*` / `stock.kline.*` 还没在真实行情调用下验收」。单测覆盖的只是 `StockMetricsService` 的**打点方法本身**（`RecordQuote` 记什么 tag），而「真实行情拉取 → 埋点 → OTLP → OpenObserve」这条链路从没端到端跑过。OpenObserve 里虽然有 `stock_quote_requests` / `stock_kline_attempts` 流，但只有零星历史值（quote 1 次、kline 2 次），**没有备源样本、没有失败样本、没有多代码批量**。

### 25.2 真实环境跑出来的两个事实

**① 主源东财对这台机器关闭了 TLS 握手。** 首次探测时三个源都 200，E2E 连续请求之后东财开始返回 `schannel: server closed abruptly (missing close_notify)`，间隔 45s 复测依然如此，而同一时刻腾讯 `qt.gtimg.cn` 正常 200。这是典型的频率限制/连接重置，**不是代码缺陷**——但它正好让多源兜底第一次在真实环境被完整走到：

| 指标 | 增量 |
|---|---|
| `stock_quote_requests{source=eastmoney,outcome=failure}` | +1 |
| `stock_quote_requests{source=tencent,outcome=success}` | +1 |
| `stock_quote_records{source=tencent}` | +3（一次批量拉 3 只） |
| `stock_kline_attempts{source=东财,outcome=failure}` | +2 |
| `stock_kline_attempts{source=腾讯,outcome=success}` | +2 |
| `stock_kline_records{source=腾讯}` | +262 行 |

**② 一个只有真实行情才能暴露的指标口径缺陷。** 旧实现用 `failed: count == 0` 判定源是否失败，于是「代码不存在 / 全部停牌 / 区间无交易日」与「源挂了」被压进同一个 `outcome=failure` 标签。实测腾讯对不存在的代码返回 `v_pv_none_match="1"`（HTTP 200、内容合法），东财返回带 `data` 但无 `klines` 的响应——**源完全正常**，却都会被记成故障。

这条指标存在的意义就是回答「东财今天挂了几成」（见 `StockMetricsService` 注释）。混在一起的后果：填错一个代码就会让成功率虚报下跌，值班的人会去查一个根本没坏的网络。按真实分布（10 成功 / 2 故障 / 5 无数据）算，可用性 83.3%，错误口径只有 58.8%——**把源故障夸大近三倍**。

### 25.3 做法

新增 `StockSourceOutcome`（`success` / `nodata` / `failure`）与 `KlineParseStatus`（`Rows` / `NoRows` / `Unparseable`）：

| outcome | 判定 |
|---|---|
| `success` | 拿到了可用数据 |
| `nodata` | 源正常响应（2xx + 结构可识别），但这只票/这批票没数据 |
| `failure` | 传输失败、非 2xx、响应不是预期结构（接口改版 / WAF 拦截页）——**只有这一类才拉低成功率** |

- `StockKlineSources` 新增 `ParseEastmoneyCore` / `ParseTencentCore` 三态版，原 `ParseEastmoney` / `ParseTencent` 保留为薄包装（单参版与三态版 `Rows` 必须等价，有测试锁住）。
- `StockMetricsService.RecordQuote` / `RecordKline` 的 `bool failed` 改为 `string outcome`。
- 东财/腾讯两个 fetch 各自维护 `reached` 标志（至少一个 chunk 拿到 2xx + 结构正确才算源活着），据此区分 `nodata` 与 `failure`；K 线在 `finally` 里按解析三态落标签。
- 成功率口径：可用性 = `success / (success + failure)`，`nodata` 不进分母。

### 25.4 验证

| 项 | 结果 |
|---|---|
| 编译 / 单测 | Release 全量 Rebuild 0 警告 0 错误；新增 11 条，**1806/1806** |
| 反向验证 | 3 处改坏全红（2 / 1 / 3 条）：东财空 klines 压回 `Unparseable`、腾讯 symbol 缺失压回 `Unparseable`、`nodata` 标签退回 `failure`；还原后强制 `-t:Rebuild` |
| 真实接口 | `bh stop → build → start` 后 **9 项断言全通过**：正常代码拿到真实现价 42.56；不存在代码现价为 0（不编造价格）、市值按成本价估算；`nodata` 与 `failure` 是两条独立序列；东财不可达被如实记为 `failure`；两个源都无数据时未谎报 `success` |
| 指标落地 | 绝对值自洽：`eastmoney failure=2 / success=1`、`tencent nodata=1 / success=1`、`东财 failure=1 / success=2`、`腾讯 nodata=1 / success=2`、`腾讯 proxy nodata=1` |
| 清库 | 股票八表逐表 `count=0`（含 `StockRuleSignals`，本轮 E2E 遗留 1 条已清）；删掉 E2E 期间自动生成的收盘备份，目录 0 文件；空账本 `checkedCount=0`；服务 5/5 |

反向验证时还抓到一个**测试缺口**：第一处改坏后测试没红，原因是「`data` 存在但无 `klines` 字段」这个分支根本没有用例。补了三条（无 `klines` 字段 / `klines` 非数组 / 空数组）之后才真正变红。

### 25.5 边界与没做的

- **指标里的负增量是正常的**：`aggregation_temporality=CUMULATIVE`，进程重启后计数器归零，前后快照相减会出现负数（本轮 `东财 failure -1`、`kline miss -3`）。判断趋势要看绝对值或 `rate()`，不能直接相减。
- `nodata` 目前只进指标、不进告警：真正的告警规则仍然没有预置（OpenObserve 里只有空库 + 原始指标）。
- `bh start` 不会自动拉起 openobserve（可选组件，靠容器 `--restart always`）。
- **东财限流没有做主动退避**：现在靠腾讯兜底硬扛，若腾讯也挂则行情全失。真正的解法是给东财加冷却窗口，但那属于新功能而非本轮验收范围。
- 聚合端点仍全量内存聚合；WebUI 导出仍前端重新序列化；`capital` 破坏性变更无兼容开关；21 处 BL0016 待逐处处理。

---

## 二十六、源冷却（主动退避）：把「每次都先撞一次必挂的源」停掉

### 26.1 原本的欠账

第二十五节末尾留了一句「东财限流没有做主动退避：现在靠腾讯兜底硬扛」。真实后果比「慢一点」严重：

| 症状 | 具体表现 |
|---|---|
| 延迟白翻一倍 | 这台机器上东财 `push2` / `push2his` 都关闭了 TLS 握手，于是**每一次**行情 / K 线请求都要先撞一次必然失败的东财，才落到腾讯 |
| 指标自我污染 | `stock.quote.requests{source=eastmoney,outcome=failure}` 每次 +1。这个指标的意义是回答「东财今天挂了几成」，可挂的次数变成了「我们问了几次」——源确实挂着，但数字是我们自己刷出来的 |
| 腾讯也挂就全失 | 没有任何退避，等于把全部可用性押在腾讯一条腿上 |

### 26.2 做法

新增 `StockSourceCooldown`（`Services/Stock/`，单例）：

| 口径 | 规则 | 为什么 |
|---|---|---|
| 什么开冷却 | **只有 `failure`** | `nodata`（源正常、这只票没数据）必须立刻解冻并清零——否则填错一个代码就把好端端的源冻十分钟 |
| 冷却时长 | 首次 60s；连续失败 60→120→240s 翻倍，**封顶 10 分钟** | 够把一串请求挡在门外，又不至于让源恢复后长期被冷落；封顶是因为超过 10 分钟该配告警，而不是继续躲 |
| 复位 | `success` / `nodata` 立即清零（含退避计数） | 恢复后再挂一次应从 60s 重新起算，而不是直接跳到长冷却 |
| 跳过条件 | 冷却中的源**只有在还有别的源不在冷却时**才跳过 | 全部冷却一律全试——冷却只是少打几次，不是放弃；写反了会让行情在一次网络抖动后永久消失 |
| 时钟回拨 | 保守当**不冷却** | 多打一次只是慢，把源永久冻住是错 |
| 维度 | 「源 + 端点」 | 实测行情（push2）与 K 线（push2his）会各自独立地挂，所以 `eastmoney` 与 `东财` 是两个互不影响的 key |
| 被跳过的尝试 | 记 `stock.source.cooldown_skips{source}`，**不记 outcome** | 混进 failure 会拉低可用性分母，混进 success 是谎报 |

接入点三处（都在 `StockAdvisorService`）：行情 `FetchQuotesCoreAsync`（东财可跳，腾讯是最后一站**不参与跳过**）、K 线 `FetchKlineAsync`（三源经 `Plan` 选序）、两处的 `finally` 里 `Report` 上报定性。

刻意保留的取舍：**冷却期内若其余源都拿不到数据，本次返回空，而不是回头再撞冷却源**——与「过期 K 线宁可返回空也不回旧值」是同一条底线。

### 26.3 验证

| 项 | 结果 |
|---|---|
| 编译 / 单测 | Release 全量 Rebuild 0 警告 0 错误；新增 18 条（冷却）+ 1 条（指标），**1825/1825** |
| 反向验证 | 两轮共 4 处改坏、**每轮 3 条变红**：① `nodata` 当失败 + 去掉退避封顶 → `NoData_NeitherOpensNorKeepsCooldown` / `UnknownSourceOrOutcome_IsIgnoredSafely` / `Backoff_IsCappedAtMax`（实测冷却时长跑成 `728.04:16:00`）；② `ShouldSkip` 忽略「有无备源」+ 去掉时钟回拨保护 → `ShouldSkip_OnlyWhenAnotherSourceIsUsable` / `Plan_TriesEverySourceWhenAllAreCooling`（实测 plan 变成空数组，即「全部冷却就不试」）/ `ClockRollback_DoesNotFreezeSource`。还原后强制 `-t:Rebuild` |
| 真实行情 | 探明此刻东财行情与 K 线都不可达、腾讯两个都可达。造 2 条持仓后：第一次 `/portfolio` **646ms**（撞东财失败 → 腾讯兜底 → 开冷却），加第二只票后再拉 **53ms**；`trade-plan` 第一次 792ms、第二批两只 **202ms** |
| 日志 | `东财行情源冷却中（剩余 00:00:55），本次直接走腾讯`；`东财 K 线源冷却中（剩余 00:00:59），本次跳过: 000001 / 600036` |
| 指标落地 | `cooldown_skips{source=eastmoney}=2`、`{source=东财}=2`；`quote.requests{eastmoney,failure}=1`（**只有第一次真撞了**，后两次被跳过不再污染）、`{tencent,success}=3`；`kline.attempts{东财,failure}=1`、`{腾讯,success}=3` |
| 清库 | 股票八表逐表 `count=0`；备份目录 0 文件；空账本 `/portfolio` 正常返回；服务 5/5 |

顺带纠正一处查询姿势：OpenObserve 的 root 用户名是 **`root@localhost.com`** 而不是 `root`（`bh.ps1` 里的 `$OpenObserveUser`），用 `root` 查 PromQL 会一直 401，很容易误判成「指标没导出」。

### 26.4 边界与没做的

- **进程内状态**：多实例部署下各算各的（与账本写闸门同一条限制）。
- **冷却期内可能返回空**：若其余源都拿不到数据，本次就是空，不回头撞冷却源。缺数据显形优先于「想办法凑一个值」。
- 冷却参数是常量（60s / 10min），没有做成 `Stock:*` 配置键——真要调再说。
- 告警规则仍未预置（OpenObserve 里仍只有原始指标），所以「东财恢复」这件事目前只能靠 `cooldown_skips` 停止增长来观察。→ **第十八轮已补，见下一节**
- 聚合端点仍全量内存聚合；WebUI 导出仍前端重新序列化；`capital` 破坏性变更无兼容开关；21 处 BL0016 待逐处处理。

## 二十七、OpenObserve 预置仪表板与告警：让指标主动说话

### 27.1 原本的欠账

第二十五、二十六节把指标做齐了（三态 outcome、冷却跳过、接口耗时、缓存命中），但 OpenObserve 里只有**原始指标**——值班的人要自己写 PromQL 才看得到「东财今天挂了几成」，也就没人会去看。指标齐了不等于能用。

### 27.2 做法

新增 `tools/observability/openobserve-preset.ps1`，入口 `bh openobserve preset [目的地]`：

- **幂等**：仪表板按 `title`、告警按 `name` 找，同名就更新、不存在才创建。重复执行不会产生第二份（实测第二次运行全部走「已更新」，仍是 1 仪表板 + 5 告警）。
- **写前校验**：24 条 PromQL 全部先真跑一遍，任意一条失败就整体中止——宁可没有面板，也不要留一个永远报错的空面板。
- **口径**：可用性 = `success / (success + failure)`，`nodata` 不进分母（与第二十五节一致）。
- **告警 5 条**：行情整体不可用、K 线整体不可用、主源持续冷却中、接口错误率偏高、接口 P95 超慢请求阈值。

### 27.3 三条只有实测才能得到的结论

这三条都是踩出来的，任何一条都能让「预置好了」变成「预置了个空壳」：

| 结论 | 现象 | 处理 |
|---|---|---|
| **仪表板必须用 `version: 8`** | `version: 3` 的 PromQL 面板请求 200、坐标轴和图例都在，但 UI 里直接是「无数据」；同样的面板换 v8 就能出线。v8 的 `filter` 是**单个对象**（v3 是数组），形状错了整个请求反序列化失败 | 固定 v8，`filter` 写单对象 |
| **图例不能用 `{{label}}` 模板** | `{{source}}` / `{{ .source }}` / `{{labels.source}}` 三种写法**都不会被替换**，于是同一面板的多条序列共用一个图例文字、看起来像只有一条线 | 每个面板只放**一条序列**、图例写固定文字，维度写进面板标题 |
| **`rate()` / `increase()` 对 OTLP CUMULATIVE 计数器恒为 0** | 见下 | 面板改累计值、告警改 `offset` 差分 |

**第三条是本轮最要紧的发现**，它一开始伪装成「面板没数据」：

- tencent 成功计数在 21:00:34 从 1 跳到 3，SQL 查原始点每 60s 一个、值完全正常；
- 但 `sum(rate(stock_quote_requests{outcome="success"}[5m]))` 在跳变后的整个 5m 窗口里**恒为 0**，`sum(increase(...[10m]))` 同样恒为 0；
- 唯一出现非零 rate 的时刻是**计数器回落**（21:00 服务重启导致 eastmoney failure 3→1）——也就是说 rate 报的是**伪增量**；
- 后果：可用性面板恒为 0，「整体不可用」告警在**服务完全正常**时也会误报。

改法是两种不依赖 rate 的口径：

| 用途 | 口径 | 为什么 |
|---|---|---|
| 面板 | **累计值** `sum(metric)` / 累计比值 | 零空白、零假值；曲线突然掉下去 = 服务重启过，本身就是有用信号 |
| 告警 | **offset 差分** `clamp_min(sum(m) - sum(m offset 10m), 0)` | 最近 N 分钟的真实增量；重启归零只会得到负数、被 clamp 成 0，不会误报 |

### 27.4 验证

| 项 | 结果 |
|---|---|
| PromQL 校验 | 24 条全部通过（含 `histogram_quantile`、`clamp_min`、`offset`） |
| 面板渲染（UI 截图） | 数据源 tab 逐屏确认出曲线、图例为固定文字；「行情累计可用性」= **0.75**（21:00 重启后，对应 3 成功 / 1 失败），20:40 段 0.25；「K 线累计尝试」4、「东财累计失败」1；「腾讯累计失败」显示无数据——**这是正确的**（腾讯从未失败过） |
| 告警表达式离线回放 | 在历史窗口上 `query_range`：`20:22–20:30` 取值 **0.5**（1 成功 / 2 总数，恰好等于阈值 → `0.5 < 0.5` 为假、不误报）；`20:38–20:46` 取值 **0.0**（东财连续失败、腾讯只回 nodata）→ **正确触发** |
| 告警链路 | 此前用临时告警 `vector(1) > 0` 端到端验证过：35s 内 `last_outcome=firing`、`level=critical`，随后删除；5 条预置告警当前 `outcome=normal`、`enabled=true` |
| 幂等 | 第二次运行全部「已更新」，仪表板 1、告警 5 不变 |
| `bh` 转发 | `bh openobserve preset` 实跑通过 |
| 清理 | 测试仪表板 `ZZ-v8测试` 已删除（现只剩 1 个仪表板）；`out/oo-*.png` 调试截图已删 |

### 27.5 告警目的地：让规则真的通知人

预置完成后 `destinations` 是空的——规则会求值、会在界面里 firing，但**不通知任何人**。这一节把它补上，同时踩出两个 OpenObserve 的硬约束。

**SSRF 防护：目的地不能是内网地址**。第一次想用本机自建接收器验证，直接被拒：

```
400 Destination URL blocked by SSRF guard: Access to private IP address 127.0.0.1
    is not allowed for security reasons. This prevents Server-Side Request Forgery (SSRF) attacks.
```

`127.0.0.1` / `192.168.x` / `10.x` / `localhost` 一律不可用，改脚本绕不过去（这是 OpenObserve 的服务端策略）。所以目的地只能是**公网可达**的 webhook——企业微信 / 飞书 / 钉钉机器人这类。

**destinations API 的形状**（和告警、仪表板都不一样）：

| 动作 | 端点 | 备注 |
|---|---|---|
| 列表 | `GET /api/{org}/alerts/destinations` | 列表项**没有 id**，只有 name |
| 创建 | `POST /api/{org}/alerts/destinations` | 缺 url 直接 400「HTTP destination must have a url」 |
| 更新 | `PUT /api/{org}/alerts/destinations/{name}` | **只能更新**：不存在就 404「Destination not found」 |
| 删除 | `DELETE /api/{org}/alerts/destinations/{name}` | 仍被告警引用时 **409**，引用释放有延迟，重试即可 |

脚本据此加了 `-WebhookUrl`（`bh openobserve preset <https://...>` 也会走这条）：先查列表，存在就 PUT、不存在就 POST，然后把 5 条告警的 `destinations` 一起挂上。给内网 URL 时把 SSRF 的 400 翻译成人话，不让人以为是脚本坏了。

**验证真会发出请求**：建临时告警挂同一个目的地并触发，history 里 4 条记录都是 `status: notify_failed`，错误体是 example.com 返回的 `405 Method Not Allowed` + 完整 HTML——**请求确实发出去了**，只是对端不接 POST。这比「destinations 字段里有值」强得多：后者只能证明配置写进去了。

验证后清理：临时告警已删、测试目的地已删，现为 0 目的地 / 5 告警 / 1 仪表板。

### 27.6 边界与没做的

- **默认仍不通知**：不给 `-WebhookUrl` / `-Destination` 时告警没有目的地。脚本每次都会警告一句，不让人以为「预置好了就有人管」。
- 面板是累计口径，看不出「最近 5 分钟的速率」——这是为绕开 rate 失效付的代价。**这条不是能顺手补上的**：实测 `offset` 差分在数据缺口处会整段空洞（21:00–21:05 正好是服务重启，`offset 5m` 取不到缺口前的样本），所以给面板加强度类视图会把最关键的时刻画成空白。告警侧用 offset 差分没有这个问题（instant 查询能向前找样本）。
- PromQL 图例模板不生效，所以多维度对比只能拆成多个单序列面板（数据源 tab 因此有 13 个面板）。
- `bh openobserve preset` 只在 Windows 的 `bh.ps1` 上加了；linux/mac 的 native 脚本未同步。
- 本轮未动 C# 代码，单测仍是 1825/1825。
