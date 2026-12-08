# 股票模块 V2 设计（持仓为地基，选股可回测）

> 状态：设计稿（待评审）　日期：2026-12-08
> 范围：`Baihua.Modules.Family` 的 Stock 子模块 + `Baihua.Web` 的 `/stock-advisor` 页面
> 结论先行：当前模块是"一次性 AI 推荐"，不是"投资工具"。V2 要把**持仓账本**放在地基上，把**选股计算**从 LLM 手里拿回来，AI 只做解释。

---

## 一、现状审计（带证据）

| # | 问题 | 证据 | 后果 |
|---|---|---|---|
| 1 | 候选池只有 80 只龙头，硬编码在代码里 | `StockAdvisorService.cs:60-122` | 全 A 5000+ 只覆盖不到 2%，"选股"实际是"从 80 只里挑 10 只" |
| 2 | 决策全交给 LLM，输入只有一行行情 | `StockAdvisorService.cs:303-330` | 喂给模型的是 现价/涨跌/换手/PE/PB/市值，没有 ROE、净利润、股息、历史分位；输出 0-100 分是模型编的，不可复现、不可回测 |
| 3 | 完全没有持仓持久化 | `StockEvaluationRequest` 只有 `Code`（`StockDtos.cs:52-59`），`EvaluateHoldingAsync(code)` | 不知道成本价、数量、买入日期、仓位占比 → 算不出盈亏、减仓、组合风险 |
| 4 | 卖出判断只看 30 天 K 线 | `StockAdvisorService.cs:400` `FetchKlineAsync(code, 30, ct)` | 中长期持仓（你 5 万那套）用 30 天数据判断，等于没有依据 |
| 5 | 无成本模型 | 全文无佣金/印花税/整手 | 池里有茅台（一手 15.07 万），对 5 万账户是无效建议 |
| 6 | 无历史快照 | `QuoteCacheTtl=30s` 只在内存缓存，不落库 | 没有"时点数据"就永远做不了回测，只能永远拍脑袋 |
| 7 | 缓存 key 不含模型 | `StockAdvisorService.cs:274` 只有 strategy/industry/horizon/prompt | 换模型仍命中旧结果，容易误判"模型变强了" |
| 8 | `ToSecId` 只判 6 开头 | `StockAdvisorService.cs:124` | 北交所 8xx/4xx、ETF、指数全被当成深市，接口静默返回空 |

一句话：**它现在是"AI 荐股展示页"，不是"能管理自己钱的功能"。** 你说的"输入持仓的入口"不是加个表单，而是缺了一整层账本。

---

## 二、V2 的五层结构

```
L0 数据层   行情 / 财报 / 快照落库（带时点）
L1 标的池   全 A + 可交易过滤（ST、次新、流动性、整手门槛）
L2 筛选层   规则 + 打分（纯函数，可复现，可回测）   ← 核心
L3 组合层   持仓 / 成本 / 权重 / 风险 / 再平衡
L4 解释层   AI 只解释、只总结，不改排序
L5 审计层   交易日志 / 回测 / 样本外验证
```

### 设计原则（三条硬约束）

1. **能算的不许让模型猜。** PE、PB、ROE、股息率、分位、盈亏——全部程序算。模型只回答"为什么它被选出来"和"这份财报在说什么"。
2. **没有时点就没有回测。** 每个交易日把筛选结果和输入快照一起落库，否则永远无法回答"这套规则去年管不管用"。
3. **先定卖出，再定买入。** 规则要能双向执行，否则买入条件不可用。

---

## 三、数据模型（SQLite，走现有 `FamilyDbContext` 自动建表）

`DatabaseInitializer` 会用 EF 的 `GenerateCreateScript` 补建缺失表（`DatabaseInitializer.cs:160-190`），所以**只需加实体 + DbSet + OnModelCreating 配置，不用写迁移脚本**。

