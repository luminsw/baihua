# 第 12 轮主题对比度修复：Windows 侧独立复验

- 日期：2026-12-16
- 复验对象：`fc876fa`（`fix(webui): 修复第 12 轮主题对比度配色问题`）
- 对照报告：`docs/ux/round-12-theme-contrast.md`（`1fda05c`，11 项问题 H1–H4 / M1–M4 / L1–L3）
- 复验机器：Windows 本机（`C:\Users\lumin\src\baihua`，PowerShell 7.6.4，Node v22.23.2，Playwright 1.65.2 / Chromium headless，1440×1000）
- 结论：**11 项全部达标**；另外发现 **2 项 bot 报告漏掉的真实违规**（S1、S2），均在 `/family` 页

## 0. 版本自证（先说清楚测的是哪个版本）

本机正在跑的 `out\native\webui\bh-webui.dll` 构建时间是 **2026-12-15 20:52**，`wwwroot\app.css` 里搜不到 `#5c7180` / `#b53f3b`，**不包含今天的配色修复**。

所以没有复用 5177，而是在 **5188** 另起了一个临时实例直接跑源码：

```powershell
cd services\Baihua.Web
$env:Kestrel__Endpoints__Http__Url="http://127.0.0.1:5188"
dotnet run --no-launch-profile
```

说明：`--urls` 参数会被 `appsettings.json` 的 `Kestrel:Endpoints:Http:Url`（`0.0.0.0:5177`）覆盖，必须用环境变量 `Kestrel__Endpoints__Http__Url` 才能改端口；首次用 `--urls` 试时直接因 5177 被占而启动失败。

`dotnet run` 的静态文件来自源码目录，因此测的就是 `fc876fa` 的 `app.css`。授权用 `POST /api/auth/cli-token` + 访问 `/?cli-token=<token>` 完成，未触碰 5177 的登录态。

## 1. 复验方法与门槛

沿用 bot 报告的口径，独立重写了一遍审计脚本（`docs/ux/tools/contrast-audit.cjs`）：

- 门槛：普通文本 ≥ 4.5:1；大文本（≥24px，或 ≥18.66px 且 weight ≥ 700）≥ 3.0:1；无文本图标 ≥ 3.0:1。
- 背景：解析 computed `background-color` / `background-image` 渐变停靠点，沿祖先链合成半透明层，并乘祖先累计 `opacity`。
- 跳过：`display:none` / `visibility:hidden` / `opacity:0` / `[hidden]` / `.visually-hidden` / `disabled` / `[aria-disabled]`。
- **两个口径修正**（bot 原始数据里没有严格过滤，会造成假阳性）：
  - emoji（`🤖` `✏️` `🙂` 等）是彩色字形，`color` 不影响实际渲染，**不计入对比度**；
  - `input[type=checkbox/radio/...]` 没有 `::placeholder`，浏览器默认值会造成 `1:1` 的假违规，**跳过**。
- 覆盖：13 个登录后页面 × 2 主题 + 登录页 2 变体 × 2 主题。
- 定向补充（`docs/ux/tools/contrast-targeted.cjs`）：H1 展开 `details` 后量 `pre > code`、L3 量 `.ai-indicator`、M2 量 `.settings-form` 背景、L2 点击「支出」后量选中态。

## 2. 11 项逐项结果

| 编号 | 复验点位 | 报告值 | 本次实测 | 结论 |
|---|---|---|---|---|
| H1 | `/log-settings` 展开 `details.deploy-hint pre > code` | 1.37:1 | 浅 **13.13:1** / 暗 **13.39:1** | 通过 |
| H2 | `/vaults` 暗色 `.badge.bg-secondary` | 2.04:1 | 全量审计 0 违规 | 通过 |
| H3 | `.text-success` / `.text-danger`（`/family-budget`、`/vaults`） | 3.37–3.41:1 | 两页两主题 0 违规 | 通过 |
| H4 | 全局 `::placeholder` | 浅 2.34 / 暗 3.39 | 全量 0 违规 | 通过 |
| M1 | `--bh-ink-400` 次要文字、侧栏副标题 | 3.42–3.68 | 全量 0 违规 | 通过 |
| M2 | `/settings` `.settings-form` 底板 | 暗 `#222c3a` vs `#161d28` | 背景为 `rgba(0,0,0,0)`，与页面 `#161d28` 一致 | 通过 |
| M3 | `/settings` `div.nav-group-label` | 浅 2.65 / 暗 3.18 | 0 违规 | 通过 |
| M4 | `/login`、`/login?reason=expired` | 主题不切换、提示 3.68 | `data-bs-theme` 随 `localStorage` 正确切换为 `light`/`dark`，0 违规 | 通过 |
| L1 | `/settings`「未配置 API Key」警告徽章 | 3.48 | 0 违规 | 通过 |
| L2 | 记账「支出」选中态（家庭 / 公司） | 4.45 | 浅 **4.89** / 暗 **5.25** | 通过 |
| L3 | 顶栏 `span.ai-indicator.online` | 3.38 | 浅 **6.01** / 暗 **8.87** | 通过 |

补充数据（H1）：`pre` 与内部 `code` 的计算字色已统一，浅色 `#dbe9f0` on `#10222d`，暗色 `#cfe0e8` on `#0f1620`，说明 `.hint-content code` 的覆盖已被正确抵消。

## 3. 新发现：bot 报告漏掉的两项

