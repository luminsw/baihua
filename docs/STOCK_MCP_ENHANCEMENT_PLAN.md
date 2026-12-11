# 百花股票 MCP 增强计划（2026-12-11）

> 状态：**计划，未实现**。目标：让「百花股票」模式能直接调用交易计划、回测、AI 建议复盘、数据体检等能力，而不是在对话里手算或绕回 WebUI。
>
> 实施模式：**普通编码模式（standard）**，不是 DSH 的 Cordis/造插件模式。本次改的是 `Baihua.Server` 的 C# MCP 工具，不涉及 DSH 插件。
>
> 建议：新开一个 standard 会话，先读本文件 + 仓库 `AGENTS.md`，加载 `baihua-coding` 技能后按第 5 节执行。

---

## 1. 现状：已有 9 个股票 MCP 工具

文件：`services/Baihua.Modules.Family/Services/Mcp/BaihuaStockTools.cs`
注册：`services/Baihua.Server/Program.cs` L215–222（`WithTools<BaihuaStockTools>()`）

| 工具 | 类型 | 底层 |
|---|---|---|
| `baihua_stock_portfolio` | 只读 | `StockPortfolioService.GetPortfolioAsync` |
| `baihua_stock_advisor` | 只读 | `GetPortfolioAsync` 后取 signals |
| `baihua_stock_performance` | 只读 | `GetPerformanceAsync` |
| `baihua_stock_rule_settings` | 只读 | `GetRuleSettingsAsync` |
| `baihua_stock_valuation` | 只读 | `StockValuationService.GetAsync` |
| `baihua_stock_add_holding` | 写（confirm） | `AddAsync` |
| `baihua_stock_sell` | 写（confirm） | `SellAsync` |
| `baihua_stock_set_cash` | 写（confirm） | `SetCashAsync` |
| `baihua_stock_record_capital` | 写（confirm） | `RecordCapitalFlowAsync` |

### 缺口（按对「股票模式」的价值排序）

| 缺口 | 影响 |
|---|---|
| 没有交易计划 | 模式只能自己用 K 线估 ATR/止损/股数，容易算错；Baihua 已有 `GetTradePlansAsync`（ATR14、预算、整手、费用、止损亏损占比） |
| 没有 AI 建议复盘 | 无法回答「上次推的那批后来涨了没有」；已有 `GetAiReviewAsync`（5/20 日方向命中率） |
| 没有数据体检 | 现金/本金/成本/快照缺口会让所有结论静默失真；已有 `GetDiagnosticsAsync` |
| 没有策略回测 | 规则阈值是否有效只能靠感觉；已有 `StockBacktestService`（逐规则证据 + 策略 vs 买入持有） |
| 没有影子盘 | 新策略无法零风险前向验证；已有 `StockShadowService` |
| 没有投资政策单 | 「该配多少股票」只能拍脑袋；已有 `StockAllocationService` |
| 没有对账结果 | 持仓与流水漂移不可见；已有 `GetReconciliationAsync` |

---

## 2. 设计原则

1. **只读优先**：本次只加只读工具；账本写入仍走已有 4 个 `confirm` 工具，不扩大写面。
2. **不复制业务逻辑**：全部转调现有 Service，MCP 层只做参数解析、输出裁剪、错误包封。
3. **输出必须裁剪**：回测的 `Nav`（逐日点）、`Signals`、`Trades` 可能上千条；MCP 结果面向模型，默认只回摘要 + 前 N 条，并显式标 `truncated`。
4. **统一错误包封**：成功 `{ ok: true, ... }`，失败 `{ ok: false, error }`；不把异常抛给 MCP 客户端。沿用现有 `JsonSerializerOptions.Web`（camelCase）。
5. **不改 Contracts**：复用 `StockTradePlanResponse`、`StockAiReviewDto`、`StockDiagnosticsDto`、`StockBacktestResultDto`、`StockShadowPortfolioDto`、`StockAllocationPolicyDto`、`StockReconciliationDto`；不新增 DTO，移动端不受影响。
6. **可选依赖**：新服务在构造函数里用 `= null` 可选，未注册时返回 `ok=false + "服务未配置"`，与现有 `StockValuationService?` 一致，便于单测直接 new。

---

## 3. P0：4 个工具（先做这批）

### 3.1 `baihua_stock_trade_plan`

**用途**：按 ATR14 + 组合总资产 + 费率算「什么价买、买多少、跌到哪止损、亏多少」。

