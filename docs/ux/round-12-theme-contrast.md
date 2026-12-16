# 第 12 轮：百花 UI 浅色 / 暗色主题对比度检查

- 日期：2026-12-16
- 检查版本：`HEAD 008351a`（`docs(ux): 第 12 轮任务书（断线提示、草稿、tab 落点、金额精度、运维杂活）`）
- 运行镜像：`bh status --json` 显示 server / webui `imageCommit=c6d25a7`；`008351a` 相对 `c6d25a7` 仅多 `docs/ux/` 文档与截图，无源码 / 样式差异，检查结果对 HEAD 有效
- 机器 / 环境：Mac mini（Mac18,5 / Apple M6 / 16GB），macOS 27.2.1，Node.js v24.22.1；WebUI `http://127.0.0.1:5177`（Blazor Server），后端 `http://127.0.0.1:8788`
- 主题：浅色（light，默认）与暗色（dark），通过 `localStorage['webui-theme']` 切换
- 性质：**只检查、只记录，未修改任何源码**。本轮产物只有本报告、38 张截图与审计数据

## 0. 结论速览

共归并出 **11 项问题**：高优先级 4 项、中优先级 4 项、低优先级 3 项。

| 编号 | 优先级 | 主题 | 位置 | 关键数值 |
|---|---|---|---|---|
| H1 | 高 | 浅色 | `/log-settings` 展开的 Docker 部署命令 `pre > code` | `#1e3a4c` on `#10222d` = **1.37:1** |
| H2 | 高 | 暗色 | `/vaults` 行业徽章 `.badge.bg-secondary` | `#ffffff` on `#a7b8c3` = **2.04:1** |
| H3 | 高 | 暗色 | `/family-budget`、`/vaults` 的 Bootstrap `.text-success/.text-danger` | 3.37–3.41:1 |
| H4 | 高 | 浅色 / 暗色 | 全局表单 `::placeholder`（每主题 20 处） | 浅色 **2.34:1**，暗色 **3.39:1** |
| M1 | 中 | 浅色为主 | 全局次要文字 `--bh-ink-400` 及侧栏副标题 | 3.42–3.68:1（暗色侧栏副标题 4.40:1） |
| M2 | 中 | 暗色 | `/settings` `.settings-form` 被误套 `--bh-surface-2` 底板 | `#222c3a` vs 页面 `#161d28` |
| M3 | 中 | 浅色 / 暗色 | `/settings` 侧栏分组标题 `div.nav-group-label` | 浅 **2.65:1** / 暗 **3.18:1** |
| M4 | 中 | 浅色 / 暗色 | `/login`、`/login?reason=expired` 不随主题切换，提示文字偏淡 | `#738898` on `#fff` = **3.68:1** |
| L1 | 低 | 浅色 | `/settings`「未配置 API Key」警告徽章 | `#b3761b` on `#fdf4e3` = **3.48:1** |
| L2 | 低 | 浅色 | 家庭记账 / 公司记账「支出」选中态危险色 | `#c0433f` on `#fbeceb` = **4.45:1** |
| L3 | 低 | 浅色 | 顶栏模型在线状态点 `span.ai-indicator.online` | `#2f8f5b` on `#dceef5` = **3.38:1**（按图形门槛 3.0 合格） |

> 自动审计原始违规共 **148 条页次级**（13 个登录后页面 × 2 主题共 89 + 47 条，登录页 4 个页次共 12 条），其中包含每页重复出现的全局项（顶栏副标题、侧栏副标题、placeholder 等）；上表为按根因归并后的问题清单。

## 1. 检查范围与版本

### 1.1 覆盖页面

登录后页面 13 个（浅色 / 暗色各 1 次），授权 / 登录页 2 个变体（未登录全新上下文，浅色 / 暗色各 1 次）：