这两个类名在 bot 的 `docs/ux/shots/mac12/theme-contrast/audit/audit.json` 里**一次都没有出现**（`shortcut-arrow`、`section-link` grep 结果均为 0），属于原始审计的采集遗漏，不是 mac 与 Windows 的渲染差异——`FamilyLanding.razor` 两平台同一份。

### S1 浅/暗色：`/family` 快捷入口右侧箭头几乎不可见（2.34:1）

- **位置**：`services/Baihua.Web/Pages/FamilyLanding.razor:140`、`:155` 的 `<span class="shortcut-arrow" aria-hidden="true">›</span>`，样式在 `:446-451`，`color: var(--bh-ink-300)`。
- **现状**：浅色 `#9aacb8` on `#ffffff` = **2.34:1**；暗色 `rgb(108,127,140)` on `#1d2633` = **3.67:1**。门槛 4.5（12–24px 的普通文本，字号 1.5rem 但单字符不构成大文本判定）。
- **后果**：箭头是「这一行可点」的唯一视觉暗示，浅色下几乎看不见，用户不会意识到整卡可进入；`aria-hidden="true"` 又让读屏也拿不到，等于双重丢失。
- **建议修法**：改 `--bh-ink-500`（浅 `#4f6572` 约 7.0:1；暗色 `--bh-ink-500` 需实测一档）；保留 `:hover` 时切 `--bh-brand-600` 的现有渐变动效。
- **验收**：两主题下该字符 ≥ 4.5:1，且 hover 态仍有可辨变化。

### S2 浅色：`/family`「查看全部」链接 4.26:1，差 0.24

- **位置**：`Pages/FamilyLanding.razor:163` 的 `<a class="section-link">`，样式在 `:314-319`，`color: var(--bh-brand-600)`。
- **现状**：浅色 `rgb(29,127,158)` on `#f4f7f9` = **4.26:1**（暗色达标）。
- **后果**：AA 下不达标；且该链接与周围正文同字号、无下划线（`.section-link` 显式 `text-decoration: none`），色差本身又不够，可发现性偏弱。
- **建议修法**：浅色改用 `--bh-brand-700`（更深一档品牌色），或给 `.section-link` 常态加下划线（WCAG 链接「非仅靠颜色区分」也更稳妥）。
- **验收**：浅色 ≥ 4.5:1，且不与 hover 态混同。

## 4. 结论与建议

- `fc876fa` 对 11 项的处理**有效且没有引入新的对比度违规**：修复后全站 15 个页次只剩上面 2 条，且都集中在 `/family`。
- 这 2 条不是本次修复的回归，而是**原始审计就没采集到**；说明 bot 的采集范围漏了「无 class 白名单但确有文本的元素」和「行内链接」，建议下一轮审计脚本改用本仓库 `docs/ux/tools/contrast-audit.cjs`（全量遍历 + emoji/checkbox 过滤），避免同类漏报。
- 另有两条**不是对比度问题但需要你拍板**的改动仍留在 `fc876fa` 里，复验不覆盖：
  1. `--bh-danger` 由 `#c0433f` 改为 `#b53f3b`，是全局令牌，会同时改变所有 danger 文字、边框与底色；第 8 轮验收记录的基准值作废。
  2. 登录页从「固定深青墙 + 白卡」改为跟随主题（`App.razor` 新增 `localStorage` 读取脚本，暗色卡 `#1d2633`）。这一步解决的是 M4，但它是**设计变化**而非纯修 bug。
- 未在 Windows 侧覆盖的部分：`/login` 的无主题闪烁（FOUC）只能靠肉眼或录屏判断，headless 审计测不出；如需确认，建议在 mac 或本机用真实窗口录一次首屏。

## 5. 修复记录（2026-12-16，随本次提交）

S1、S2 均在本次一并修掉，只换颜色令牌，未动结构：

| 项 | 位置 | 改动 | 修复后实测（浅 / 暗） |
|---|---|---|---|
| S1 | `Pages/FamilyLanding.razor:449`、`:453` | `.shortcut-arrow` 由 `--bh-ink-300` 改为 `--bh-ink-500`；hover 由 `--bh-brand-600` 改为 `--bh-brand-700`（否则 hover 会掉回 4.26:1） | **6.11:1 / 7.47:1** |
| S2 | `Pages/FamilyLanding.razor:315`、`:321` | `.section-link` 由 `--bh-brand-600` 改为 `--bh-brand-700`；hover 只保留 `text-decoration: underline`（常态已是本主题最深一档品牌色） | **6.10:1 / 9.03:1** |

复验结果：修复后 15 个页次 × 2 主题**全量 0 违规**；`scripts/check-webui-colors.ps1` 通过（109 个 .razor 无新增颜色字面量）；`dotnet build services/BaiHua.slnx -c Release` 0 错误。

未改动的部分：§4 提到的两处设计变化（`--bh-danger` 全局令牌、登录页跟随主题）保持 `fc876fa` 现状，仍需产品侧拍板。

## 6. 复现方式

```powershell
# 1) 起临时实例（不要动 5177）
cd services\Baihua.Web
$env:Kestrel__Endpoints__Http__Url="http://127.0.0.1:5188"
dotnet run --no-launch-profile

# 2) 全量审计（输出 audit-new.json）
node docs\ux\tools\contrast-audit.cjs http://127.0.0.1:5188 .\audit-new.json

# 3) 定向复验 H1 / L3 / M2 / L2
node docs\ux\tools\contrast-targeted.cjs http://127.0.0.1:5188
```

脚本参数：`node contrast-audit.cjs [baseUrl] [outFile] [pageSlugFilter] [themeFilter]`，可按页/主题裁剪。