```csharp
[McpServerTool(Name = "baihua_stock_trade_plan"),
 Description("生成买入交易计划：入场区间（现价 -0.5~+0.3 ATR）、止损、2R 机械目标、单票预算、整手股数、预估费用、止损亏损占总资产比例。codes 为逗号分隔的 6 位代码（最多 10 只）；maxPositionPct 为单票上限（%，0=用默认 10%）。只做仓位算术，不判断标的优劣。")]
public async Task<string> TradePlan(string codes, decimal maxPositionPct = 0m, CancellationToken ct = default)
```

- 解析：`codes.Split(',', '，', ' ', ';')`，去空、去重（与 Controller 一致）。
- 调用：`_stock.GetTradePlansAsync(list, maxPositionPct, ct)`。
- 返回：`{ ok, plan = StockTradePlanResponse }`。
- 空 codes：直接返回 `ok=true` + `plan.Notes` 里的「没有给股票代码」（Service 已处理），不抛错。
- 注意：Service 已限制最多 10 只、预算不超可用现金、现金为负时给 note；不要在 MCP 层重复。

### 3.2 `baihua_stock_ai_review`

**用途**：AI 历史推荐的方向命中率（buy 后涨 / sell 后跌才算命中）。

```csharp
[McpServerTool(Name = "baihua_stock_ai_review"),
 Description("AI 建议复盘：回看最近 N 天真实模型调用留下的推荐样本，按 buy/sell/hold 统计 5/20 日平均涨跌与方向命中率；无样本返回 null 而不是 0。days 默认 90，范围 5~365。")]
public async Task<string> AiReview(int days = 90, CancellationToken ct = default)
```

- 调用：`_stock.GetAiReviewAsync(days, ct)`。
- 裁剪：`items` 最多 100 条，超出加 `itemsTruncated=true`；`summary`/`batches`/`notes`/`truncated` 全保留。
- 返回：`{ ok, review = { summary, batches, items, notes, truncated, days, generatedAt, itemsTruncated } }`。

### 3.3 `baihua_stock_diagnostics`

**用途**：数据体检——未记现金/本金、成本异常、无买入流水、快照太稀、负现金。

```csharp
[McpServerTool(Name = "baihua_stock_diagnostics"),
 Description("账本数据体检：列出会让结论算错的录入缺口（缺现金/缺本金/成本异常/无买入流水/快照太稀/负现金），warn 级别会直接影响权重与集中度；只读，不做买卖建议。")]
public async Task<string> Diagnostics(CancellationToken ct = default)
```

- 调用：`_stock.GetDiagnosticsAsync(ct)`。
- 裁剪：`items` 最多 50 条（通常远小于此）；保留 `warnCount`/`accountCount`/`holdingCount`/`tradeCount`/`snapshotDays`。
- 返回：`{ ok, diagnostics }`。

### 3.4 `baihua_stock_backtest`

**用途**：在历史日 K 上重演规则，输出逐规则证据 + 策略 vs 买入持有净值。

```csharp
[McpServerTool(Name = "baihua_stock_backtest"),
 Description("策略回测：历史日 K 上重演止损/移动止损/止盈/时间止损/集中度规则，输出每条规则的触发段数、信号后 5/20 日涨跌、后 20 日下跌占比，以及机械执行 vs 买入持有的收益/回撤。codes 留空=当前持仓；days 默认 365（30~1095）；initialCapital 默认 10 万；阈值五项可选覆盖。计算较慢，首次调用可能需要数秒。")]
public async Task<string> Backtest(
    string? codes = null, int days = 365, decimal initialCapital = 100_000m,
    decimal? maxSingleWeight = null, decimal? stopLossRatio = null,
    decimal? trailingStopRatio = null, decimal? takeProfitRatio = null,
    int? minHoldingsForConcentration = null, CancellationToken ct = default)
```

- 构造 `StockBacktestRequestDto`，调用 `_backtest.RunAsync(req, ct)`。
- **必须裁剪**（否则 365 天 Nav 会撑爆工具结果）：
  - 保留：`codes`/`startDate`/`endDate`/`tradingDays`/`initialCapital`/`thresholds`/`rules`/`strategy`/`baseline`/`notes`/`baselineAvgForward5Pct`/`baselineAvgForward20Pct`。
  - `trades`：只回前 30 条 + `tradeCount` + `tradesTruncated`。
  - `signals`：只回 `signalCount`，不回列表。
  - `nav`：只回 `navPointCount`，不回列表。
- 返回：`{ ok, backtest = <裁剪后的匿名对象> }`。
- 服务未配置时：`ok=false, error="回测服务未配置"`。

---

## 4. P1：3 个工具（P0 验证后再做）

### 4.1 `baihua_stock_shadow`

```csharp
[McpServerTool(Name = "baihua_stock_shadow"),
 Description("影子模拟盘：独立虚拟组合（与真实账本隔离）的配置、持仓、总资产/收益/规则动作；可选带最近成交与净值快照。includeTrades/includeNav 默认 false。")]
public async Task<string> Shadow(bool includeTrades = false, bool includeNav = false, CancellationToken ct = default)
```