| 页面 | URL | 截图 slug | 每主题检查元素数 | 违规条数（浅 / 暗） |
|---|---|---|---:|---:|
| 首页 | `/` | `home` | 83 | 5 / 1 |
| 家庭首页 | `/family` | `family` | 50 | 4 / 1 |
| 知识库浏览 | `/browse` | `browse` | 52 | 6 / 1 |
| 知识库管理 | `/vaults` | `vaults` | 81 | 4 / 5 |
| 家庭记账 | `/family-budget` | `family-budget` | 106 | 7 / 11 |
| 公司记账-流水 | `/company-accounting?tab=ledger` | `company-ledger` | 164 | 11 / 5 |
| 公司记账-账户 | `/company-accounting?tab=accounts` | `company-accounts` | 90 | 4 / 1 |
| 公司记账-分类 | `/company-accounting?tab=categories` | `company-categories` | 126 | 5 / 2 |
| 公司记账-发票 | `/company-accounting?tab=invoices` | `company-invoices` | 138 | 14 / 10 |
| 公司记账-税费估算 | `/company-accounting?tab=tax` | `company-tax` | 132 | 4 / 1 |
| 公司记账-导入流水 | `/company-accounting?tab=import` | `company-import` | 77 | 4 / 1 |
| AI 配置 | `/settings` | `settings` | 55 | 10 / 4 |
| 日志配置 | `/log-settings` | `log-settings` | 60 | 11 / 4 |
| 授权访问页 | `/login` | `login` | 11 | 3 / 3 |
| 授权访问页（过期提示） | `/login?reason=expired` | `login-expired` | 13 | 3 / 3 |

- 13 个登录后页面的主题属性 `document.documentElement[data-bs-theme]` 分别为 `light` / `dark`，与设置一致。
- `/login` 的两个变体无主题初始化脚本，`data-bs-theme` 始终为空（详见 M4）。
- 默认折叠的 `details` 区域（日志配置的 Docker 命令、首页的「花记设备与手机扫码配对」）另用补充探针展开后复核，见 `expanded/` 下 8 张截图。

### 1.2 主题切换方式

- 每个主题新建 Playwright context，通过 `addInitScript` 写入 `localStorage['webui-theme'] = 'light' | 'dark'`，页面加载后由 `MainLayout` 的内联脚本写入 `data-bs-theme`。
- 先经 `POST /api/auth/cli-token` 取一次性令牌并访问 `/?cli-token=<redacted>` 完成授权，保存 `storageState` 复用于后续页面；登录页用未带任何 cookie 的全新 context 访问。令牌值与认证状态不写入本报告或仓库。

### 1.3 检查方法与门槛口径

- 工具：Playwright Chromium headless，viewport 1440×1000。
- 流程：逐页 `goto` → 等待 `.sidebar` → `networkidle` → 等待 1300ms 让页面稳定 → DOM 元数据采集 + 自动对比度审计 → `fullPage: true, animations: 'disabled'` 整页截图。
- 自动审计覆盖：所有可见的直接文本节点、无文本的 Bootstrap 图标（`i/span[class*="bi-"]`）、`input/textarea::placeholder`、`select` 当前项文字。跳过 `display:none` / `visibility:hidden` / `opacity:0` / `[hidden]` / `.visually-hidden` 等不可见元素，以及 `disabled` / `aria-disabled="true"` / `.disabled` 表单与按钮。
- 背景合成：解析 computed `color` / `backgroundColor`（支持 `rgb()`、`rgba()`、`color(srgb ...)`），沿祖先链合成半透明背景直至不透明层，并乘以祖先累计 `opacity`；渐变背景取所有颜色停靠点中最差的一个对比度。
- 门槛（WCAG 2.1 AA）：
  - 普通文本：**≥ 4.5:1**
  - 大文本（`font-size ≥ 24px`，或 `font-size ≥ 18.66px` 且 `font-weight ≥ 700`）：**≥ 3.0:1**
  - 图标 / 图形元素（无文本的 bootstrap icon、状态点等）：**≥ 3.0:1**
- 说明：
  - 自动审计把 `●` 等直接文本按普通文本 4.5:1 判定，因此「模型在线状态点」被计入；按图形 3.0:1 它是合格的，单独列为 L3。
  - 折叠区域中的 DOM 仍会被自动审计算入；本轮用补充探针真实点击展开后量测并截图，避免把默认不可见的问题误判为显性问题（H1、M1 中的 `th` / `qr-tab`）。
  - 日志配置的 3 个输入框当前已有默认值，整页截图中不显示 placeholder；审计按 `::placeholder` 计算样式直接取值，清空后同样受影响。
  - 对比度按 WCAG 相对亮度公式计算；审计原始数据见 `docs/ux/shots/mac12/theme-contrast/audit/audit.json`。

## 2. 全量问题清单

> 下文所有截图引用均给出仓内相对路径；`docs/ux/shots/mac12/theme-contrast/full/` 为整页截图（30 张），`expanded/` 为展开补充截图（8 张）。

### 高优先级

#### H1 浅色：日志配置页展开「Docker 部署命令」后深底深字（1.37:1）