```csharp
// Baihua.Data/Entities/Family/StockEntities.cs

/// 持仓（一条 = 一个标的的合并仓位）
public class StockHolding
{
    public int Id { get; set; }
    public string Code { get; set; } = "";        // 600036
    public string Name { get; set; } = "";        // 招商银行（录入时自动带出）
    public decimal Shares { get; set; }           // 股数（整手）
    public decimal CostPrice { get; set; }        // 摊薄成本（含费用）
    public DateTime OpenDate { get; set; }        // 建仓日
    public string Account { get; set; } = "";     // 多账户预留：招行/华泰…
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// 交易流水（FIFO 算成本，也用于事后归因）
public class StockTrade
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Side { get; set; } = "buy";     // buy / sell / dividend
    public decimal Shares { get; set; }
    public decimal Price { get; set; }
    public decimal Fee { get; set; }              // 佣金+印花+过户，落库便于算真实收益
    public DateTime TradeDate { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// 自选 / 观察池（区别于持仓，用来跟踪"想买还没买"）
public class StockWatch
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime AddedAt { get; set; }
}

/// 每日快照（回测的唯一燃料）
public class StockQuoteSnapshot
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public DateTime TradeDate { get; set; }       // 交易日（不是抓取时间）
    public decimal Close { get; set; }
    public decimal PeTtm { get; set; }
    public decimal Pb { get; set; }
    public decimal DividendYield { get; set; }
    public decimal RoeTtm { get; set; }
    public decimal MarketCapYi { get; set; }
    public decimal AmountYi { get; set; }
    public string Source { get; set; } = "eastmoney";
    public DateTime CapturedAt { get; set; }
}

/// 筛选运行记录（规则 + 结果一起存，用于复盘"当时为什么选了它"）
public class StockScreenRun
{
    public int Id { get; set; }
    public DateTime AsOf { get; set; }
    public string PresetKey { get; set; } = "";   // value / dividend / quality / custom
    public string RulesJson { get; set; } = "{}";
    public string ResultJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; }
}
```

索引：`StockHolding(Code)` 唯一；`StockQuoteSnapshot(Code, TradeDate)` 唯一；`StockTrade(Code, TradeDate)`。

---

## 四、评分公式（确定性，可复现）

四因子合成，权重按"你的实际约束"（不能追高、要分红、能拿住）定：

\[
\text{Total} = 0.40Q + 0.35V + 0.15D + 0.10M - P
\]

| 因子 | 计算 | 映射 |
|---|---|---|
| **Q 质量** | 5 年 ROE 中位数、ROE 稳定性 \(1-\sigma/\mu\)、扣非/归母 | \(Q=100(0.6\hat{R}+0.3S+0.1C)\)，ROE 5%→0 分、25%→100 分 |
| **V 估值** | 盈利收益率 \(Y=ROE/PB=1/PE\) 的 5 年分位 | \(V=100(1-\text{pct}(Y))\)，分位越低（越便宜）分越高 |
| **D 股息** | \(Y_d = \text{股息率}/\text{10Y国债}\) | 比值 1.0→50 分、2.0→100 分，上限 100 |
| **M 动量** | 250 日收益相对行业中位数 | clamp 0–100，权重最低，只做"别接刀" |
| **P 惩罚** | 权益乘数 > 行业 80 分位 −10；近 4 季 ROE 同比降 >30% −10；成交额 <1 亿 −20 | 直接扣分 |

**为什么不给 M 更高权重**：你前面几轮要的是 3–5 年能拿住的票，动量在 A 股 1 年维度 IC 不稳定，给 10% 只当刹车用。

**仓位建议**（不是"买信号"）：

\[
w_i = \min\left(\tfrac{1}{3},\ \frac{0.02}{\sigma_i}\right)
\]

\(\sigma_i\) 为年化波动率；5 万账户取整到 1 万元一档，现金留 20%。

**卖出规则（必须先于买入落地）**：

```
S1 止损复核：现价 < 成本 × 0.85        → 强制复核（不自动卖，弹出体检报告）
S2 质量破位：ROE 连续 2 季同比降 >30%   → 减半
S3 估值过热：V 分位 > 80%              → 减半
S4 时间：持有 24 个月且跑输沪深300 >20pct → 换仓候选
S5 再平衡：单票权重 > 40%              → 减回 1/3
```

---

## 五、API 契约（`/api/stock` 下新增，保持现有风格）

```
GET  /api/stock/quotes?codes=600036,000858
     复用现有 FetchQuotesAsync（30s 缓存不变）

GET  /api/stock/portfolio
     → [{ code, name, shares, costPrice, price, marketValue,
          pnl, pnlPct, weight, score, action, alerts[] }]
     action 由规则算（hold/review/reduce），不再由 AI 决定

POST /api/stock/portfolio/holdings      { code, shares, costPrice, openDate, account, note }
PUT  /api/stock/portfolio/holdings/{id}
DELETE /api/stock/portfolio/holdings/{id}

GET  /api/stock/portfolio/risk
     → { totalValue, cashRatio, top1Weight, industryExposure[], hhi, volEst }

GET  /api/stock/screen?preset=value&limit=20&asOf=2026-12-08
     → { funnel:{universe, liquid, quality, valued, final}, items:[{code,name,total,q,v,d,m,p,reasons[]}] }

GET  /api/stock/screen/presets
POST /api/stock/explain   { codes[], asOf }   → AI 逐只解释（禁止改变排序/新增标的）

GET  /api/stock/quote/{code}/history?days=250
POST /api/stock/backtest  { preset, from, to, costModel }
```