- 调用：`GetConfigAsync` + `GetPortfolioAsync`；`includeTrades` 时 `GetTradesAsync`（最多 50 条）；`includeNav` 时 `GetNavAsync`（最多 60 条）。
- 返回：`{ ok, config, portfolio, trades?, nav? }`。

### 4.2 `baihua_stock_allocation`

```csharp
[McpServerTool(Name = "baihua_stock_allocation"),
 Description("投资政策单：读本金/期限/可承受回撤与推导出的股票/债券/现金目标比例（风险档位 conservative/steady/balanced/aggressive）；没填过时返回按 3 年/20% 回撤的草稿。")]
public async Task<string> Allocation(CancellationToken ct = default)
```

- 调用：`_allocation.GetAsync(ct)`。
- 返回：`{ ok, policy }`。

### 4.3 `baihua_stock_reconciliation`

```csharp
[McpServerTool(Name = "baihua_stock_reconciliation"),
 Description("持仓 ⇄ 流水对账：按 (账户,代码) 重放流水，列出股数/成本价/成本总额差异及修法；diffCount=0 表示两套账一致。")]
public async Task<string> Reconciliation(CancellationToken ct = default)
```

- 调用：`_stock.GetReconciliationAsync(ct)`。
- 裁剪：`items` 最多 100 条，保留 `checkedCount`/`diffCount`/`summary`。
- 返回：`{ ok, reconciliation }`。

---

## 5. 实现步骤（给实现会话）

### 5.1 改 `BaihuaStockTools.cs`

1. 构造函数扩为：
   ```csharp
   public BaihuaStockTools(
       StockPortfolioService stock,
       StockValuationService? valuation = null,
       StockBacktestService? backtest = null,
       StockShadowService? shadow = null,
       StockAllocationService? allocation = null)
   ```
   `Program.cs` 的 `WithTools<BaihuaStockTools>()` 不用改（DI 自动解析已注册的单例）。
2. 按第 3/4 节加方法；每个方法 `try/catch` → `ok=false`。
3. 裁剪用的匿名对象写在方法内或私有静态 helper；不要改 Contracts。
4. 所有新工具加 `CancellationToken ct = default`（MCP SDK 会注入）。

### 5.2 加测试

新增 `tests/Baihua.Family.Tests/Services/Mcp/BaihuaStockMcpToolsTests.cs`：

- 复用 `FakeDbFactory<FamilyDbContext>`（见 `Baihua.Family.Tests.Learning`）与内存 SQLite（`DataSource=:memory:`，`EnsureCreated`）。
- 构造：
  ```csharp
  var portfolio = new StockPortfolioService(factory, null!, NullLogger<StockPortfolioService>.Instance);
  var shadow = new StockShadowService(factory, null!, NullLogger<StockShadowService>.Instance);
  var allocation = new StockAllocationService(factory, NullLogger<StockAllocationService>.Instance);
  var backtest = new StockBacktestService(factory, portfolio, null!, NullLogger<StockBacktestService>.Instance);
  var tools = new BaihuaStockTools(portfolio, null, backtest, shadow, allocation);
  ```
- 至少覆盖：
  - `TradePlan("")`：`ok=true`，`plan.notes` 含「没有给股票代码」。
  - `AiReview()` 空库：`ok=true`，`notes` 含「还没有 AI 建议记录」。
  - `Diagnostics()` 空库：`ok=true`，`holdingCount=0`。
  - `Backtest()` 空库：`ok=true`，`notes` 含「没有可回测」。
  - `Shadow()` 空库：`ok=true`，`holdingCount=0`。
  - `Allocation()` 空库：`ok=true`，`hasPolicy=false`，`risk="steady"`。
  - `Reconciliation()` 空库：`ok=true`，`diffCount=0`。
  - 错误路径：`TradePlan(null!)` 或非法参数不抛异常（按实际签名补）。
- 如果裁剪逻辑抽成 `internal static`，用 `InternalsVisibleTo` 直接测 `trades` 上限与 `nav` 被丢弃；否则通过真实数据构造（成本较高，可不做）。

### 5.3 构建与测试

```powershell
dotnet build services/BaiHua.slnx -c Release
dotnet test tests/Baihua.Family.Tests/Baihua.Family.Tests.csproj -c Release --no-build
```

要求：0 warning/0 error；测试全绿（当前基线 1793+，新增后应只增不减）。

### 5.4 部署（需用户确认）

```powershell
bh stop
bh build server
bh start
```