- **位置**：`/log-settings` 折叠区 `details.deploy-hint` 内的 `pre > code`（`services/Baihua.Web/Pages/LogSettings.razor:74-79`）。冲突样式：`LogSettings.razor:331` 的 `.hint-content code { color: var(--bh-ink-700); }` 覆盖了 `LogSettings.razor:434-441` 中 `.log-settings-page pre { background: var(--bh-code-bg); color: var(--bh-code-fg); }` 的字色。
- **现象**：默认折叠；展开后 `pre` 背景为 `#10222d`（`--bh-code-bg`），`pre` 自身 `color` 是 `#dbe9f0`（`--bh-code-fg`，正常），但内部 `code` 计算字色为 `#1e3a4c`（`--bh-ink-700`），对比度 **1.37:1**，远低于 4.5:1。命令文本为 `cd docker` 与 `docker compose -f docker-compose.observability.yml up -d`。暗色正常：`#d7e2e9` on `#0f1620`。
- **后果**：浅色下点开部署提示后，两行命令几乎与深色底融为一体，难以阅读或核对；只在「浅色 + 手动展开」时触发。
- **建议**：让代码块内 `code` 继承 `pre` 的代码字色，例如增加 `.hint-content pre code { color: var(--bh-code-fg); }`（或 `color: inherit;`），并把 `.hint-content code` 的内联代码颜色规则限定为 `code:not(pre code)`；暗色无需改动，修后浅 / 暗两主题展开复核。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/expanded/light__log-settings-docker-open-el.png`（展开后元素近景）
  - `docs/ux/shots/mac12/theme-contrast/expanded/light__log-settings-docker-open.png`（展开后整页）
  - 对照暗色：`docs/ux/shots/mac12/theme-contrast/expanded/dark__log-settings-docker-open-el.png`、`docs/ux/shots/mac12/theme-contrast/expanded/dark__log-settings-docker-open.png`

#### H2 暗色：知识库管理页行业徽章白字浅底（2.04:1）

- **位置**：暗色 `/vaults` 表格行业列的 `span.badge.bg-secondary`（“计算机”“中医”；`services/Baihua.Web/Components/Pages/Vaults.razor:218`）。暗色令牌 `app.css:2126` 设 `--bs-secondary-rgb: 167, 184, 195`，Bootstrap `.bg-secondary` 随之变成浅底 `#a7b8c3`，而徽章文字仍为 `#fff`。
- **现象**：`#ffffff` on `#a7b8c3` = **2.04:1**，低于 4.5:1。浅色为 `#ffffff` on `#4f6572` 正常；`/browse` 页有独立的 `.badge.bg-secondary` 暗色覆盖（`#a7b8c3` 文字 on `#273241` 底），未受影响。
- **后果**：暗色下行业标签几乎不可辨认，知识库列表里无法快速识别行业分类。
- **建议**：暗色下为 `.badge.bg-secondary` 提供深底浅字覆盖（例如背景 `var(--bh-surface-3)`、文字 `var(--bh-ink-500)`），或给 `Vaults.razor` 的行业徽章补与 `/browse` 同款的暗色专用类；不要继续用浅色 secondary 作为白字底色。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/dark__vaults.png`
  - 对照：`docs/ux/shots/mac12/theme-contrast/full/light__vaults.png`、`docs/ux/shots/mac12/theme-contrast/full/dark__browse.png`

#### H3 暗色：家庭记账 / 知识库管理使用 Bootstrap 语义色文字偏暗（3.37–3.41:1）

- **位置**：暗色 `/family-budget` 与 `/vaults` 中直接套用 Bootstrap 默认 `.text-success` / `.text-danger` 的文字（`services/Baihua.Web/Pages/FamilyBudget.razor:36,44,132-133,194` 及明细行金额；`services/Baihua.Web/Components/Pages/Vaults.razor:103` 的 `✅ 路径存在`）。
- **现象**：
  - `/family-budget` 明细行金额：收入 `+ 5,000.00`（`span.fw-bold.text-success`）`#198754` on `#212529` = **3.40:1**；支出 `- 0.01`、`- 5.67`、`- 23.45`、`- 12.34`、`- 128.50`（`span.fw-bold.text-danger`）`#dc3545` on `#212529` = **3.41:1**。
  - `/family-budget` 汇总区：“全部记录累计”里的 `5,000.00`（`b.text-success`）与 `169.97`（`b.text-danger`）均为 `#198754` / `#dc3545` on `#1d2633` = **3.37:1**。
  - `/vaults` 顶部状态：“✅ 路径存在”（`span.text-success`）`#198754` on `#1d2633` = **3.37:1**。
  - 浅色下相同元素未违规；暗色下 Bootstrap 默认语义色未映射到暗色 `--bh-success` / `--bh-danger` 令牌。