兼容：现有 `/recommendations`、`/industries`、`/evaluate` 保留，页面 tab 收敛后逐步下线。

---

## 六、UI 改造（`/stock-advisor` 一页变三 tab）

### Tab 1 持仓（你点名要的入口）

```
[+ 录入持仓]  →  弹层：
   代码 [600036 ▸]（输入 6 位自动查询并带出名称/现价/一手金额）
   数量 [100] 股   成本 [42.30] 元   日期 [2026-12-08]   账户 [招行]
   ⚠ 校验：数量须为 100 整数倍；金额 < 1 万时提示"佣金 5 元最低收费，摊薄成本约 0.05%"
```

列表字段：`名称/代码 | 数量 | 成本 | 现价 | 浮盈(额/%) | 权重 | 体检结论`，行展开显示：
- 成本线、止损线（成本 ×0.85）
- 四因子分解条（Q/V/D/M）
- 触发的规则（S1–S5 命中哪条）
- "AI 解读"折叠区（L4，只解释不改结论）

### Tab 2 选股

顶部一条**漏斗可视化**：`全A 5400 → 可交易 1500 → 质量 280 → 估值 65 → 入选 5`。
每只票展示 `Q/V/D/M` 四根小条 + 总分，点开看每项原始值和计算过程（可审计）。
AI 解释固定在最底部折叠区，避免"AI 说的"盖过"算出来的"。

### Tab 3 研究

单票页：K 线（250 日）+ 估值分位带（PE/PB 5 年）+ 股息历史 + 财报摘要。数据都来自 L0，不调模型。

### 本地化

新增 key 统一前缀 `Stock2_*` 写进 `SharedResources.resx`（当前 61 个 `Stock_*`，别复用旧 key，避免语义漂移）。

---

## 七、数据获取要点（含待验证项）

| 数据 | 来源 | 状态 |
|---|---|---|
| 实时行情（价/涨跌/换手/PE/PB/市值/成交额） | 现有 `push2.eastmoney.com/api/qt/ulist.np/get`，字段 f2,f3,f6,f8,f9,f12,f14,f20,f23 | ✅ 已在用 |
| 全 A 列表（用于 universe） | `push2.eastmoney.com/api/qt/clist/get`，`fs=m:0+t:6,m:0+t:80,m:1+t:2,m:1+t:23`，分页 pz=100 | ⚠ 待验证字段与限流 |
| 日 K（前复权） | 现有 `push2his...kline/get`（`fqt=1`） | ✅ 已在用 |
| ROE / 净利润 / 股息 | `datacenter-web.eastmoney.com` 财报接口（`RPT_LICO_FN_CPD` 一类） | ⚠ 待验证具体 reportName |
| 10Y 国债收益率 | 东财债券行情或中债 | ⚠ 待接 |
| 行业分类 | clist 的 `f100` 字段 或 申万映射表 | ⚠ 待验证 |

> 三条待验证项必须先用一次性脚本打通并落 3 天样例数据，再写进服务——**不要先写代码后验证接口**，这是这个模块上一版最大的教训。

**必改的小 bug**：

```csharp
// StockAdvisorService.cs:124 —— 现在只判 6 开头
private static string ToSecId(string code) => code switch
{
    var c when c.StartsWith("6") => "1." + c,          // 沪市主板
    var c when c.StartsWith("9") => "1." + c,          // B 股
    var c when c.StartsWith("5") => "1." + c,          // 沪市 ETF
    var c when c.StartsWith("0") || c.StartsWith("3") => "0." + c,  // 深市/创业板
    var c when c.StartsWith("1") => "0." + c,          // 深市 ETF
    var c when c.StartsWith("8") || c.StartsWith("4") => "0." + c,  // 北交所（需另校验）
    _ => "1." + code
};
```

并在 `FetchQuotesCoreAsync` 里对返回空 `diff` 的情况记 Warn（现在静默失败，`HasData=false` 直接丢弃，排查时无从下手）。

---

## 八、实施分期与验收

### P1 持仓账本（1–2 天，先做这个）

