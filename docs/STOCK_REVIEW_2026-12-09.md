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