- **后果**：暗色下收支金额、状态提示比周围正文明显更暗、不醒目；明细金额按正文 4.5:1 不达标；汇总区 24px 大号数字按大字号 3.0:1 勉强通过但整体偏暗。
- **建议**：在 `[data-bs-theme="dark"]` 中把 `.text-success` / `.text-danger` 覆盖为暗色语义令牌（`var(--bh-success)` / `var(--bh-danger)`），或将这些元素改用 `--bh-*` 令牌类；修后复核浅色不受影响。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/dark__family-budget.png`
  - `docs/ux/shots/mac12/theme-contrast/full/dark__vaults.png`
  - 对照：`docs/ux/shots/mac12/theme-contrast/full/light__family-budget.png`、`docs/ux/shots/mac12/theme-contrast/full/light__vaults.png`

#### H4 浅色 / 暗色：全局表单占位符对比度不足（2.34:1 / 3.39:1）

- **位置**：两主题下所有带 placeholder 的输入框 / 文本域，每主题 **20 处**：
  - 公司记账-发票 9 个：`#ca-inv-number`（如 26332000000012345678）、`#ca-inv-code`（数电票可空）、`#ca-inv-counterparty`（客户 / 供应商名称）、`#ca-inv-taxrate`（如 0.13）、`#ca-inv-excl` / `#ca-inv-tax` / `#ca-inv-total`（0.00）、`#ca-inv-note`（合同号、用途等）、`#ca-inv-filter-keyword`（搜号码 / 对方 / 项目 / 备注）
  - 公司记账-流水 4 个：`#ca-amount`（0.00）、`#ca-counterparty`（客户 / 供应商）、`#ca-note`（合同号、用途等）、`#ca-filter-keyword`（搜对方 / 备注 / 分类）
  - 公司记账-分类 1 个：`#ca-cat-name`（例如：技术服务费）
  - 家庭记账 2 个：金额输入（金额）、备注输入（备注（可选））
  - 知识库管理 1 个：新增知识库输入（例如：脾胃病、Python入门...）
  - 日志配置 3 个：用户名（root@example.com）、密码（留空则用环境变量）、Web UI 地址（http://localhost:5082）；当前已有值，整页截图中不显示，清空后同样受影响
- **现象**：浅色 `::placeholder` 计算色 `#9aacb8`（`--bh-ink-300`）on `#ffffff` = **2.34:1**；暗色 `#6c7f8c` on `#222c3a` = **3.39:1**；两主题全部低于 4.5:1。
- **后果**：格式示例提示很淡（尤其浅色），用户难以看清发票号码格式、税率示例、金额示例等，容易不知道该怎么填。
- **建议**：提高两主题的 placeholder 颜色至 ≥4.5:1：浅色从 `#9aacb8` 提到 `--bh-ink-500`（`#4f6572`，on `#fff` 约 5.82:1）或等效更深灰；暗色从 `#6c7f8c` 提到 `--bh-ink-400`（`#8698a5`，on `#222c3a` 约 4.7:1）或更亮，并显式设置 `::placeholder { opacity: 1; }` 避免浏览器默认降透明度；改后对每主题 20 处复验。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/light__company-invoices.png`、`docs/ux/shots/mac12/theme-contrast/full/dark__company-invoices.png`
  - `docs/ux/shots/mac12/theme-contrast/full/light__company-ledger.png`、`docs/ux/shots/mac12/theme-contrast/full/dark__company-ledger.png`
  - `docs/ux/shots/mac12/theme-contrast/full/light__company-categories.png`、`docs/ux/shots/mac12/theme-contrast/full/dark__company-categories.png`
  - `docs/ux/shots/mac12/theme-contrast/full/light__family-budget.png`、`docs/ux/shots/mac12/theme-contrast/full/dark__family-budget.png`
  - `docs/ux/shots/mac12/theme-contrast/full/light__vaults.png`、`docs/ux/shots/mac12/theme-contrast/full/dark__vaults.png`
  - `docs/ux/shots/mac12/theme-contrast/full/light__log-settings.png`、`docs/ux/shots/mac12/theme-contrast/full/dark__log-settings.png`

### 中优先级

#### M1 浅色：`--bh-ink-400`（#738898）次要文字系统性偏淡（3.42–3.68:1）

- **位置**：浅色主题下大量说明性文字 / 次要操作按钮使用 `--bh-ink-400: #738898`（`app.css:1983`）或相近的侧栏低对比色，覆盖 13 个登录后页面：
  - 顶栏副标题 `span.top-row-subtitle`（“百花 （杏雨院） · 家庭知识港湾”）：`#738898` on `#fdfefe` = **3.64:1**（全部 13 页）
  - 页面头说明 `p.bh-page-sub`：`#738898` on `#f4f7f9` = **3.42:1**（`/family`、`/browse`、`/family-budget`、公司记账 6 个 tab、`/log-settings` 共 10 页）
  - 侧栏品牌副标题 `span.sidebar-brand-sub`（“家庭知识港湾”）：浅色 `#c8deea` on `#1a4152` = **3.55:1**；暗色 on `#14262f` = **4.40:1**（也略低于 4.5:1）（全部 13 页）
  - `/browse`：筛选标签 `span.filter-label`（“🏭 行业：”“来源：”）`#738898` on `#f4f7f9` = **3.42:1**
  - `/company-accounting?tab=ledger`：指标副行 `div.ca-metric-sub`（“本年收入 6,000.00 · 支出 3,758.00”）`#738898` on `#ffffff` = **3.68:1**
  - `/company-accounting?tab=invoices`：空态 `div.bh-empty`（“当前条件下没有发票”）`#738898` on `#f7fafb` = **3.51:1**
  - `/settings`：说明 `p.config-note`（“API Key 加密存储在本地。”）`#738898` on `#f4f7f9` = **3.42:1**；图标文字按钮 `button.btn.btn-icon`（“编辑”）与 `button.btn.btn-icon.btn-danger`（“删除”）`#738898` on `#ffffff` = **3.68:1**
  - `/log-settings`：展开 Docker 后的表头 `th`（服务 / 端口 / 说明）`#738898` on `#f7fafb` = **3.51:1**
  - `/`：展开「花记设备与手机扫码配对」后的非激活 `button.qr-tab`（“🤖 AI API Key”“📝 通用二维码”）`#738898` on `#f7fafb` = **3.51:1**（默认折叠；暗色同位置通过）