- 实体 + DbSet + Controller（CRUD）+ `GET /portfolio`（实时行情 + 盈亏 + 权重）
- 页面 Tab 1（录入弹层 + 列表）
- **验收**：录入 3 笔（含一笔卖出流水），刷新后浮盈与手工计算误差 < 0.01 元；数量非 100 倍数被拦；金额 <1 万提示最低佣金

### P2 落库 + 确定性筛选（3–5 天）

- `StockQuoteSnapshot` 每日 15:35 落库（HostedService 或手动 `/api/stock/snapshot`）
- universe 拉取 + 质量/估值两段筛选 + 打分
- 页面 Tab 2（漏斗 + 因子分解）
- **验收**：任选 5 个历史交易日，用当日快照跑出的 Top5 与当日再跑一次**完全一致**（可复现）；漏斗每层数量打印在日志

### P3 卖出规则 + AI 降级为解释（1 周）

- S1–S5 规则引擎 + 体检报告
- `POST /explain`：只解释，输出里带 `"canModifyRanking": false`
- **验收**：把 AI 关掉（无 provider），持仓页与筛选页仍能完整出结论——**证明选股不依赖模型**

### P4 回测（1–2 周，可选）

- `backtest` 命令：复用 P2 的纯函数，按日调仓，扣佣金/印花/整手/滑点
- **验收**：2018–2025 全样本 + 2023–2025 样本外，样本外年化与全样本偏离 < 30%（超了就是过拟合）

---

## 九、风险与取舍

| 风险 | 说明 | 对策 |
|---|---|---|
| 数据接口变动 | 东财免费接口无 SLA，字段随时改 | Provider 抽象成接口 + 契约测试（每天 1 次） |
| 合规表述 | "AI 荐股"在家庭场景尚可，扩散即风险 | 所有输出强制带"仅供学习，不构成投资建议"，且不给"必买"字样 |
| 过度工程 | 5 万本金做因子库是浪费 | 因子只保留 4 个；回测只做月频；不做分钟级 |
| 回测自欺 | 用当日 PE/PB 回测历史（幸存者 + 未来函数） | 只允许用 `StockQuoteSnapshot` 落库数据回测，禁止用"当前接口 + 历史价格"拼接 |
| 单人维护 | 模块复杂度上升后你一个人扛 | 所有规则集中在 `ScreenRules` 一个类里，加规则只改一处 |

---

## 十、和"5 万本金"的对应关系

| 你的约束 | 落到系统里 |
|---|---|
| 3–5 个持仓 | `w_i ≥ 1 万` 校验，超过 5 只时给警告 |
| 单票 ≤ 1/3 | `risk` 接口的 `top1Weight` 告警 |
| 现金 20% | 组合页显示 `cashRatio`，低于 20% 提示 |
| 佣金 5 元最低 | 录入时校验单笔金额，<1 万标黄 |
| 不做波段 | 默认 preset 为 `value`（低换手），`technical` 只做研究 tab |
| 只做 A 股 | universe 硬编码排除 ETF/北交（先求稳，后放开） |

---

## 附：最早该写的一个类

```csharp
// ScreenRules.cs —— 全部规则集中于此，纯函数，无 IO，无 AI
public static class ScreenRules
{
    public static ScreenItem Score(StockFundamentals f, StockQuote q, MarketContext m)
    {
        var q1 = Normalize(f.RoeMedian5y, 0.05m, 0.25m);          // 质量
        var s1 = 1m - Clamp(f.RoeStdDivMean, 0m, 1m);
        var c1 = f.DeductedRatio >= 0.8m ? 1m : f.DeductedRatio;
        var Q = 100m * (0.6m * q1 + 0.3m * s1 + 0.1m * c1);

        var y = f.RoeTtm / q.Pb;                                    // 盈利收益率
        var V = 100m * (1m - PercentileRank(f.YieldHistory5y, y));

        var D = Clamp(50m * (f.DividendYield / m.TenYearBondYield), 0m, 100m);
        var M = 100m * PercentileRank(m.SectorMomentum, f.Momentum250d);

        var penalty = (f.EquityMultiplier > m.SectorEmP80 ? 10m : 0m)
                    + (f.RoeYoyDrop4q > 0.3m ? 10m : 0m)
                    + (q.AmountYi < 1m ? 20m : 0m);

        var total = 0.40m * Q + 0.35m * V + 0.15m * D + 0.10m * M - penalty;
        return new ScreenItem(f.Code, f.Name, total, Q, V, D, M, penalty);
    }
}
```

写完这个类，再写 IO、再写页面——顺序反了就会重演"AI 直接给 10 只票"的老路。