注意：`bh build` 是长操作；`bh stop` 会停掉 8788，WebUI 的股票页会短暂不可用。重启后 MCP `/mcp` 端点是新二进制。

### 5.5 冒烟（DSH 侧）

重启 DSH 或新建会话后，工具列表应出现：

- `mcp__baihua__baihua_stock_trade_plan`
- `mcp__baihua__baihua_stock_ai_review`
- `mcp__baihua__baihua_stock_diagnostics`
- `mcp__baihua__baihua_stock_backtest`
- （P1）`baihua_stock_shadow` / `baihua_stock_allocation` / `baihua_stock_reconciliation`

调用顺序建议：

1. `baihua_stock_portfolio` 拿代码；
2. `baihua_stock_trade_plan` 对 1 只票出计划，核对股数 × 价格 + 费用 ≤ 预算；
3. `baihua_stock_ai_review` 看有无样本；
4. `baihua_stock_diagnostics` 看 warn；
5. `baihua_stock_backtest` 用 1~2 只票、90 天，确认返回没有 `nav` 大数组、`trades` ≤ 30。

### 5.6 同步「百花股票」模式

实现并验证后，更新 `baihua-dsh-plugin/presets/baihua-stock.patch.yml` 的 persona：

- 在「第一步：读事实底座」加入 `baihua_stock_diagnostics`（先体检再分析）。
- 在「第二步：补市场与公司数据」后加入 `baihua_stock_ai_review`（看历史建议命中率）。
- 在「第六步：交易计划」优先调用 `baihua_stock_trade_plan`，不要手算。
- 在「反证」阶段可选 `baihua_stock_backtest`（用规则证据，不把回测当未来收益）。
- 同步聚合包 `dsh-plugins/presets/baihua-stock.patch.yml`（字节一致），再跑 `node scripts/preset-roster.mjs`。

---

## 6. 验收清单

- [ ] `dotnet build services/BaiHua.slnx -c Release` 0 error / 0 warning（至少无新增）。
- [ ] `dotnet test ... --no-build` 全绿，新增测试 ≥ 7 条。
- [ ] `bh build server` 成功；`bh start` 后 8788 健康。
- [ ] DSH 工具列表出现 P0 四个工具；调用返回 `ok:true`。
- [ ] `baihua_stock_backtest` 的返回体不含 `nav` 数组，`trades` ≤ 30 条。
- [ ] `baihua_stock_ai_review` 空样本返回 `notes` 而不是 `0%`。
- [ ] `baihua_stock_trade_plan` 的 `estCash ≤ budget`、`shares` 为整手、`riskPctOfAssets` 有值。
- [ ] 现有 9 个工具行为不变（回归调用 portfolio/advisor/valuation）。
- [ ] 股票 preset 名册仍 0 broken。

---

## 7. 风险与回滚

| 风险 | 处理 |
|---|---|
| 回测输出过大 | 强制裁剪 `nav`/`signals`/`trades`；响应加 `truncated` 标记 |
| 回测/交易计划首次慢 | 工具描述写明「可能需要数秒」；Service 已有 K 线缓存 |
| `diagnostics` 内部再次 `GetPortfolioAsync` | 只读、可接受；若慢，后续再抽「传 portfolio 进去」的重载，不在本次做 |
| 新增服务 DI 未注册 | `FamilyModule.cs` 已注册 `StockBacktestService` / `StockShadowService` / `StockAllocationService`；构造函数可选兜底 |
| MCP 工具列表未刷新 | 重启百花后重启 DSH 或新建会话；`mcp-baihua` 重连后刷新 |
| 回滚 | 这些是新增工具，不改现有签名；revert 提交 + `bh build server` + `bh start` 即可 |

---

## 8. 不在本次范围

- 规则调参（`GetRuleTuningAsync`）与逐日回放（`GetTradeReplayAsync`）：参数多、输出大，等 P0/P1 稳定后再评估。
- 分红/送股/配股/账户调拨等写工具：账本写入风险高，继续只在 WebUI 手工操作。
- 把 hithink 行情塞进 Baihua MCP：数据源归 DSH 侧，Baihua 保持自包含。
- 修改回测引擎/规则逻辑：本次只暴露结果，不改算法。
- 移动端/Contracts 变更：无。

---

## 9. 给实现会话的起始提示词

```text
读 docs/STOCK_MCP_ENHANCEMENT_PLAN.md，加载 baihua-coding 技能，按第 3/4/5 节实现 P0（trade_plan / ai_review / diagnostics / backtest），
补 7 条以上 MCP 工具测试，跑 dotnet build + dotnet test；不要改 Contracts，不要改回测引擎。
实现完成后先汇报 diff 与测试结果，部署（bh stop/build/start）前问我。
```