- **现象**：浅色下以上说明性小字 / 次要按钮均落在 3.42–3.68:1，低于 4.5:1；暗色同位置大多通过，只有侧栏副标题 4.40:1 略低。
- **后果**：浅色界面说明文字、筛选标签、空态提示与小操作按钮整体偏灰，阅读吃力；不阻断主流程但拉低整体可读性与一致性。
- **建议**：区分“装饰性/禁用文字”和“需要阅读的次要文字”：
  1. 将需要阅读的浅色说明文字、标签、表头、空态提示和文字按钮从 `--bh-ink-400` 改用 `--bh-ink-500`（`#4f6572`，on `#fff` 约 5.82:1），或整体调深 `--bh-ink-400` 至 ≥4.5:1；
  2. `sidebar-brand-sub` 与侧栏 `nav-group-label` 统一改用更亮的 on-dark muted 令牌，保证在浅色 `#1a4152` 与暗色 `#14262f` 两套侧栏渐变上都 ≥4.5:1；
  3. 修后按 `audit.json` 中这些选择器逐项复验。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/light__browse.png`、`docs/ux/shots/mac12/theme-contrast/full/light__company-ledger.png`、`docs/ux/shots/mac12/theme-contrast/full/light__company-invoices.png`、`docs/ux/shots/mac12/theme-contrast/full/light__settings.png`
  - `docs/ux/shots/mac12/theme-contrast/expanded/light__log-settings-docker-open-el.png`、`docs/ux/shots/mac12/theme-contrast/expanded/light__home-qr-open-el.png`
  - 其余各页浅色整页截图（`full/light__*.png`）；暗色对照 `docs/ux/shots/mac12/theme-contrast/full/dark__settings.png`、`docs/ux/shots/mac12/theme-contrast/expanded/dark__log-settings-docker-open-el.png`

#### M2 暗色：`/settings` 的 `.settings-form` 出现无圆角无内边距的浅色底板（配色不当）

- **位置**：`/settings` 主表单容器 `div.settings-form`（`services/Baihua.Web/Pages/Settings.razor:24`）。`services/Baihua.Web/wwwroot/app.css:1553-1558`（位于 `app.css:1456` 开始的 `[data-bs-theme="dark"]` 块内）把 `.settings-form` 与 `.form-group select` / `.form-group input` / `.form-control` / `.form-select` 放在同一选择器组里，统一设置 `background-color: var(--bh-surface-2);`。
- **现象**：暗色下 `.settings-form` 计算背景为 `rgb(34, 44, 58)`（`#222c3a`），页面主背景 / body 为 `rgb(22, 29, 40)`（`#161d28`）；元素区域约 1113×323px，`padding: 0px`、`border-radius: 0px`、无边框，形成一块明显直角浅色矩形块；浅色下该元素背景透明。
- **后果**：不属于对比度不达标，但视觉上像页面被错套了一块底板：表单标题、输入框、按钮和右侧空白被同色矩形包住且紧贴左缘，与卡片式布局不协调。
- **建议**：把 `.settings-form` 从该暗色选择器组移除，只让表单控件使用 `--bh-surface-2`；若确实希望容器有底色，则补上统一 padding、圆角与边框，做成明确的 section 卡片，而非裸色块。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/dark__settings.png`
  - 对照：`docs/ux/shots/mac12/theme-contrast/full/light__settings.png`

#### M3 浅色 / 暗色：AI 配置侧栏分组标题对比不足（2.65:1 / 3.18:1）

- **位置**：`/settings` 左侧栏分组标题 `div.nav-group-label`（“对话”“研究”“配置”；仅 AI 实验室场景显示）。
- **现象**：`#a8c2d2` on `#1a4152`（浅色侧栏渐变）= **2.65:1**；`#a8c2d2` on `#14262f`（暗色侧栏）= **3.18:1**；两主题均低于 4.5:1。
- **后果**：分组标题几乎融入深青侧栏，导航层级不清晰。
- **建议**：提高 `nav-group-label` 的文字颜色或提高其不透明度，选用在浅色 `#1a4152` 与暗色 `#14262f` 上均 ≥4.5:1 的亮色令牌，并在两主题复验。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/light__settings.png`
  - `docs/ux/shots/mac12/theme-contrast/full/dark__settings.png`

#### M4 浅色 / 暗色：授权 / 登录页不随主题切换；副标题与页脚 3.68:1

- **位置**：`/login` 与 `/login?reason=expired`（`Pages/Login.razor`，使用 `Components/Layout/EmptyLayout.razor`）：`p.subtitle`（“需要授权访问”）及两条页脚提示（“💡 提示：授权基于操作系统用户权限”“只有能登录到本机的用户才能访问管理面板”）。
- **现象**：
  - 登录页使用 `EmptyLayout`，没有主题初始化脚本；即使 `localStorage['webui-theme']='dark'`，`data-bs-theme` 仍为空，页面保持固定的深青墙 + 白卡视觉，且无主题切换按钮。浅色与暗色整页截图逐字节相同：`login` 的 md5 为 `b777c15313dc71e1a94022561a0b6f84`，`login-expired` 的 md5 为 `c5c04bc6d0186c0e66cc5efe903dc515`。
  - 上述副标题与两条页脚提示均为 `#738898` on `#ffffff` = **3.68:1**，两主题均低于 4.5:1（四个登录页次各 3 处违规）。
- **后果**：选择暗色的用户在登录 / 续期时被切到亮色白卡，主题体验中断；提示文字偏淡、可读性不足。
- **建议**：若登录页固定视觉是产品有意设计，请在文案 / 验收口径中明确“登录页不参与主题切换及原因”；无论如何将副标题与页脚文字改为 `--bh-ink-500` 或 ≥4.5:1 的灰色。若希望支持暗色登录，则给 `EmptyLayout` 补主题初始化脚本与暗色登录令牌，并在两主题下复验。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/light__login.png`、`docs/ux/shots/mac12/theme-contrast/full/dark__login.png`
  - `docs/ux/shots/mac12/theme-contrast/full/light__login-expired.png`、`docs/ux/shots/mac12/theme-contrast/full/dark__login-expired.png`

### 低优先级 / 边缘项

#### L1 浅色：AI 配置页「未配置 API Key」警告徽章 3.48:1

- **位置**：浅色 `/settings` 的 `span.badge.badge-warning`（“未配置 API Key”；`services/Baihua.Web/Pages/Settings.razor` 约 999 行）。
- **现象**：`#b3761b` on `#fdf4e3` = **3.48:1**，低于 4.5:1；暗色正常。
- **后果**：警告徽章文字偏淡但可辨，属于边缘不达标。
- **建议**：浅色下加深 `.badge-warning` 字色（例如定义更深的 warning ink，或以 `#8a5a12` 一类色值）或调整底色，使小徽章文字达到 ≥4.5:1；暗色同步复核。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/light__settings.png`
  - 对照：`docs/ux/shots/mac12/theme-contrast/full/dark__settings.png`

#### L2 浅色：选中态危险色「支出」4.45:1（差 0.05 达标）

- **位置**：浅色下危险语义的选中态按钮 / 标签：`/family-budget` 的 `button.btn.btn-sm.btn-danger`（“支出”）；`/company-accounting?tab=ledger` 的 `button.btn.btn-sm.active`（“支出”）与 `span.ca-pill.ca-pill-expense`（“支出”）。
- **现象**：均为 `#c0433f` on `#fbeceb` = **4.45:1**，距 4.5:1 差 0.05。
- **后果**：肉眼几乎不可感知，仅在严格审计口径下为不达标。
- **建议**：若下轮统一调整 `--bh-danger` 令牌，可顺手将浅色危险字色略加深（如 `#b43b37` 级别）或略微提亮危险浅底，使这组选中态达到 ≥4.5:1；无需为此单独大改配色。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/light__family-budget.png`
  - `docs/ux/shots/mac12/theme-contrast/full/light__company-ledger.png`

#### L3 浅色：模型在线状态点 `span.ai-indicator.online`「●」3.38:1

- **位置**：浅色下 13 个登录后页面共享顶栏的 `span.ai-indicator.online`（`●` 状态点）。
- **现象**：`#2f8f5b` on `#dceef5` = **3.38:1**；自动审计按普通文本 4.5:1 门槛计入 13 次。按图标 / 图形 3.0:1 门槛它是合格的；暗色未报违规。
- **后果**：作为状态指示灯可辨识，仅按文字符号严格口径略淡。
- **建议**：若定位为装饰性 / 图形状态点，可在验收口径中按 3.0:1 处理并保持现状；若希望按文本严格 4.5:1，则略加深绿色或改用 `--bh-success` 的字色变体。
- **截图**：
  - `docs/ux/shots/mac12/theme-contrast/full/light__home.png`、`docs/ux/shots/mac12/theme-contrast/full/light__family.png`、`docs/ux/shots/mac12/theme-contrast/full/light__settings.png` 等 13 页浅色整页截图

## 3. 其他核对结果与限制

- **图标**：`i[class*="bi-"]` / `span[class*="bi-"]` 无文本图标在全部 30 个页次中均未出现低于 3.0:1 的违规。
- **其余控件**：表单正文值、普通按钮、表格数据、导航项、下拉 `select` 当前项在其余位置未见额外违规；公司记账-账户、税费估算、导入流水、首页、家庭首页等页面除全局共享项（顶栏副标题、侧栏副标题、placeholder、状态点、侧栏分组标题）外无页面独有问题。
- **深色对照**：H1、H2、H3、M3 等对应的暗色 / 浅色另一侧多已通过（H1 暗色正常、H2 浅色正常、H3 浅色正常），修复时注意不要破坏已通过的一侧。
- **限制**：本轮只覆盖 1440×1000 桌面 headless 渲染，未测移动端宽度、hover / focus / disabled 状态、打印样式；未对折叠内容做交互流程测试，只展开面板检查静态配色；数据为当前本地库状态的快照（如公司记账发票分类页的空态、已有流水金额等），不代表空库 / 满库所有状态。
- **首页补充整页截图说明**：`expanded/light__home-qr-open.png` 与 `dark__home-qr-open.png` 因点击展开 `summary` 触发滚动，`fullPage` 拼接出现侧栏重复伪影（截图为浏览器拼接现象，不是页面缺陷）；首页扫码面板请优先以元素近景 `*-el.png` 作为证据。

## 4. 只检查声明与产物位置

- **本轮只检查、不改源码**：未修改 `services/`、`tools/` 等任何源码、样式、配置或文案文件，未提交任何修复；本报告与截图只用于记录现状。第 12 轮任务书其他修复记录见 `docs/ux/round-12-fixes.md`（不在本报告范围）。
- **截图与审计数据目录**（均相对仓库根目录）：
  - `docs/ux/shots/mac12/theme-contrast/full/`：30 张整页截图
    - 13 个登录后页面 × `light` / `dark` = 26 张：`{light,dark}__{home,family,browse,vaults,family-budget,company-ledger,company-accounts,company-categories,company-invoices,company-tax,company-import,settings,log-settings}.png`
    - 登录页 2 个变体 × `light` / `dark` = 4 张：`{light,dark}__{login,login-expired}.png`
  - `docs/ux/shots/mac12/theme-contrast/expanded/`：8 张补充截图
    - 日志配置 Docker 折叠展开：`{light,dark}__log-settings-docker-open{,-el}.png`（4 张）
    - 首页扫码配对面板展开：`{light,dark}__home-qr-open{,-el}.png`（4 张）
  - `docs/ux/shots/mac12/theme-contrast/audit/`：审计数据与日志（4 个文件）
    - `audit.json`（296,166 bytes）：完整审计原始数据——每页 / 每主题的页面元数据、`audit.totalChecked`、`audit.violations`、`audit.worst10`，以及 4 个登录页次记录
    - `run.log`（14,650 bytes）：整页审计运行的 stdout 摘要
    - `probe_extra.log`（3,113 bytes）：展开面板与 `.settings-form` 底板量测记录
    - `probe_badges.log`（3,845 bytes）：Bootstrap `.badge.bg-secondary` / `.text-success` / `.text-danger` / `.bg-light` 跨页计算色扫描
  - 自动审计脚本与登录态 `storage.json` 保留在临时目录 `/tmp/themecheck-20261216/`，**不随仓库提交**（`storage.json` 含认证 cookie）；本报告、日志与截图均未记录登录 token / cli-token 值。
- 全部截图文件均已复制到 `docs/ux/shots/mac12/theme-contrast/`，共 38 张（30 + 8）；本报告正文引用路径均可在仓库内对应到实际文件。

## 附录：全部截图索引（38 张）

### 整页截图（30 张，`full/`）

| 页面 | 浅色（light） | 暗色（dark） |
|---|---|---|
| 首页 `/` | `docs/ux/shots/mac12/theme-contrast/full/light__home.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__home.png` |
| 家庭首页 `/family` | `docs/ux/shots/mac12/theme-contrast/full/light__family.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__family.png` |
| 知识库浏览 `/browse` | `docs/ux/shots/mac12/theme-contrast/full/light__browse.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__browse.png` |
| 知识库管理 `/vaults` | `docs/ux/shots/mac12/theme-contrast/full/light__vaults.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__vaults.png` |
| 家庭记账 `/family-budget` | `docs/ux/shots/mac12/theme-contrast/full/light__family-budget.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__family-budget.png` |
| 公司记账-流水 | `docs/ux/shots/mac12/theme-contrast/full/light__company-ledger.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__company-ledger.png` |
| 公司记账-账户 | `docs/ux/shots/mac12/theme-contrast/full/light__company-accounts.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__company-accounts.png` |
| 公司记账-分类 | `docs/ux/shots/mac12/theme-contrast/full/light__company-categories.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__company-categories.png` |
| 公司记账-发票 | `docs/ux/shots/mac12/theme-contrast/full/light__company-invoices.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__company-invoices.png` |
| 公司记账-税费估算 | `docs/ux/shots/mac12/theme-contrast/full/light__company-tax.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__company-tax.png` |
| 公司记账-导入流水 | `docs/ux/shots/mac12/theme-contrast/full/light__company-import.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__company-import.png` |
| AI 配置 `/settings` | `docs/ux/shots/mac12/theme-contrast/full/light__settings.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__settings.png` |
| 日志配置 `/log-settings` | `docs/ux/shots/mac12/theme-contrast/full/light__log-settings.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__log-settings.png` |
| 授权访问 `/login` | `docs/ux/shots/mac12/theme-contrast/full/light__login.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__login.png` |
| 授权访问过期 `/login?reason=expired` | `docs/ux/shots/mac12/theme-contrast/full/light__login-expired.png` | `docs/ux/shots/mac12/theme-contrast/full/dark__login-expired.png` |

### 补充截图（8 张，`expanded/`）

| 截图文件 | 内容 |
|---|---|
| `docs/ux/shots/mac12/theme-contrast/expanded/light__log-settings-docker-open-el.png` | 浅色：日志配置展开 Docker 命令（元素近景） |
| `docs/ux/shots/mac12/theme-contrast/expanded/light__log-settings-docker-open.png` | 浅色：日志配置展开 Docker 命令（整页） |
| `docs/ux/shots/mac12/theme-contrast/expanded/dark__log-settings-docker-open-el.png` | 暗色：日志配置展开 Docker 命令（元素近景） |
| `docs/ux/shots/mac12/theme-contrast/expanded/dark__log-settings-docker-open.png` | 暗色：日志配置展开 Docker 命令（整页） |
| `docs/ux/shots/mac12/theme-contrast/expanded/light__home-qr-open-el.png` | 浅色：首页展开扫码配对面板（元素近景） |
| `docs/ux/shots/mac12/theme-contrast/expanded/light__home-qr-open.png` | 浅色：首页展开扫码配对面板（整页） |
| `docs/ux/shots/mac12/theme-contrast/expanded/dark__home-qr-open-el.png` | 暗色：首页展开扫码配对面板（元素近景） |
| `docs/ux/shots/mac12/theme-contrast/expanded/dark__home-qr-open.png` | 暗色：首页展开扫码配对面板（整页） |
