# 已知问题与值得继续优化的点（2026-12-09）

> 本文只写**已经用工具核实过**的问题，每条都带证据（实测数值 / 文件行号 / 审计输出）。
> 凡是「看起来像问题但没验过」的，一律不写进来；凡是写了「已确认」的，都能按文中给出的方法复现。
>
> 覆盖范围：WebUI（暗色配色 / 排版 / 前端工程）、股票模块（可观测 / 性能 / 契约）、工具链（bh 跨平台）。
> 股票模块的历史轮次结论仍在 `STOCK_NEXT_STEPS.md` 与 `STOCK_REVIEW_2026-12-09.md`，本文只补**没被记录过**的新问题。
>
> **2026-12-10 交接**：本轮做到哪、还剩什么、接手要守哪些规矩，见 `docs/HANDOFF_2026-12-10.md`。本文是问题台账（证据 + 处理状态），交接文档是行动清单，两者不要混。

---

## 〇、2026-12-10 已修（本轮）

一次提交做完 1.1 / 1.2 / 1.3 / 1.4 / 4.2，Playwright 实测（`channel:'msedge'`，明暗各一遍）全部过线：

| 项 | 改法 | 实测（前 → 后） |
|---|---|---|
| 1.1 chip 未选中 | `app.css` 引入 `--bh-chip-text`：亮 `#4a5860` / 暗 `#a7b8c3` | 暗 1.92 → **6.91**；亮 7.01 不变 |
| 1.2 白字压亮底 | 三处改 `--bh-cta` + `--bh-on-cta`（`.enhanced-select-chip.selected`、`.leaderboard-page .tab/.view-tab.active`、`.browse-page .filter-chip.active`） | 亮 3.53 → **4.58**；暗 2.85 / 2.36 → **4.58** |
| 1.3 `.text-muted` | 删掉 `!important` 那条，并校准 Bootstrap 令牌 `--bs-secondary-rgb` / `--bs-secondary-color` | 亮 4.05 → **5.68**；暗 3.53 → **8.29**，约 40 处受益 |
| 1.4 `/not-found` | inline 样式全部挪进 `app.css` 的 `.nf-*`（走 `--bh-*` 令牌），页面零内联色 | 暗 1.32 → 正文 **7.47** / 404 数字 **6.03** |
| 4.2 构建陷阱 | `AGENTS.md`「常用命令」后补 `bh build webui` / `out\native` 一段 | — |

验证：`dotnet test services/BaiHua.slnx -c Release` 1825 全绿；`bh stop` → `bh build webui` → `bh start webui` → 真实页面复查。

**两个本轮新发现，比原文写的更关键**：

1. **`.text-muted` 的真实对手不是 1675，而是 Bootstrap 自己的 `!important`**。Bootstrap 5.3 的 `.text-muted` 是 `color: var(--bs-secondary-color) !important`，所以删掉 1539 那条之后它不会落到 1675 的 `#91a0b0`，而是落回 Bootstrap 默认的 `rgba(...,0.75)`（实测暗色 **13.0**，比正文还亮，层级全没了）。正确解法是改令牌：在 `:root` / 暗色块里设置 `--bs-secondary-rgb` 与 `--bs-secondary-color`，`.text-muted`、`.text-secondary`、`.form-text` 一并受控，且不必再和 `!important` 打架。
2. **页面级新类名会被 `.content h1`（0,1,1）压掉**。`.nf-code { color:... }` 第一版没生效（实测 fg 是 `--bh-ink-900`，红色 404 和 4rem 字号都丢了），改成 `.nf-wrap .nf-code`（0,2,0）才对。以后写页面级规则要么挂父容器，要么别指望单类名赢过 `.content h1`。

**顺带更正 1.5 的页面清单**：`Achievements` / `DailyCard` / `Dashboard` / `KnowledgeGenerate` / `NoteDetail` / `BrowseVault` 六个页面**已经清干净**（grep `#fffbea` / `#e0ecf4` / `#f5eee0` / `background:white` 均为 0）。

**第二批（同日）**：3.3 / 2.3 / 4.3 + 1.5 的四个残留文件

| 项 | 改法 | 实测 |
|---|---|---|
| 3.3 冷却参数 | `StockSourceCooldown.FromConfiguration`：读 `Stock:CooldownBaseSeconds` / `Stock:CooldownMaxSeconds`；缺失、非数字、`<=0`、NaN/Infinity 各自回退默认；上限 365 天；`FamilyModule` 改用工厂注册 | 新增 14 条单测，总测试 1825 → **1839** |
| 2.3 导出改 blob | 后端 `portfolio/export` 加响应头 `X-Export-Mode`；前端 `DownloadStockLedgerAsync` 只读字节，走 `downloadBlob`（`URL.createObjectURL`） | 真机点导出：文件名/大小与后端一致（1,305 字节），链路里已无 `data:` URL |
| 4.3 颜色守卫 | `scripts/check-webui-colors.ps1` + 棘轮基线 `scripts/webui-colors-baseline.txt`；CI 新增 `webui-color-guard` job | 首次扫描 **42 个 .razor / 528 处**；新文件或数量增加即失败 |
| 1.5 残留四文件 | `InitializationTasks`（3 处 `background:white`）、`SmartSelect`（顺带修掉它的「白字压 brand-500」）、`QRToolPanel`（alert 改语义色令牌）、`ServiceUnavailable`（与 404 同口径） | 四个文件均通过守卫 |

**第三批（同日）**：1.5 里最重的 `DailyHealthCheck.razor`，26 处字面量清零

| 项 | 改法 | 实测 |
|---|---|---|
| 1.5 `DailyHealthCheck` | 浅绿渐变 + `#fff` 卡片改 `--bh-success-bg` / `--bh-surface`；chip 走 `--bh-surface-2` / `--bh-success-solid`；禁用态、次要按钮改 `--bh-surface-3` / `--bh-ink-300` | 26 → **0**，基线 528 → **502**（41 文件） |

对比度（明 / 暗，WCAG 相对亮度手算）：标题 16.30 / 13.74、副标题 6.11 / 7.47、未选中 chip 11.35 / 10.71、
选中 chip 与主按钮 5.06 / 5.06、次要按钮 6.11 / 7.47——最低 5.06，全部过 AA。暗色下弹窗现在是「深底 + 淡绿渐变 + 绿描边」，
不再是白纸一块。

**又一处新发现：这个组件当前没人挂载**。全仓 grep `DailyHealthCheck` / `health-check` 在 `.razor` 里只有它自己，
说明「每日健康检查弹窗」既没进布局也没进页面，属于死代码；所以验证只能把它抽成独立 HTML 页面（引 `app.css` +
原样式块）在明暗两套主题下量。要真正启用它得决定挂在哪个页面、频率与关闭语义，属产品决策，本轮**不动**。

**第四批（同日）**：布局与导航（`MainLayout` 10 / `NavMenu` 3 / `FamilyNavMenu` 1）+ 家长看板（37）

侧栏和移动菜单是「始终深色」的表面，明暗两套主题都不翻转，所以它们不能复用 `--bh-*`（那套是跟着主题变的）。
为此在 `:root` 里单开一组 `--bh-on-dark*`（文字三级 + 悬停/激活底 + 激活指示条 + 滚动条），语义是「深色底上的前景」。
`FamilyNavMenu` 里原本有三档近似但不相同的白色透明度（0.05 / 0.06 / 0.07），归一成一个值。

`Dashboard.razor` 有一段很老的样式（`#333` / `#666` / `#888` / `#aaa` / `#20c997`），其中 `.section` 那几条**在本页没有对应标记**——
`class="section"` 只出现在 `FamilyHome` / `FamilyLanding` 里。也就是说 Dashboard 的 `<style>` 实际在给别的页面供样式，
这是 2.1（样式分散、靠加载顺序取胜）的一个现成例子，清字面量时顺手统一了，但没动结构。

实测（Playwright，明暗各一遍）：看板 section 底 `#ffffff` / `#232a3b`，标题 11.90 / 10.01，成员 chip 4.58 / 10.01，
连续打卡数字 3.80 / 6.86（2.4rem 粗体，按大字号 AA 3.0 过线）。基线 **528 → 451**（37 文件）。

一个操作坑：`bh stop` 时若 8788 被外来进程占着，bh 不会杀它，随后 `bh start webui` 只起前端，
后端仍是 stopped —— 此时看板会永远停在骨架屏，容易被误判成「样式坏了」。`bh status` 看到 `server stopped` 就是它。

**第五批（同日）**：打卡页（39）+ 成就墙（27）

两页的「铜/银/金/铂金/钻石」原本各写各的：DailyCard 用 `#f0e0c8` + `#8b6914`，Achievements 用 `#cd7f32` / `#fffbea` + `#e0c860`——
同一个「金」是两种黄。现在统一成 `--bh-tier-*` 一组（描边 + 底色 + 前景三件套），暗色块里换成「深底浅字」，
否则浅色金属片铺在深色页面上会亮成一排白斑。app.css 里 `daily-card-page` / `achievements-page` 那几条硬编码暗色覆盖也跟着改成令牌。

**顺手修掉一个真实对比度问题**：锁定态成就卡片的描述原先是 `--bh-ink-300`，实测亮色 **2.23**、暗色 **3.45** 都不到 4.5
（暗色页上「完成首次卡片学习」这种小字基本糊掉）。改成 `--bh-ink-500` 后 **5.83 / 7.02**，「锁定」的语义仍由 🔒 图标和
0.45 透明度保留，不靠把字压暗。

另外 `Achievements` 的头像底色是 `color-mix(..., 15%, white)`，那个 `white` 在暗色下会把底色提亮成灰白，已改成 `var(--bh-surface)`。
这类「藏在函数里的字面量」守卫扫不到（正则只认颜色属性位置），属于人工复核才能发现的。

实测：stat 数值 16.30 / 12.91，stat 标签 6.11 / 5.36，奖励区底 `#ffffff` / `#232a3b`。基线 **451 → 385**（35 文件）。

**第六批（同日）**：AI 设置页（57）+ 虚拟师父页（42）

`Settings.razor` 的大头是「取消 / 刷新」这类**中性实心按钮**。它们原来直接写 `#6c757d` 之类，这里不能拿 `--bh-ink-500` 当底色——
那个令牌在亮色是深灰没问题，但暗色下它是**浅色**，铺上白字就糊了。所以单开一对 `--bh-neutral-solid` / `--bh-neutral-solid-hover`：
亮 `#5a6a72` / `#4b5961`，暗 `#46566a` / `#3a4759`，两套都是「中等明度底 + 白字」。

`MasterChat.razor` 是五个学习阶段的徽标（`#e8f5e9`+`#2e7d32` 这类 Material 配色），改成 `--bh-stage-1..5-{bg,fg}`，
暗色版换成半透明色底 + 提亮前景。同时删掉页面里 5 条 `[data-bs-theme="dark"] .stage-N` 重复覆盖——既然令牌已经分主题，
页面内再写一遍就是双重维护。原来 `#e65100` 压在 `#fff3e0` 上只有 **3.43**，已压深到 `#a84200`。

**一个测量方法的坑**：徽标的底色是 `rgba(198,40,40,0.2)`，直接拿 `getComputedStyle` 的 `color` 和 `backgroundColor` 算对比度是错的——
半透明色没和父底色合成，会算出 1.61 这种假数字。得先按 alpha 合成到实际父底色（暗色是 `--bh-surface` 的 `#1d2633`）再算。
按正确口径重测后，暗色 stage-4 真实值 **4.0**（12px 小字差一点），于是把 `--bh-stage-4-fg` 从 `#ef5350` 提到 `#ff8a85`，**6.00** 过线。

实测（徽标 5 个阶段，明 / 暗）：4.56 / 5.34、5.03 / 5.83、5.56 / 7.19、4.67 / 6.00、7.75 / 6.06，
最低 **4.56**，全部过 AA 小字线。设置页标题 15.15 / 15.25，页面底色 `#f4f7f9` / `#161d28`。
基线 **385 → 286**（33 文件），`git diff --numstat` 为 38+/42-（MasterChat）、57+/57-（Settings），无整文件行尾漂移。

顺带记两个坑：页面内 `<style>` 是真·全局 CSS，抽 harness 量对比度时必须把页面里的规则**一起搬进去**，
只引 `app.css` 的话 `.stage-*` 只有裸文字、量出来的 11.06 是假的；以及守卫正则只认 hex + 颜色属性位置的具名色，
`rgba()` 里的数字、`color-mix()` 里的 `white`、`box-shadow` 里的 `rgba` 都不计——每轮清完得单独 grep 一遍 `white|black|gray`，
`Settings.razor` 就曾经卡在 12 条 `white` 上下不来。
**第七批（同日）**：知识库浏览页（25）

这页是「按行业/标签/来源筛选 + 卡片网格 + 收听面板」，字面量集中在三块：`#f5f5f5` 的代码块底、`white` 的播放列表底、以及 `#eee` / `#e0e0e0` 一整串边框灰。
全部换成 `--bh-surface` / `--bh-surface-3` / `--bh-border` / `--bh-ink-*`。

**顺手统一了三个「白字压品牌色」的点**：选中筛选 chip、文件夹「听」按钮悬停、播放列表当前项。
这些原本是 `background: var(--bh-brand-600)` + `color: #fff`，而 brand-600 在暗色下会翻成浅青色，白字只有 **2.36**；
改成 `--bh-cta` + `--bh-on-cta`（明暗同值）后实测 **4.58 / 4.58**。
另外 `[data-bs-theme="dark"] .note-chip` 里写死的 `#2d3548` / `#c0c8d0` / `#708090` 三件套改走令牌，这个块以后可以整段删。

实测：页面标题 15.15 / 15.25，选中 chip 4.58 / 4.58，未选中 chip 6.11 / 7.47，卡片底 `#ffffff` / `#1d2633`（`--bh-surface`）。
基线 **286 → 261**（32 文件），字面量计数在注释里也归零（原来注释里写了 `#5cb4d0`，守卫把注释也算一处，改成文字描述）。

一个观察（没改）：截图里 10 张文件夹卡片的左上角都有个**淡淡的勾选框**，而 `.vault-select-check` 默认是 `opacity: 0`，
说明这页有个「全选」态或选中集合初始化成了 true，勾选框被显示出来了。这不属于配色问题，记在这里待确认。
**第八批（同日）**：排行榜（32）

这页是「和自己比 / 家庭排行」两个 Tab + 榜单行 + 对比箭头，字面量分布很散：`#666`/`#888`/`#aaa`/`#bbb` 一串灰、`white` 的 Tab 与行底色、
以及前三名的金银铜配色（`#e0c860`/`#c0c0c0`/`#cd7f32`）。全部走 `--bh-ink-*` / `--bh-surface*`，前三名改用第五批做好的 `--bh-tier-*`。
上升/下降/持平三个箭头改用 `--bh-success` / `--bh-danger` / `--bh-ink-400`，其中 `#27ae60` 在亮色下只有 2.9 左右，换成 `--bh-success`（`#2f8f5b`）后过 4.5。

**这页有个结构性问题值得记**：`Leaderboard.razor` 里存在**两套样式层**——前一段是老样式（约 150–370 行），后一段是后来加的精修层（约 400–582 行），两边都定义 `.leaderboard-row`、`.view-tab`、`.tab`、`.top-1..3`，
靠"后写的赢"覆盖。本次两套都做了令牌化，但**没有合并**：合并属于 2.1（变量体系收敛）的活，一次改两层结构风险大。

实测（当前库里没有榜单数据，只能量空态与 Tab）：Tab 未选中 5.50 / 4.58，选中 6.57 / 4.58（暗色下选中底已由 1.2 改成 `--bh-cta`），
对比卡片底 `#1d2633`（`--bh-surface`），对比数字 0 与「本周/上周」标签可读。榜单行没有数据可渲染，令牌值与打卡/成就页同源，未单独实测。
基线 **261 → 229**（31 文件）。
**第九批（同日）**：日志设置页（20）+ 首次引导页（19），两页都是「整段手写暗色覆盖」

这两页的问题不是零散字面量，而是**每页都自带一整套 `[data-bs-theme="dark"]` 覆盖**，全部用 `rgba(255,255,255,0.0x)` 叠白来模拟深色。
这正是 1.5 里写的「不建议给每个页面手写一套暗色覆盖」的实例，所以这轮的处理方式是：**基础样式令牌化 → 删掉整段覆盖 → 靠令牌自动分主题**。

`LogSettings` 删了 68 行暗色覆盖（20 个字面量清零）。删完必须逐项确认令牌在暗色下接得住：表单底 `--bh-surface`、边框 `--bh-border-strong`、
说明文字 `--bh-ink-400`、错误提示 `--bh-danger-bg` + `--bh-danger`、成功提示 `--bh-success`——都能过。

`Onboarding` 删覆盖的同时修了一处**真 bug**：步骤圆点写的是 `background: var(--bh-brand-500)` + `color: white`，
brand-500 在暗色下是浅青色，白字实测 **2.36**；圆点底色改 `--bh-cta` 后 **4.58 / 4.58**。
`.alert-error` 原本是「浅蓝底 + 深红字」（`#e0ecf4` 配 `#4a2a30`），语义也错了，改成 `--bh-danger-bg` + `--bh-danger-deep`。

**新增令牌 `--bh-code-bg` / `--bh-code-fg`**：`LogSettings` 的 `pre` 原来用 `var(--bh-ink-900)` 当底色——这个令牌在亮色是深色（对），
在暗色会翻成 `#eef4f7` 浅色，配上固定的浅字 `#dbe9f0`，实测对比度 **1.05**，暗色下那段 Docker 命令等于看不见。
新令牌明暗都是深底（`#10222d` / `#0f1620`），实测 **13.13 / 13.39**。这类「拿会翻转的令牌当固定深底」是令牌化的反向陷阱，值得记住。

实测：日志设置页标签 5.83 / 6.91、输入框 11.90 / 9.16、说明 5.35 / 5.28、代码块 13.13 / 13.39；
引导页标题 11.90 / 11.58、副标题 6.11 / 7.47、步骤圆点 4.58 / 4.58、步骤标签 4.58 / 6.46。
基线 **229 → 190**（29 文件）。
**第十批（同日）**：初始化任务面板（18 处，`Components/InitializationTasks.razor`）

同样是「基础样式 + 一整套手写暗色覆盖」的结构，删掉 61 行覆盖，基础样式全部令牌化。这轮扫出的问题是**harness 逐项量对比度才发现的**，
单看代码不会觉得有问题：

| 元素 | 原值 | 亮实测 | 改法 | 现在（明 / 暗） |
|---|---|---|---|---|
| 「稍后」描边按钮文字 | `--bh-brand-500` | **3.53** | `--bh-brand-700`（暗色它是浅色） | 6.57 / 8.03 |
| 二维码占位文字 | `--bh-brand-500` | **3.36** | `--bh-brand-700` | 6.26 / 7.42 |
| 待办状态圆圈 | `--bh-ink-400` | **3.32** | `--bh-ink-500` | 5.50 / 6.26 |
| 完成状态图标底色 | `#6b9e75` | — | `--bh-success-solid`（白勾 5.05） | 5.06 / 5.06 |
| 进度徽标渐变 | `--bh-brand-500` → `#257a9e` | — | `--bh-cta` → `--bh-cta-hover` | 与主按钮同 4.58 |

这里踩到一个**反直觉点**：`--bh-cta` 当「描边按钮的文字色」是不行的。它在明暗是同一个深青（`#1d7f9e`），
压在白色上 4.58 没问题，但压在暗色页面底（`#1d2633`）上只有 **3.33**。所以「作为底」和「作为字」要用不同令牌：
`--bh-cta` 当底配 `--bh-on-cta`，`--bh-brand-700` 当字（它在暗色会翻转成 `#7ec8de`）。

实测其余项：面板标题 11.90 / 11.58，任务标题 10.72 / 9.71，描述 5.50 / 6.26，已完成标题 5.83 / 7.02。
基线 **190 → 172**（28 文件）。

**验证方式说明**：这个面板当前在任何页面都渲染不出来（`/dashboard`、`/family` 都查不到 `.init-tasks-panel`，
因为初始化任务已经做完了），所以又用了抽样式 + 自建 harness 的办法（`app.css` + 组件 `<style>` 原样搬进去）。
和第三批的 `DailyHealthCheck` 一样，**这类「数据条件不满足就看不到」的组件只能这样验**。
**第十一批（同日）**：亲子互考（17）+ 任务管理（14），并首次动到 app.css 的历史暗色块

这两页在体检时暴露了一个**之前几批没直接撞上的问题**：`app.css` 里有一大段（约 1440–2340 行）历史暗色覆盖，
按页面逐个写 `.quiz-page .quiz-setup { background: #232a3b }` 这种规则。它的选择器是 **0,2,0**，
页面内 `.quiz-setup { background: var(--bh-surface) }` 只有 **0,1,0**——**页面样式令牌化了也没用，照样被压掉**。
实测证据：改完字面量清零后，暗色下 `.quiz-setup` 仍是 `#232a3b` 而不是 `--bh-surface` 的 `#1d2633`。

所以这一批顺手删掉了 `app.css` 里整段 `.quiz-page` 的暗色覆盖（22 行）。删前逐个确认过：`.quiz-option` / `.quiz-question` /
`.quiz-correct` / `.quiz-wrong` 这几个选择器**在页面里根本没有对应元素**（旧版本遗留），其余项页面都已用令牌写好。
删完暗色下 `.quiz-setup` 变成 `#1d2633`，确认令牌生效了。

新增 `--bh-danger-solid` / `--bh-danger-solid-hover` / `--bh-on-danger`：任务页的「删除」按钮原来写 `#c94c4c` 配白字，
而 `--bh-danger` 在暗色是浅粉（`#e58a86`），当底会糊。新令牌明暗都是深红底（亮 `#c0433f` / 暗 `#7a2028`），
暗色配 `#f0c4c2` 的浅粉字（≈7.1），和 app.css 里既有的 `.btn-danger` 暗色值一致。

还修了 Quiz 里一处**两层样式内的重复定义**：`<style>` 后半段的精修层把 `.quiz-empty` / `.player-select label`
重新写成 `--bh-ink-400`，亮色实测 **3.68**，改 `--bh-ink-500` 后 **6.11 / 7.47**。

实测：Quiz 卡片底 `#ffffff` / `#1d2633`（令牌生效），空态文案 6.11 / 7.47；任务页连接状态 6.11 / 7.02。
基线 **172 → 141**（26 文件）。
**1.5 接入时的原始规模**：全仓 `.razor` 当时有 **528 处**颜色字面量、分布在 **42 个文件**，最重的是
`DailyHealthCheck.razor`（26 处）、`InitializationTasks.razor`（18 处）、`Health.razor` / `QRToolPanel.razor`（各 9 处）。
所以这批没有硬清，而是先把「新增」锁死（4.3 的棘轮基线），存量按页面逐个吃：**每次改到某个页面就顺手清掉它，再 `-WriteBaseline` 收紧**。

**第十二批（同日）**：清掉 4 个已令牌化页面的历史暗色覆盖（`app.css` −139 行）

按第十一批的结论继续往下推：凡是页面已经令牌化（基线 0 处）的，`app.css` 里针对它的暗色覆盖就是**纯负债**——
不但没用，还会以 0,2,0 的优先级压掉页面里的令牌。这批删掉 8 段、共 139 行：

- DailyCard 两段（旧短选择器 `.card-*` / `.answer-buttons`，以及 `.daily-card-page` 整段 28 行）
- Achievements 两段（旧短选择器 + `.achievements-page` 整段 17 行）
- Leaderboard 两段（旧短选择器 + `.leaderboard-page` 整段 27 行）
- Dashboard 两段（旧短选择器 16 行 + `.dashboard-page` 整段 23 行）

每段原址留一行注释说明「已令牌化、覆盖已删除」，避免以后有人照旧版补回去。

**顺带挖出第二类泄漏**：`app.css` 里那段 **HardwareBenchmark 的暗色覆盖是死代码**（对应页面早已不存在，全仓搜不到
`.machine-detail` / `.data-source-note`），但里面有三条**通用选择器** `.section` / `.section h2` / `.section-desc`。
`[data-bs-theme="dark"] .section` 的优先级是 0,2,0，正好压住 `Dashboard.razor` 里 `.section { background: var(--bh-surface) }` 的
0,1,0 —— 删完暗色块后实测看板卡片底仍是 `#232a3b`（旧硬编码），而不是 `--bh-surface` 的 `#1d2633`。
处理方式：把 `Dashboard.razor` 里的 `.section` / `.section h2` 四条规则统一加上 `.dashboard-page` 前缀（0,2,0），
既保住自己的主题令牌，也不去动 `FamilyHome` / `FamilyLanding` —— 那两页还没令牌化（分别是 10 处 / 5 处），
目前正是靠这条泄漏的 `.section` 拿到暗色底，删它会把它们的卡片变回白色。等那两页令牌化时一起收掉，本批已在文中记下。

实测（1400×1000，Playwright + msedge）：暗色下 `/dashboard` `.section` = `rgb(29,38,51)` = `#1d2633`（令牌生效）、
`/achievements` `.achievement-card` = `rgb(34,44,58)` = `#222c3a`、四页 `bigWhiteBlocks = 0`（无浅色残留块）；
亮色下 `/dashboard` `.section` = `#ffffff`、`/achievements` 卡片 `#f7fafb`，四页与改动前一致。
截图：`Temp\` 下 `dash2-` / `ach2-` / `card2-` / `lb2-` 的 `-dark.png` / `-light.png`。
守卫通过（77 个 `.razor` 无新增字面量），基线维持 **141 处 / 26 文件**（本批只动 `app.css` 与 `Dashboard.razor` 的选择器作用域，
不产生新字面量）。

**第十三批（同日）**：再清 5 页 + 清掉两个「已删除页面」留下的死块（`app.css` −100 行）

同一逻辑延伸到 `Settings`（57→0）、`BrowseVault`（25→0）、`LogSettings`（20→0）、`Tasks`（14→0）四页，以及
`KnowledgeGenerate` 之外的两段死代码。删的 8 处：

- `Settings` 块：`.ai-providers-list` / `.ai-edit-form` / `.config-note` / `.api-key-status` / `.ai-provider-card` /
  `.provider-*` / `.model-item` 全部删掉（这些类只在 Settings 出现，或页面已令牌化）。**保留** `.model-name`（LocalModels 未令牌化）、
  `.form-group label, .form-text`（全站通用）。
- `BrowseVault` 整段 39 行（`.playlist-item` / `.vault-note-card` / `.listen-*`，只在 BrowseVault 出现）。
- `LogSettings`：删 `.deploy-hint` / `.hint-content` / `.port-table` / `.save-message`，**保留** `.loading-spinner`（6 个页面共用）。
- `Tasks`：删 `.task-notes-list*`，保留同段下方 `.btn-secondary` / `.btn-danger` / `.btn-outline-danger`（全局按钮调色板）。
- `Achievements / Leaderboard` 旧短选择器块（`.learner-chip` / `.leaderboard-tab` / `.rank-gold|silver|bronze`，后三者在全仓**已无使用**）。

**死代码块**：`HardwareBenchmark`（29 行）和 `ModelBenchmark`（9 行）两段对应的页面**早已不存在**，
`.machine-detail` / `.data-source-note` / `.recommendation-item` / `.platform-badge` / `.benchmark-tabs` / `.level-excellent`
全仓搜索均为 NONE。删掉后只留下 6 行带注释的「遗留通用规则」：`.section` / `.section h2` / `.section-desc`
（`FamilyHome` / `FamilyLanding` 仍未令牌化，靠它拿暗色底）和 `.tier-badge`（`ComputePool` 未令牌化）。原文件里原本写着
「section/spec/table 卡片」，但下面全是已删页面的类，语义早已错位。

**又一处泄漏**：那段 `/* ==== 最终批量覆盖 ==== */` 的表格名单里混着 `.leaderboard-table` 和 `.port-table`，
它们对应的页面都已令牌化，被这条 0,2,0 的规则压住 —— 实测 `/log-settings` 的 `.port-table` 删完覆盖后仍是 `#232a3b`。
把这两个选择器从名单里移出后令牌生效。`.comparison-table` / `.downloaded-table-*` / `.history-table` 保留（对应页面未令牌化）。

实测（1400×1000）：暗色下 `/browse` `/settings` `/log-settings` `/tasks` `/family` 五页「浅色大块」均 **0**；
`/settings` 提供方卡 `rgb(29,38,51)` = `#1d2633`（原 `#232a3b`）；`/family` 卡片仍 `#232a3b`（未令牌化页按预期保留）。
亮色五页与改动前一致（`/settings` `#ffffff`、`/browse` 卡片白底、`/family` 卡片白底）。
截图：`Temp\` 下 `browse3-` / `set3-` / `logset3-` / `tasks3-` / `fam3-` 的 `-dark.png` / `-light.png`。

**第十四批（同日）**：家庭系列两页（`FamilyHome` 10→0、`FamilyLanding` 5→0），解锁 `.section` 遗留规则

这两页是最后挡着「`app.css` 里那条 `.section` 泄漏」的两块石头，所以一起做。

`FamilyHome.razor` 里有一整套手写的 `[data-bs-theme="dark"] { ... }` 嵌套块（44 行），把 `.card` 写成 `#232a3b`、
`.device-name` 写成 `#d4d8dd`、`.alert-button` 在暗色翻成「半透明白底 + `#ff7a8c` 粉字」。处理方式同前几批：
基础样式全改令牌，整块删掉。`.alert-button` 原来是 `--bh-brand-600` 底 + `#fff` 字（暗色 brand-600 是 `#5cb4d0`，压白 ≈2.4），
改成 `--bh-cta` / `--bh-on-cta`（4.58 双向）；`.alert-advice` 的 `rgba(255,255,255,0.65)` 与暗色 override 一并换成 `--bh-surface-3`；
`.device-meta` / `.section-empty` 的 `#5a6a72` 换 `--bh-ink-500`。

`FamilyLanding.razor` 只剩 5 处 `#fff`，全换 `--bh-on-cta`。顺带修了三处**用色方向错误**（不是字面量问题，量出来的）：
`.m-label` 用 `--bh-ink-400`，亮色 3.51 / 暗色 4.73 → `--bh-ink-500` 后 **5.83 / 6.91**；`.guide-button` 底是
`--bh-brand-600`（暗色 `#5cb4d0`）压白字，改 `--bh-cta`，hover 从「更亮的 brand-700」改成 `brightness(1.08)`；
`.ob-step.active` 同样从 `--bh-brand-600` 改 `--bh-cta`。

`app.css` 侧删了 3 处：`/* ---- FamilyHome ---- */`（`.family-hero` / `.feature-card` / `.feature-item` —— 这三个类在页面里
**已无使用**）、`/* ---- FamilyLanding 家庭首页 ---- */` 整段 26 行、以及**那条泄漏的 `.section` / `.section h2` / `.section-desc`**。
`.section` 删掉是安全的：FamilyHome 自己的 `.section` 只有 `margin-bottom`，亮色下本来就是透明（背景由页面容器给），
暗色靠 app.css 那条 `#232a3b` 反而和亮色不一致。只留 `.tier-badge`（ComputePool 未令牌化）。

实测（1400×1000）：暗色 `/`（FamilyHome）卡片 `rgb(29,38,51)` = `#1d2633`、标题 10.65、`.section-title` 11.82、
`.core-value-text` 7.39；暗色 `/family`（FamilyLanding）摘要卡 `#1d2633`、`.summary-value` 13.74、`.m-label` 6.91。
「浅色大块」计数：暗色 `/family` = 0，暗色 `/` = 1 —— 那一个是**二维码图片本身的白底**，属正常。
基线 **141 → 126**（26 → 24 文件）。

**第十五批（同日）**：Checkin 6→0，并修掉「链接色压住按钮色」这个坑（`app.css` −32 行）

`Checkin.razor` 的样式其实早就令牌化了，6 处字面量都在边角上，但每一处都踩到同一个雷：**用 `--bh-brand-*` 当底色**。
`.cta-btn` 底 `--bh-brand-600` + `#fff` 字，暗色 brand-600 是 `#5cb4d0`，白字只有 **2.4**；`.retry-btn` 用
`--bh-danger`（暗色浅粉 `#e58a86`）当底配白字，同样糊。改法统一：`--bh-cta` / `--bh-on-cta`、`--bh-danger-solid` / `--bh-on-danger`。
`.makeup-toast` 更隐蔽——底是 `var(--bh-ink-900)`，暗色下 ink-900 翻成 `#eef4f7`（近白），配 `#fff` 字＝**看不见**，
改用 `--bh-code-bg` / `--bh-code-fg`（明暗都是深底浅字）。另外 `.cal-cell.checked` 的 `#f0dcb4` 与 `.checkin-error` 的
`#f2cfcd` 两条浅色边框改用 `color-mix(in srgb, var(--bh-warning|danger) 4x%, transparent)`。

**新发现的坑（值得记）**：改完令牌后实测 `.cta-btn` 文字色仍是 `rgb(90,172,208)`，而 `--bh-on-cta` 明明是 `#ffffff`。
原因在 `app.css` 的暗色通用层：

```css
a:not(.btn):not(.nav-link):not(.quick-link) { color: #5aacd0; }
```

这条选择器优先级 **0,4,0**（还套在 `[data-bs-theme="dark"]` 里），而页面里 `.cta-btn { color: var(--bh-on-cta) }` 只有 **0,1,0**。
CTA 按钮是 `<a>` 而不是 `<button>`，于是被当成普通链接染成青色——之前用 `.cta-btn { … !important }` 硬盖，就是为了绕过它。
本批把 `.cta-btn` / `.guide-button` / `.section-link` 加进 `:not()` 名单，同时删掉那条 `!important` 临时覆盖。
`.cta-btn` 现在明暗都实测 **4.58**，`hover` 从「换成更亮的 brand-700」改成 `brightness(1.08)`（原来暗色下 hover 反而更糊）。

`app.css` 侧删两处：`/* Checkin 学习打卡 */` 整段 29 行、`/* 全局 cta-btn */` 的 `!important` 覆盖 3 行。
`Dashboard.razor` 的第二处 `.cta-btn` 定义也从 `--bh-brand-600` 改成 `--bh-cta`。

实测（1400×1000）：暗色 `/checkin` `.streak-section` `#1d2633`、`.cal-cell` `#222c3a`、`.streak-num` `rgb(224,170,85)`；
CTA 文字 `#ffffff` 压 `#1d7f9e` = **4.58**（明暗同）；「浅色大块」暗色 0。基线 **126 → 120**（23 文件）。

**遗留（量出来但本批没动）**：暗色 `/checkin` 的 `.empty-state` 底仍是 `#232a3b`，而页面令牌写的是 `--bh-surface-2`（`#222c3a`）。
来源是通用层的 `.loading-state, .empty-state, .placeholder { background: #232a3b }`（0,2,0）。色差极小、对比度无问题，
但同样是「通用层压掉令牌」，属于 2.1 要整段处理的范围，记在这里。

**第十六批（同日）**：ComputePool 7→0，新增 `--bh-success-ink`，最后一块遗留规则也清了

`ComputePool.razor`（路由 `/compute`，不是 `/compute-pool`）7 处全是「状态色字面量」：`.node-status.ok` 的 `#2e7d32`、
`.down` 的 `#c62828`、`.tier-badge` 的 `brand-500` 字、`.fastest-badge` 的 `#e65100`、`.recommend-badge` 的 `#2e7d32`，
以及 `.tps-bar` 渐变尾色 `#4db8d9`。全部换语义令牌；两条 `[data-bs-theme="dark"] .xxx-badge` 覆盖因为令牌自己会翻转，直接删掉。

**新令牌 `--bh-success-ink`**（亮 `#1f6b43` / 暗 `#7fd6a3`）。原因是量出来的：`.node-status.ok` 原本用 `--bh-success`，
亮色 `#2f8f5b` 压合成后的卡片底 `#ecf3f6` 只有 **3.60**；换成 `--bh-success-solid`（`#2a7d50`）也只有 4.44，而且它明暗同色，
暗色下压 `#17212d` 反而掉到 3.17。所以补一个**专用于「浅底绿字」**的 ink 令牌：改完 **5.77 / 9.33**。

**顺便把最后一条遗留规则删了**：`app.css` 里那段「遗留通用规则（原 HardwareBenchmark / ModelBenchmark 页面已删除）」
原本留了 `.section` 三条 + `.tier-badge` 一条。`.section` 在第十四批随 FamilyHome/FamilyLanding 令牌化已经删掉，
`.tier-badge` 这轮因为 ComputePool 自己定义了徽章样式、Settings 也早令牌化，一并删除——
所以那段注释块整体消失。同时删掉 `/* HardwareBenchmark 补充 */` 下 6 行 `.machine-card.tier-*`（`.machine-card` 全仓 NONE，纯死代码）。

**度量方法修正（重要）**：这轮最初量出 `.tier-badge` 只有 2.06 / 1.70、`.node-status.ok` 只有 1.0 之类的假数字，
原因是把 `rgba(46,139,175,0.15)` 的半透明底当成了不透明底、且没有沿 DOM 逐层合成。
正确做法是**从 body 往下逐层 alpha 合成**到目标元素为止。合成后真值：`.tier-badge` **7.18 / 4.96**、
`.node-status.down` **6.43 / 4.55**。前几批踩过的同类坑（半透明底、渐变）这次换了写法彻底解决了。

实测（1400×1000，`/compute`）：暗色「浅色大块」= 0；`.tier-badge` 7.18 / 4.96；`.node-status.ok` 9.33 / 5.77；
`.down` 6.43 / 4.55。基线 **120 → 113**（22 文件）。


**第十七批（同日）**：KnowledgeGenerate 16→0，两处 `!important` 覆盖一起删

`KnowledgeGenerate.razor`（`/generate`）有两个 `<style>` 块：旧层（306–423）与 2026 精修层（931–1047）。
精修层已经令牌化了 `.ai-model-selector` / `.model-option(+hover/selected)` / `.topic-card(+hover)` / `.topic-cat`，
旧层里真正还在供样式的是 `.form-group label`、`.model-options`（布局）、`.tag`、`.tag-default`、`.topic-title`、`.topic-desc`。
这些全部换成令牌（`white`→`--bh-surface`、`#e0ecf4`→`--bh-brand-50`、`#2c3e50`→`--bh-ink-900`、`#8a97a0`→`--bh-ink-500`、
`rgba(0,123,255,…)` 阴影→`color-mix(brand-500)`），并删掉标记里**从未使用**的 `.tag-paid` 整条。

`app.css` 里两段 KnowledgeGenerate 覆盖同时删除：`/* ---- KnowledgeGenerate ---- */`（9 行，含 `.tag-default` / `.tag-paid` / `.new-vault-hint`）
与末尾的 `/* ---- KnowledgeGenerate 灵感主题卡片网格 ---- */`（7 行，`!important` 版）——令牌化之后它们只会和页面抢。

**新认识**：`.tag-default`（「默认」小徽标）第一版改成 `--bh-neutral-solid` 底 + `--bh-on-dark` 字，亮色只有 **4.09**（0.7rem 小字不达标）。
改成 `--bh-surface-3` 底 + `--bh-border` 边 + `--bh-ink-700` 字后：亮 **10.72** / 暗 **9.85**。

实测（`/generate`）：`.topic-title` 16.30 / 13.74、`.topic-desc` 6.11 / 7.47、`.topic-cat` 6.10 / 8.05、`.tag-default` 10.72 / 9.85。基线 **113 → 97**（21 文件）。

**第十八批（同日）**：LocalModels 13→0，整段手写暗色块删除

`LocalModels.razor`（`/local-models`）的 13 处全在一个 `<style>` 里，末尾还带着一段 `[data-bs-theme="dark"]` 嵌套覆盖。
换令牌后那段暗色块**整段多余**（令牌自己翻转），直接删掉——这是本次最干净的一种「清」法。

`--bs-*` 兜底写法（`var(--bs-secondary-bg, #f5f7fa)`）一并换成 `--bh-*`：`.prompt-card` → `--bh-surface-2`、
`.prompt-text`（代码块）→ `--bh-code-bg` / `--bh-code-fg`、`.loading-spinner` / `.model-id-text` → `--bh-ink-500`、
`.tool-generic` → `--bh-surface-3` / `--bh-ink-700`。`.tool-oms` 徽标改用 `--bh-success-solid` 底 + `--bh-on-cta` 字（**5.06** 明暗一致）。

实测（`/local-models`）：`.prompt-card-desc` 5.83 / 6.91、`.prompt-text` 13.13 / 9.70、`.model-id-text` 5.68 / 8.29、`.tool-oms` 5.06 / 5.06。基线 **97 → 84**（20 文件）。

**第十九批（同日）**：Health 9→0，顺手修掉全局表头色（所有页面受益）

`Components/Pages/Health.razor` 里那段 `/* 暗色模式 — 健康检查页专属覆盖 */` 全是 `rgba(255,255,255,0.0x)` 与 `#c0c8d0` / `#2d3548` / `#232a3b` 的硬编码。
全部换成 `--bh-surface{,-2,-3}` / `--bh-ink-700` / `--bh-border{,-strong}` 后，明暗都自动正确（`!important` 保留，因为压的是 Bootstrap 工具类）。

**顺带发现并修掉一个全局问题**：`app.css` 里 `.table > thead th { color: var(--bh-ink-400) !important }`，
亮色 `#738898` 压 `--bh-surface-2` 只有 **3.51**（全站所有表格表头都在这个值上）。改成 `--bh-ink-500` 后亮 **5.83** / 暗 **6.91**。

实测（`/health`）：`.table-light th` 5.83 / 6.91、`.health-arch-diagram` 5.83 / 6.91、状态标签 14.63 / 9.85、`.progress` 13.90 / 7.67。基线 **84 → 75**（19 文件）。

**第二十批（同日）**：QRToolPanel 9→0，新增 `--bh-qr-bg`

二维码必须**始终白底**（扫码识别率），所以不能让它跟着暗色翻。做法是新增令牌 `--bh-qr-bg: #ffffff`（明暗同值，带注释说明原因），
`app.css` 的 `:root` 与 `[data-bs-theme="dark"]` 各一份。其余 8 处：`#888`×2 → `--bh-ink-500`、`#c8d4dc` → `--bh-border-strong`、
聚焦环 `#80bdff` + `rgba(0,123,255,.2)` → `--bh-brand-500` + `color-mix`、`.name-save` → `--bh-success-solid` / `--bh-on-cta`、
`.name-save-msg.success` → `--bh-success-ink` + `color-mix`。

**这个文件有两个 `<style>` 块，同一选择器定义了两次**：`.info-label` 在 689 行是 `#888`、在 806 行是 `--bh-ink-400`，后者赢，
所以「只改第一处」会得到亮色 **3.68** 的假结论。改成两处都 `--bh-ink-500` 后才是 **6.11** / **7.47**。

实测（`/qr-tool`）：`.info-label` 6.11 / 7.47、`.info-value` 16.30 / 13.74、二维码容器白底保持白（明暗一致）。基线 **75 → 66**（18 文件）。

**第二十一批（同日）**：ServerMessages 8→0，页面私有变量体系整体映射到全局令牌

`ServerMessages.razor`（`/server-messages`）是一套**页面私有的 `--msg-*` 变量**（亮色一套、`[data-bs-theme="dark"]` 再一套，共 20 行）。
把亮色那套直接映射到全局令牌后，暗色那套变成完全相同的内容，于是**整块删除**：
`--msg-border` → `--bh-border`、`--msg-surface-alt` → `--bh-surface-2`、`--msg-in-bubble` → `--bh-surface-3`、
`--msg-text` → `--bh-ink-900`、`--msg-muted` → `--bh-ink-500`、`--msg-out-bubble` → `--bh-cta`、`--msg-out-text` → `--bh-on-cta`、
`--msg-hover` / `--msg-active` → `color-mix(brand-500 8% / 16%)`。另外 `.server-msg-peer.active` 的 `rgba(46,139,175,0.4)` 与第二块里的
`rgba(46,147,181,0.16)` 也换成 `color-mix`。

**这轮最有价值的一条**：`--msg-out-bubble` 原来明暗都是 `--bh-brand-500`（暗色 `#49a4c2`），白字压上去只有 **2.85**；
换成 `--bh-cta`（明暗同色 `#1d7f9e`）后是 **4.58**，和不达标的「白字压亮底」是同一个坑，只是藏在自己的变量体系里。

实测（`/server-messages`，气泡为注入同名 DOM 后测量，因为真机无对话数据）：
`.peer` 11.90 / 11.58、`in` 气泡 14.68 / 11.69、`out` 气泡 4.58 / 4.58、气泡时间 5.83 / 6.91。基线 **66 → 58**（17 文件）。

---

---

## 零、怎么复现本文的结论


**第二十二批（同日）**：FamilyBudget / PromptTemplates 各 6→0（两个确认框共用同一套样式）

两页的删除确认框是复制粘贴的同一份 CSS，6 处字面量完全相同：`background: white` → `--bh-surface`、
`#c94c4c` → `--bh-danger`、`.btn-secondary` 的 `#5a6a72`+白字 → `--bh-neutral-solid` + 白字、
`.btn-danger` 的 `#c94c4c`+白字 → `--bh-danger-solid` + `--bh-on-danger`。

**踩坑记录（判断是否符合真实渲染）**：确认框在有记录时才能点出来，`FamilyBudget` 当前 0 笔记录，所以是**注入同名 DOM** 测的。
第一版注入写成 `<button class="btn-secondary">`，少了 Bootstrap 的 `.btn` 类，量到的其实是「页面规则命中」的假值；
改回真实结构 `<button class="btn btn-secondary">` 后才是真实结果。结论：**注入测量必须照抄标记里的完整 class**，否则测的是样式表而不是页面。

**新认识**：`.btn-secondary` 用 `--bh-neutral-solid` 底时，文字用 `--bh-on-dark`（rgba 白 0.9）只有 **4.09**；
换成 `--bh-on-cta`（纯白）后是 **5.62 / 7.50**。`--bh-on-dark` 是给「卡片上的浅色字」用的，实心按钮一律用 `--bh-on-cta`。

实测：`h3` 5.10 / 6.03、`.btn-secondary` 5.62 / 7.50、`.btn-danger` 5.10 / 6.48。基线 **58 → 46**（15 文件）。

**第二十三批（同日）**：Login 3→0（新增固定视觉令牌）、LogErrors 6→0

登录页是**固定视觉**（深青墙 + 白卡），本来就不该跟着主题翻转。做法是新增 3 个只定义在 `:root` 的令牌：
`--bh-login-wall`（整条 160deg 渐变）、`--bh-login-card`、`--bh-login-logo-bg`，注释里写清「固定视觉，不跟随明暗」。
这样守卫照样能过，语义也比「加白名单」清楚。

`LogErrors.razor` 与第二十二批同构（同一套确认框），6 处按同样口径清零。实测（`/log-errors`）：`h3` 5.10 / 6.03、按钮 5.62 / 5.10 / 7.50 / 6.48。
基线 **46 → 37**（13 文件）。

**第二十四批（同日）**：Studio / StockAdvisor 各 5→0

`Studio.razor` 是 `.studio-step-mark` 的三态圆点与 `.studio-tab.active`、缩略图删除按钮：
`var(--bs-success)`+`#fff` → `--bh-success-solid`+`--bh-on-cta`；`var(--bs-primary)` → `--bh-cta`；`var(--bs-danger)` → `--bh-danger-solid`+`--bh-on-danger`。
实测 `.studio-tab.active` bg `rgb(29,127,158)` + 白字，明暗一致。

`StockAdvisor.razor` 的 5 处里 2 处是 `<polyline stroke="#0d6efd">` / `stroke="#adb5bd"`（NAV 走势线）。
**SVG 表现属性内不能用 `var()`**，所以改成 `style="stroke: var(--bh-brand-500); stroke-width: 1.5"`；另外 3 处在注释里（守卫把注释里的 hex 也算违规），改写成不带 hex 的文字。

基线 **37 → 27**（11 文件）。

**第二十五批（同日）**：MasterStage 5→0、MedicalRecords 3→0，新增 `--bh-warning-ink`

`MasterStage.razor` 4 处 `color: #fff` 压在 `--master-stage-dot-{completed,current}` 上、1 处 `.btn-outline-danger:hover` 的 `#dc3545`。
全部换 `--bh-on-cta` / `--bh-danger`。**同时修了一个暗色隐患**：`--master-stage-dot-current` 原本挂 `--bh-brand-500`（暗色 `#49a4c2`），
白字压上去只有约 2.4，改成 `--bh-cta`（明暗同色 `#1d7f9e`）才是 4.63。

`MedicalRecords.razor`：`#ffc107` → `--bh-warning`、两条标签边框 `#f0dfbc` / `#cfe9da` → `color-mix`。
**新令牌 `--bh-warning-ink`**（亮 `#8a5a12` / 暗 `#e0aa55`）：`.medical-tag-warn` 用 `--bh-warning` 压 `--bh-warning-bg` 只有 **3.48**，
换 ink 后 **5.41**；顺带把 `.medical-tag-success` 也提到 `--bh-success-ink`。

基线 **27 → 19**（9 文件）。

**第二十六批（同日）：1.5 归零**——8 个文件一次清完，基线 **19 → 0**

| 文件 | 处数 | 改法 |
|---|---|---|
| `ApiCallPerformanceTab` / `ComponentPerformanceTab` / `E2EPerformanceTab` | 各 3 | `--bs-table-bg/-color`、`.table-light th`、`.sticky-top`、`.bg-body-tertiary` 四条 `[data-bs-theme="dark"]` 覆盖全部改用 `--bh-surface{,-2,-3}` / `--bh-ink-700` |
| `ServiceUnavailable` | 2 | `.command-block` 原本 `background: --bh-ink-700` + 字 `#c8d4dc`（暗色下 ink-700 是浅色，浅底浅字）→ `--bh-code-bg` / `--bh-code-fg` |
| `ImageRecognition` | 2 | `#ccc` → `--bh-ink-300`（占位图标）、`#666` → `--bh-ink-500` |
| `Learn` | 2 | 选项边框 `#b9e0ca` / `#f0cbc9` → `color-mix(success/danger)` |
| `LearnGenerate` | 1 | `rgba(255,193,7,.12)` + `#ffc107` → `color-mix(warning 12%)` + `--bh-warning` |
| `NoteDetail` | 2 | 内联 `color:#888` → `--bh-ink-500`；内联警示条 `#f5eee0`/`#d4a574` → `--bh-warning-bg` + `color-mix(warning 45%)` |
| `PairingRequestModal` | 1 | 渐变尾色 `#257a9e` → `--bh-brand-700` |

抽查 `/service-unavailable`、`/learn`、`/image-recognition` 明暗各一遍，无浅色块残留、`bh` 命令块深底浅字正常。

**1.5 至此全部完成**：`scripts/webui-colors-baseline.txt` 现在是 `0 个文件，合计 0 处`。
**下一步要做的是 2.1**（`app.css` 通用层那 ~300 行按页面散写的历史规则），它才是「两套变量体系」的最后一块。

| 手段 | 说明 |
|---|---|
| 暗色审计 | Playwright（`channel: 'msedge'`，用系统 Edge 免下载 chromium）遍历 15 个页面，`data-bs-theme="dark"` 后逐元素取 `getComputedStyle`，找「自身背景亮度 > 0.55 的浅色块」与「文字对比度 < 4.5（WCAG AA）」。本文的浅色块与对比度数字全部来自这一轮审计 |
| 对比度 | 按 WCAG 2.x 相对亮度公式手算，不依赖工具的内置判定 |
| 代码事实 | 直接 grep 源文件并给出**行号**；改代码前请先按行号复核（行号会随改动漂移） |
| 脚本 | 审计脚本是临时的、已删除。复查时按上面的口径重写一个即可（用完即删，别给 .NET 仓库留 `package.json`） |

---

## 一、P0：会让界面「看不清 / 看错」的问题

### 1.1 暗色下 `.enhanced-select-chip` 未选中态几乎看不见（对比度 1.92）【已修 2026-12-10】

**现象**：`/achievements`、`/stock-advisor` 等页面的「chip 式下拉」（由 `wwwroot/js/enhanced-select.js` 把 `<select>` 换成按钮组）里，**未选中的选项在暗色下是深灰字压深灰底**。审计实测：

```
ratio=1.92  fg=rgb(74, 88, 96)  bg=rgb(34, 44, 58)  button.enhanced-select-chip :: '解锁成就数'
ratio=1.92  fg=rgb(74, 88, 96)  bg=rgb(34, 44, 58)  button.enhanced-select-chip :: '价值投资（低估值/高ROE）'
```

1.92 意味着**基本读不出来**——这不是「有点淡」，是用户会直接以为那几个选项不存在。

**根因**：`app.css:1152` 的 `.enhanced-select-chip` 把颜色**写死成 `#4a5860`**（一个为浅色底设计的深灰），背景却用 `var(--bh-surface-2)`（暗色下会翻成 `#222c3a`）。颜色是硬编码、背景是变量，两者不跟随同一套主题。

**影响面**：所有用到 enhanced-select 且选项 > 4 个的页面（chip 模式）。`enhanced-select.js` 是全局脚本，所以这不是个别页面问题。

**建议做法**：把 `color` 改成变量（如 `var(--bh-ink-700)` / 新增 `--bh-chip-text`），明暗各给一档；**不要**只在暗色块里加一条 `[data-bs-theme="dark"] .enhanced-select-chip { color: ... }` —— 那只是把「硬编码颜色」换成「硬编码暗色」，下次有人改基础规则又会漂。

**验收**：审计脚本对 `.enhanced-select-chip`（未选中）不再报 < 4.5；浅色下对比度不回退（现值 `#4a5860` on `#f7fafb` = 7.01，改变量后浅色仍需 ≥ 4.5）。

**工作量**：0.2 天（含回归）。

---

### 1.2 暗色下 chip / 标签的「白字压亮底」三处不达标【已修 2026-12-10】

同一类问题的三个实例，都是**前景写死白色、背景用品牌色变量，暗色下品牌色变亮**导致：

| 元素 | 前景 | 背景（暗色实测） | 对比度 | 位置 |
|---|---|---|---|---|
| `.enhanced-select-chip.selected` | `#fff` | `--bh-brand-500` 暗色 = `#49a4c2` | **2.85** | `app.css:1172` |
| `.filter-chip.active`（`/browse` 的「全部」） | `#fff` | `#5cb4d0` | **2.36** | 页面内 `<style>` |
| `.view-tab.active`（`/leaderboard` 的「和自己比」） | `#fff` | `#49a4c2` | **2.85** | 页面内 `<style>` |

**根因**：`--bh-brand-500` 在暗色块（`app.css:2511`）被定义成 `#49a4c2`（比浅色版的 `#2e93b5` 更亮），但压在它上面的文字仍是纯白。**顺带一提：浅色下这个组合也不达标**——白字压 `#2e93b5` 只有 **3.53**，同样是 bug，只是没暗色这么刺眼。

**建议做法**：给「品牌色底 + 文字」定一个专用前景变量（如 `--bh-on-brand`），明暗各给一档；或让这三处统一改用 `--bh-cta`（`#1d7f9e`，白字 4.58 达标）。二选一即可，别混着改。

**验收**：审计里 `.selected` / `.active` 类元素不再报 < 4.5；浅色模式同样过线（顺手修掉浅色的 3.53）。

**工作量**：0.3 天。

---

### 1.3 暗色下 `.text-muted` 停在 3.53，全站约 40 处【已修 2026-12-10】

**现象**：审计在 8 个页面报出 `text-muted` 系列对比度不足，聚合后是全站最大的一类：

```
10x ratio=3.53  fg=rgb(112,128,144)  text-muted
 7x ratio=3.53  fg=rgb(112,128,144)  small text-muted
 5x ratio=3.53  fg=rgb(112,128,144)  form-label small text-muted
 ... 合计约 40 处
```

**根因（有两处定义，且互相矛盾）**：

- `app.css:1539`（暗色块内）写 `.text-muted { color: #708090 !important; }` —— 带 `!important`；
- `app.css:1675`（同一个暗色块内）写 `.text-secondary, .text-muted, .small-text, ... { color: #91a0b0; }` —— 不带 `!important`。

后者其实是**正确**的（`#91a0b0` on 卡片 `#232a3b` = **5.36** 达标），但被前者的 `!important` 压掉了。**这是一个「两个规则打架、`!important` 赢了」的历史遗留**，不是缺规则。

**建议做法**：删掉 1539 那条 `.text-muted` 规则（`!important` 一并去掉），让 1675 的统一规则生效。**不要**把 1539 改成 `#91a0b0 !important` —— 那只是把打架换成另一处打架。

**验收**：审计里 `text-muted` 系列清零；浅色下 `text-muted`（现 4.05，同样不达标）也顺带过线。

**工作量**：0.2 天（改一行 + 全站回归）。

---

### 1.4 `/not-found` 整页硬编码浅色，暗色下是「白纸黑字」【已修 2026-12-10】

**现象**：审计只在 `/not-found` 报出**浅色块**（唯一一处）：

```
/not-found | div | bg=rgb(255,255,255) | '🔍 404'
/not-found | ratio=1.32  fg=rgb(215,226,233)  bg=rgb(255,255,255)  :: '🔍'
```

**根因**：`Components/Pages/NotFound.razor` 的整页样式**全部写成 inline `style=`**：外层 `background: linear-gradient(135deg, #f5f7fa, #c3cfe2)`、卡片 `background: white`、标题 `color: #4a5860`。没有任何一处走 CSS 变量，所以主题切换对它完全无效。

**建议做法**：把 inline 样式挪进 `app.css`（或页面 scoped CSS），颜色改用 `--bh-surface` / `--bh-ink-*`。这是唯一一处「整页不跟随主题」的页面，改完暗色才真正全站一致。

**工作量**：0.3 天。

---

### 1.5 页面内 `<style>` 里的硬编码浅色背景，9 个页面没有暗色覆盖

> **当前进度（2026-12-10，已全部完成）**：基线从 528 处 / 42 文件一路降到 **0 处 / 0 文件**（共 26 批，逐批明细见下）。`scripts/check-webui-colors.ps1 -Warn` 现在是真正的零存量守卫：任何 .razor 里再出现颜色字面量都会直接失败。
> 剩下的工作不再属于 1.5，而是 **2.1**（`app.css` 通用层里按页面散写的历史规则）。

**现象**：审计**没有**报出浅色块（因为这些页面在空数据/未展开状态下不渲染那些区块），但代码层面问题很明确：

| 页面 | 硬编码浅色背景示例 | 有无暗色覆盖块 |
|---|---|---|
| `Achievements.razor` | `background: #fffbea` / `#f0fdff` / `.reward-section { background: #fff }` | **无** |
| `DailyCard.razor` | `background: #e0ecf4` / `#f5eee0` / `.tier-gold { background: #f5eee0 }` | **无** |
| `Dashboard.razor` | `.section { background: #fff }` / `#f8fafc` / `#fff7f7` | **无** |
| `KnowledgeGenerate.razor` | `background: #e0ecf4` | **无** |
| `NoteDetail.razor` | `alert` 写死 `background: #f5eee0; border: 1px solid #d4a574` | **无** |
| `LogErrors.razor` / `Tasks.razor` / `Cards.razor` | `badge bg-light text-dark` 等 | **无** |
| `BrowseVault.razor` | `background: #f5f5f5` / `#f0f2f5` | 有 4 处暗色块（覆盖不全） |

另外 `DailyCard.razor:64`、`KnowledgeGenerate.razor:138`、`NoteDetail.razor:39` 还有 inline `color:#666` / `#888`——暗色下实测对比度 **2.70**（审计在 `/generate` 抓到 `ratio=2.7 fg=rgb(102,102,102)`）。

**为什么必须记下来**：`bg-light` 那类问题本轮已用一条全局覆盖修掉（见 `app.css` 末尾），但**页面内 `<style>` 的硬编码色绕过了所有全局覆盖**——这是同一个坑的另一半，只修了一半等于留了一半。

**建议做法**：分两步，别一次铺开——① 先把「颜色字面量」统一换成变量（`--bh-surface-2` / `--bh-ink-500` / `--bh-warning-bg` 等），这一步纯机械、不改布局；② 补齐缺暗色块的页面。**不建议**给每个页面都手写一套 `[data-bs-theme="dark"]` 覆盖——变量化之后就不需要了。

**验收**：审计在**有数据**的页面上跑（造数或手动点开面板），浅色块计数为 0；`#666`/`#888` 这类字面量在 `.razor` 里清零。

**工作量**：1～1.5 天（9 个页面 + 回归）。

---

## 二、P1：工程结构问题（不改会持续产生上面那类 bug）

### 2.1 `app.css` 有两套并存的明暗变量体系，且互相覆盖

> **当前进度（2026-12-10，已落地）**：两套体系已并成一套，`app.css` 里的颜色只剩 `--bh-*` 一个来源。
>
> 1. **旧暗色覆盖层整体重写**：原来 1436–2025 那段独立维护的「暗色配色表」（约 590 行，`#232a3b` / `#2d3548` / `#c0c8d0` 这套字面量）重写成 234 行令牌版，颜色全部引用 `--bh-*`；同时删掉源码里已经不存在的死规则（`.page-link` / `.page-item` / `.tier-range` / `.tops-value` / `.comparison-table` / `.downloaded-table-*` / `.running-table-*` / `.family-card` / `.markdown-body` / `.ai-not-ready` / `.message-bubble` / `.table-striped` 共 12 条整条，另有若干逗号列表里的死项）。`git diff`：**-395 / +234 行**。
>
> 2. **删掉两组 blanket 压暗**：`[class*="tier-"] / [class*="-badge"] / .tag / .chip / .badge { filter: brightness(0.85) }` 与 `.amd / .speed-* / .btn-forgot ... { filter: brightness(0.7) }`。这两条把所有徽标统一压暗，而 `getComputedStyle` **取不到 filter 的视觉效果**——之前所有暗色对比度实测值都偏乐观了 15%～30%，删掉后实测量才等于眼睛看到的量。
>
> 3. **`--master-*` / `--layout-*` 不再自带第三套色值**：27 个 `--master-*` 变量（80 处引用）与十几个 `--layout-*` 的**变量名全部保留**（页面一行没改），取值一律指回 `--bh-*`；`--layout-main-bg` / `--layout-toprow-bg` / `--layout-toprow-border` / `--layout-sidebar-gradient` 的重复定义从这里删除，只由 v2（`app.css` 约 2100 行）提供。顺带把 `--master-accent-rgb` 的旧值 `46,139,175` 校正成 `46,147,181`（对齐 `--bh-brand-500` 的 `#2e93b5`）。
>
> **验收方式**：39 个路由 × 明暗两套 = 78 次抓取，逐元素 `computedStyle` 五元组（bg / color / border / **filter** / opacity）做改动前后 diff。结果：亮色**零变化**，暗色只有预期项变化。
>
> **实测修正**（都是改完才发现的真实缺陷）：
>
> | 位置 | 改前 | 改后 |
> |---|---|---|
> | `/checkin` `.empty-state` 暗色 | `#232a3b`（旧字面量压掉令牌） | `--bh-surface-2` |
> | `/master-stage` `.empty-state` 亮色 | `--master-text-dim`（`#aaa` → 3.68） | `--master-text-muted`（5.82 → 实测 6.11） |
> | `/settings` `.provider-url` 亮色 | `--bh-ink-400` 3.68 | `--bh-ink-500` 6.11 |
> | `/daily-card` `.no-card` 亮色 | `--bh-ink-400` 3.68 | `--bh-ink-500` 6.11 |
>
> **仍未做**：`--master-text-dim` 现值是 `--bh-ink-400`（白底 3.68），只作装饰性弱化用途，正文不要用；`StockAdvisor.razor` 见 2.2。


**事实**（脚本统计）：`app.css` 里共有 **25 个** `[data-bs-theme="dark"]` 块，其中定义变量的只有两个：

| 块 | 起始行 | 变量数 | 内容 |
|---|---|---|---|
| 块 1 | 1380 | 45 | `--master-*`（MasterStage 系列）+ `--layout-*` |
| 块 4 | 2508 | 33 | `--bh-*`（新设计体系）+ `--layout-*` |

**重复定义的变量有 3 个**，全部是布局变量：

```
--layout-main-bg        2 处：行 1413（#1a1f2e）与 行 2544（#161d28）
--layout-toprow-bg      2 处：行 1414（#232a3b）与 行 2545（rgba(29,38,51,0.88)）
--layout-toprow-border  2 处：行 1415（#2d3548）与 行 2546（var(--bh-border)）
```

**为什么是问题**：两处取值**不同**，最终生效的只有后面那个（2544–2546）。改布局底色时如果只改了 1413 那处，**页面不会有任何变化**——和本轮踩到的「`dotnet build` 改不到 `out/native`」是同一类陷阱：改动落在不生效的位置。

**建议做法**：把 `--layout-*` 收敛到**一处**（推荐并入 2508 的 `--bh-*` 体系），另一处删除；`--master-*` 若还在用就整体迁到 `--bh-*` 语义上，用不到的整块删掉。

**验收**：`grep -c` 每个 `--bh-*` / `--layout-*` 变量只出现一次（明暗各一次是正常的）；改布局底色只改一处即可生效。

**工作量**：0.5 天。

---

### 2.2 `StockAdvisor.razor` 仍在 3244 行，且有页面级 `<style>` 覆盖全局规则【样式已收敛 2026-12-10，正文拆出独立组件】

**事实**：`StockAdvisor.razor` 现有 **3244 行**（第七轮抽走三个面板后是 3056，之后又涨回来了）。页面内的 `<style>` 里有 `.card .form-label { color: var(--bh-ink-400) }`——这条规则**覆盖了全局 `.form-label`**，本轮就是它把标签对比度压到 3.49（已改为 `--bh-ink-500` 修掉）。

**为什么值得记**：页面级 `<style>` 里写「看起来像全局」的规则，改的人不知道它会跨组件生效。这是第 1.5 条（硬编码色）之外的另一条污染路径，而且更隐蔽——它用的是变量，看起来很规范。

**建议做法**：继续第七轮未完成的拆分（`STOCK_NEXT_STEPS.md` 第 11 条明确记着「其余 11 个面板未拆」）；拆分时把页面级 `<style>` 里的**通用选择器**（`.card .form-label`、`.table`、`.badge` 这类）上移到 `app.css`，页面级只留真正页面独有的类。

**工作量**：1 天（第七轮已估过剩余量）。

> **当前进度（2026-12-10，样式部分已处理，拆分未动）**：
>
> 1. **`<style>` 收敛到页面根节点**：给页面套了一层 `<div class="sa-page">`，110 行样式里的选择器全部加上这个前缀（`.card.mb-4` / `.card .table` / `details` / `.loading-spinner` / `.text-muted.small.mt-4` 之类不再以裸名出现）。之前这些裸名会以 0,4,0 的优先级盖掉 `app.css` 的同名规则——本页表头的 `ink-400` 就是这么把全局刚修好的 `ink-500` 又压回 3.51 的。
> 2. **两处真实低对比度**：`.card .table > thead th` 从 `ink-400`（3.51）改 `ink-500`；文末免责声明 `.text-muted.small.mt-4` 从 `ink-400`（3.68）改 `ink-500`（实测 5.68 / 8.29）。
> 3. 顺手确认：页面所有 `.card` / `details` 都在 `.sa-page` 内（探针实测「页面外命中数 = 0」），所以这次收敛不会有元素掉样式。
>
> 4. **渲染冒烟测试 + 页面壳拆分（2026-12-10 补做）**：先写 `tests/Baihua.Family.Tests/Web/StockAdvisorRenderTests.cs`，用框架自带的 `Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRenderer` 渲染整页（**没有引 bUnit**，零新增 NuGet 依赖），断言「空数据下渲染完成 + `.sa-page` / `card mb-4` / `form-select` / `text-muted small mt-4` 四个锚点都在」。
>    写的过程中撞到两堵墙，都记下来：
>    - **`@rendermode InteractiveServer` 无法静态渲染**：`HtmlRenderer` 走到 `Renderer.ResolveComponentForRenderMode` 直接抛 `NotSupportedException: the current platform does not support the render mode 'InteractiveServerRenderMode'`。所以测试不能直接渲染页面类型。
>    - **`Program` 二义性**：`Baihua.Web` 与 `Baihua.Server` 都有顶层 `Program`，测试项目一引用 `Baihua.Web`，既有的 Mvc.Testing 用例立刻 CS0433。解法是 csproj 里的 `<ProjectReference ...><Aliases>webui</Aliases></ProjectReference>`，测试文件首行 `extern alias webui;`，类型写成 `webui::Baihua.Web.Components.Stock.StockAdvisorPage`。
>    - 于是顺手做了**页面壳 / 正文分离**（这一步本身就是拆分的第一步，也是测试唯一的落地缝）：`Pages/StockAdvisor.razor` 现在只剩 **14 行**——`@page` + `@rendermode` + `<StockAdvisorPage />`；3252 行正文（`@using`/`@inject`/`<PageTitle>`/markup/`@code`/`<style>`）原样搬到 `Components/Stock/StockAdvisorPage.razor`，是纯搬移，没有改任何逻辑。好处：正文组件没有 `@rendermode`，可以被 HtmlRenderer 直接实例化，后面按卡片再拆时每一步都有冒烟测试兜着。
>
> **验收**：`dotnet test --filter StockAdvisorRenderTests` 通过；全量 **1840 个**测试全绿（原 1839 + 新增 1）；`bh build webui` 后 `sa2-probe.js` 实测与拆分前完全一致——表单标签 6.11 / 7.47、免责声明 5.68 / 8.29、`.sa-page` 根节点存在、页面外 `.card` / `details` 命中数均为 0；明暗截图显示持仓卡从「AI 正在拉取行情」加载态走到了完整的空态（总资产 0 / 可用现金 0 / 诊断入口全渲染），说明组件确实挂载并跑完了 `OnInitializedAsync`。
>
> **拆分没做完的部分**：正文组件仍是 3252 行，按卡片（持仓表 / 分析条件 / 建议列表 / 流水 / 诊断）进一步切分没做。原因不变——本页**没有持仓数据**，`@if` 分支里绝大部分 markup 永远不会渲染，切分前后没有可对比的基准。下一步是造 3～5 条持仓 + 流水种子数据，让持仓表、集中度、卖出评估这些分支真的渲染出来，再把冒烟测试的锚点从「四个 class」升级成「每个卡片各一组锚点」。
>
> 5. **种子数据 + 快照锁（2026-12-10 再补，拆分的前置条件②已到位）**：种子数据不写库、只在测试里构造 —— `SeededPortfolio()` 造 4 条持仓刻意让每个分支各命中一次：
>    - **跨账户**：600036 在招行 3000 股、华泰 1000 股 → 权重单元格多出「跨账户合计」小字，敞口表合并成一行
>    - **超配**：600036 合计 47% → 敞口表权重加 `fw-bold`、给出建议卖出金额
>    - **三种动作徽标**：hold / reduce / review 各一条；**有报价 / 无报价**各一条（无报价那条现价与盈亏要落回「—」而不是 0）；**盈利 / 亏损**各一条
>    - 另加 2 个账户汇总、2 笔现金、1 条组合级提示
>    数值保证自洽（市值 = 股数 × 现价，权重 = 市值 ÷ 总资产），所以「表格里的数字看起来对不对」也能顺带看出来。**没有往真实账本里灌数据**——本机账本是真在用的，测试用假数据不该留痕。
>
>    在此之上加了**快照锁** `种子组合渲染快照不变`：把种子组合渲染出的整段 HTML 归一化（去行尾空白/空行、抹平渲染时刻的时间戳）后与 `tests/Baihua.Family.Tests/Web/Snapshots/StockAdvisor-seeded.html`（约 23 KB）逐行比对，不一致时报第一处差异及前后 320 字符上下文。有意改 markup 后重生成：`BAIHUA_REFRESH_SNAPSHOTS=1 dotnet test --filter 渲染快照`。
>
>    为什么值得多这一层：锚点断言只能证明「那十几处还在」，拆组件最容易犯的错恰恰是「锚点都在、但某行顺序或某个 class 悄悄变了」。**快照本身也验证过是真的会红**：临时把持仓行的 `badge` 改成 `badgeXX`，锚点用例与快照用例同时失败（2 红），`git checkout` 回滚后 3 绿。
>
> **验收（第二轮）**：`StockAdvisorRenderTests` 3 个用例全绿；全量 **1842 个**测试通过（原 1839 + 3）；颜色守卫 78 个 `.razor` 仍零违规；快照连跑两次结果一致（时间戳已归一化，不会因为跨分钟跑就飘）。
>
> **拆分本身仍未做，但闸门齐了**：现在拆任何一块，只要 markup 有非预期变化就会立刻红。剩下的工作是把 3252 行按卡片切出去（持仓表 → `StockPortfolioTable`、敞口表 → `StockExposureTable`、分析条件 → `StockStrategyForm` …），每切一块跑一次测试 + 快照重生成确认 diff 只含「挪走」的内容。
>
> 6. **第一块已切出：`StockPortfolioTable`（2026-12-10）**。把「复制持仓按钮 + 持仓表 + 跨账户敞口表」（原 189–280 行、92 行 markup）搬到 `Components/Stock/StockPortfolioTable.razor`（136 行，含 `@code`），页面只留一行调用：
>    ```
>    <StockPortfolioTable Holdings="_portfolio.Holdings" Exposures="_portfolio.CodeExposures"
>                         OnEdit="StartEdit" OnSell="StartSell" OnDividend="StartDividend"
>                         OnBonus="StartBonus" OnDelete="RequestDelete" />
>    ```
>    边界划法：**子组件不碰账本状态**——不注入 `IApiService`、不发请求、不改页面字段，五个动作全部通过 `EventCallback<StockHoldingDto>` 回传给页面。`HoldingCsvHeaders` / `HoldingCsvRows` 两个导出成员跟着搬走（页面侧已删），`StockUiText.ActionLabel(L, ...)` 从子组件自己注入的 `IStringLocalizer` 取。
>
>    **验收（关键）**：切完**没有重新生成快照**，`种子组合渲染快照不变` 直接通过——说明归一化后的 HTML 逐字节一致，这次拆分对渲染结果零影响。这是快照锁第一次真正发挥作用。全量 **1842 通过**；`sa2-probe.js` 明暗实测与拆分前一致（15.43 / 11.58、5.68 / 8.29、0 / 0）。
>
>    **进度**：`StockAdvisorPage.razor` 3252 → **3140 行**，`Pages/StockAdvisor.razor` 14 行。剩下的卡片（分析条件表单、建议列表、流水、诊断/对账/复盘等弹层）仍在大文件里，下一步按同样套路逐个切。
>
> 7. **第二块：`StockSuggestionCard`（AI 建议结果卡 + 交易计划表，2026-12-10）**。先把种子数据补到「结果卡非空」，再切组件 —— 顺序很重要：**先让快照覆盖到要切的代码，再切**，否则切完快照照样绿，等于什么都没验证。
>    - 种子加 3 条推荐（分数 92 / 71 / 55，跨过 80 与 60 两档，进度条绿/蓝/黄各一），快照 23.8 KB → **26.3 KB**，`600036` 出现次数 3 → 4。
>    - 切出 `Components/Stock/StockSuggestionCard.razor`（181 行）：推荐表 + 「算交易计划」按钮 + 交易计划表（含口径 `details`）。参数只有 6 个（Result / TradePlan / PlanLoading / PlanError / Tab / Condition）+ 1 个回调，仍然不注入 `IApiService`、不发请求。
>    - **快照在这块抓到两个真 bug**，都是我写调用点时的同一个错：Razor 里**字符串参数必须写 `@`**，否则当成字面量——
>      - `Condition="ConditionLabel()"` → 页面上的条件徽标直接显示成字符串 `ConditionLabel()`
>      - `PlanError="_planError"` → 本该隐藏的错误行渲染出字面量 `_planError`
>      两次都是「编译通过、锚点用例通过，只有快照红」。这正是快照值得存在的理由：锚点只能说「这些还在」，说不了「有没有多出或写错什么」。
>    - **验收**：修正后**未重生成快照**，用例直接通过 → 渲染逐字节一致。全量 **1842 通过**；颜色守卫 80 个 `.razor` 零违规；`sa2-probe.js` 明暗仍是 15.43 / 11.58、5.68 / 8.29、页面外 0 / 0。
>
>    **进度**：`StockAdvisorPage.razor` 3252 → **2990 行**；已切出 `StockPortfolioTable`(136) + `StockSuggestionCard`(181)。交易计划表本身没被快照覆盖（要点击才渲染，静态渲染点不了按钮），这一块靠锚点之外的代码审阅 + 线上手点是缺口，记在这里。
>
> 8. **第三块：`StockAnalysisCard`（分析条件卡，2026-12-10）**。这块和前两块性质不同：**它是表单，有 5 个双向绑定值**，静态渲染证明不了「绑定还活着」——快照只能证明初值渲染对，证明不了选了下拉之后页面字段真的变了。所以这轮加了一道**真点击验证**（Playwright 驱动本机 webui）：
>    - 组件 145 行；参数用 `@bind-Strategy` / `@bind-Industry` / `@bind-Horizon` / `@bind-Prompt` / `@bind-SelectedHistory` 五个双向绑定 + 5 个动作回调，仍不注入 `IApiService`。
>    - 原来 `@bind:event="oninput"` 的提示词输入框改成 `value="@Prompt" @oninput=...`；原来 `@bind` + `@bind:after="OnHistorySelected"` 的历史提示词下拉改成 `@onchange` 里**先落值再回调**（顺序不能反，页面的 `OnHistorySelected` 读的就是刚落下的那个值）。
>    - 快照又抓到一个「漏 `@`」：`Tab="_tab"` → 买入按钮高亮丢失（`btn-primary` 变 `btn-outline-primary`）。这是本轮第三次同一个错，说明「字符串参数要写 `@`」在拆分里是高频陷阱，已写进本节。
>    - **交互实测**（`C:\Users\lumin\AppData\Local\Temp\sa3-bind.js`）：

| 操作 | 期望 | 实测 |
| --- | --- | --- |
| 策略下拉选「成长股」 | 结果卡条件徽标跟着变 | `综合 ｜ 全部行业 ｜ 中长期` → `成长股 ｜ 全部行业 ｜ 中长期` ✅ |
| 周期下拉选「短期」 | 同上 | → `成长股 ｜ 全部行业 ｜ 短期` ✅ |
| 点「建议卖出」 | 买入按钮降级为 outline、页面进入分析中 | `btn-primary` → `btn-outline-primary`，`.loading-spinner` 出现 ✅ |
| 提示词输入后点「默认」 | 恢复默认文案 | 输入「测试写入的内」后点默认，值 == 默认值 ✅ |

>    注：下拉被 `app.js` 增强过（原生 `select` 被隐藏），脚本用直接派发 `change` 事件驱动，验证的仍是 Blazor 绑定链路。
>
>    **进度**：`StockAdvisorPage.razor` 2990 → **2925 行**；已切出 `StockPortfolioTable`(136) + `StockSuggestionCard`(181) + `StockAnalysisCard`(145)。全量 **1842 通过**，守卫 81 个 `.razor` 零违规。
>
> **经验（后续继续拆要用）**：
> 1. **先扩种子再切**：快照没覆盖到的代码切了也等于没验证。
> 2. **字符串参数必须写 `@`**：`Condition="X()"` / `PlanError="_x"` / `Tab="_tab"` 三处都栽在这，编译都不报错。
> 3. **表单类组件光有快照不够**：初值渲染对 ≠ 绑定可用，得用真点击验一次。
> 4. **弹层类（诊断/对账/复盘/回测/备份）默认不渲染**，快照覆盖不到，切它们之前要么先给它们造一个「测试态默认展开」的入口，要么接受只有代码审阅这一层保障。
>
> 9. **第四块：`StockEvaluationCard`（持仓评估卡，2026-12-10）**。34 行 markup，参数 6 个（`@bind-Code` / Evaluating / Evaluation / Error / OnEvaluate）。这轮真正的收获不是这一块，而是**快照的空白归一化被修正了**：
>    - 组件化后 markup 层级浅一层，标签之间多出/少掉几个缩进空格，`Normalize` 只裁行尾空白时会把这种「浏览器渲染完全一样」的噪声报成差异。现在额外做了 `>(\s*\n\s*|\s{2,})<` → `><` 的折叠：**标签之间**的换行与 2 个以上空格忽略，**单个空格保留**（`</b> <span>` 那种行内分隔会影响排版，不能被抹平）。
>    - 折叠后快照 26.3 KB → 22.7 KB。为了确认「宽松了但没松过头」，又做了一次注入验证：把 `StockPortfolioTable` 里的 `badge` 改成 `badgeXX`，锚点用例 + 快照用例同时失败（2 红），回滚后 3 绿。
>    - **顺带发现一个陷阱**：注入实验一开始改的是 `StockAdvisorPage.razor`，用例全绿 —— 因为那段 markup 早就搬到 `StockPortfolioTable.razor` 了，页面里根本没有这个字符串，替换是空操作。**在子组件上重做才验证成功**。拆到这个阶段，「改哪里」本身已经需要先确认代码在哪。
>    - **切片本身零影响**：用 git 退回切片前的页面、按新归一化生成一份快照，与切片后的快照做 `Get-FileHash` 对比 —— **两个哈希完全相同**（22684 字节）。这是比「跑测试通过」更硬的证据。
>
>    **进度**：`StockAdvisorPage.razor` 2925 → **2894 行**；四个组件共 496 行（PortfolioTable 136 / SuggestionCard 181 / AnalysisCard 145 / EvaluationCard 34）。全量 **1842 通过**，守卫 82 个 `.razor` 零违规，`sa2-probe.js` 明暗不变。


---
### 2.3 前端导出仍是「后端流式 → 前端重新序列化 → data URL」【已修 2026-12-10】

**事实链**：

1. 后端 `WriteExportAsync` 已改流式（第十三轮），✅
2. 前端 `ApiService.ExportStockLedgerAsync`（`ApiService.StockPortfolio.cs:246`）用 `ReadFromJsonAsync<StockLedgerExportDto>` **整份反序列化进内存**；
3. `StockAdvisor.razor:2343` 又 `JsonSerializer.Serialize(ledger, WriteIndented = true)` **再拼一次完整字符串**；
4. 再 `Uri.EscapeDataString(json)` 塞进 `data:` URL，交给 `wwwroot/js/download-file.js`（内部只是 `link.href = dataUrl; link.click()`）。

**为什么是问题**：后端省下的内存在前端**加倍还回来**——一次完整对象 + 一次完整字符串 + 一次 URL 转义后的更大字符串。`data:` URL 还有长度上限（大账本下会静默截断或直接失败）。后端做了流式优化，端到端收益被前端抵消。

**建议做法**：改成 `fetch` 拿 `ReadableStream` → `Response.blob()` → `URL.createObjectURL(blob)` 下载，或直接让后端返回 `Content-Disposition: attachment` 让浏览器自己存。任选其一，但**不要**再走 data URL。

**验收**：导出 1000 条流水时前端内存峰值不随体积翻倍；`data:` URL 从下载链路里消失。

**工作量**：0.5 天。

---

## 三、P2：股票模块遗留（此前记录过，这里只补「还没人写下来」的）

### 3.1 告警默认不通知任何人

**现状**：5 条预置告警的 `destinations` 为空——规则会求值、会在 OpenObserve 界面里 firing，但**不通知任何人**。脚本每次运行都会警告。

**已确认的两个硬约束**（本轮实测）：

- **SSRF 防护**：目的地不能是 `127.0.0.1` / `192.168.x` / `10.x` / `localhost`（400「blocked by SSRF guard」），本机自建接收器走不通，只能用公网 webhook；
- `destinations` 的 `PUT /{name}` **只能更新**（不存在就 404），创建必须 POST 到集合；列表项没有 id、一律用 name 定位；删除仍被引用时 409，重试即可。

**怎么算做完**：用户提供一个公网 webhook，跑 `bh openobserve preset <https://...>`，然后**用真实触发验证一次**（`GET /api/v2/{org}/alerts/history?alert_id=<id>` 能看到通知记录）。这一条不做，告警就只是「界面上的红点」。

**工作量**：0.2 天（配置 + 一次真实验证）。

#### 3.1 补充：2026-12-10 把「能不能直连 IM 机器人」这条验穿了

拿 `https://httpbin.org/post` 当接收端（公网、回显请求体），实测结论：

1. **目的地必须绑模板**。本版 schema 明说：`template` 是告警目的地的必填项，不填就退化成 pipeline 目的地、「cannot be used with alerts」。但 API **不会拒绝**无模板的 POST（实测 200），告警引用它保存也 200——属于「静默埋雷」。已给 `openobserve-preset.ps1` 的目的地体补上 `template = 'o2_default_content'`，实测写回后读到的确是 `"template":"o2_default_content"`。
2. **消息体是固定的结构化 JSON，改不了**。发出去的 body 恒为：
   `{"version":1,"title":"[firing] xxx","body_markdown":"...","fields":{...},"rows":[...],"links":[...],"context":{"alert_name":"...","alert_agg_value":"...",...}}`。
   试过建自定义模板（`kind=content` 和 `kind=custom` 都试了、`PUT` 覆盖也一样），产出仍是这个结构——`kind=custom` 的原始 body 被忽略，模板里的 `title`/`body_markdown` 被当成字段解析。
3. 所以**企业微信 / 钉钉 / 飞书群机器人不能直连**：它们要求 `{"msgtype":"text","text":{"content":"..."}}` 这类固定外壳，收到结构化 JSON 会回 `errcode 40008 / 40002` 拒收。**微信不是必须的，但这条路要么中转、要么换渠道。**
4. **可选的三条路**（按省事程度）：
   - 只留界面 + `alerts/history`：现状，零成本；
   - **加一个公网中转**（Cloudflare Worker / 云函数 / 公网 VPS / n8n）：OpenObserve → 中转 → 企业微信，中转里把 `context` 拼成文本再包外壳。企业微信的 key 存在中转的环境变量里，比塞进 OpenObserve 目的地更安全；
   - **走 email 目的地**（`type: "email"` + `emails[]` + template）：OpenObserve 原生支持，但需要给容器配 SMTP（`ZO_SMTP_*` 环境变量），且要有个可用发信账号。
5. **已实测走通的部分**：`bh openobserve preset https://httpbin.org/post` 一次跑完——目的地「百花股票告警」建好并带模板、5 条告警全部挂上（逐条读回 `destinations` 均为 `["百花股票告警"]`）。换成真地址只需重跑同一条命令，按 name 幂等更新。
6. **顺带发现**：5 条告警的 `notify_on_recovery` 都是 `false`，也就是「恢复」不发消息，只在界面上从 firing 变回 normal。要恢复也提醒，得把该字段置 `true`（或走 `recovery_destinations`）。

**当前状态**：目的地暂指向 httpbin（只为验证链路，别当正式通道）。等用户给真地址，一条命令覆盖。

#### 3.1 结论（2026-12-10 定档）：不做推送，维持「界面 + 告警历史」

用户决定走路径 A：不加中转、不配 SMTP、恢复也不通知（`notify_on_recovery` 保持 `false`）。
所以已经把验证用的 httpbin 目的地连同 5 条告警的 `destinations` 一起撤掉，仓库与运行时都回到「干净但不通知」的状态——
`bh openobserve preset` 那条「未配置目的地」的警告是**预期行为**，不是待修项。

保留的改动只有一处：目的地体的 `template = 'o2_default_content'`。它不改变「不通知」这个决定，
但保证哪天要接中转时不会被 schema 那条必填项静默坑掉。

**如果以后改主意**：不要重新排查，直接按上面 2/4 两条走——公网中转（Worker/云函数/n8n）→ `bh openobserve preset <中转 URL>` → 真实触发 + 看 `alerts/history`。企业微信/钉钉/飞书群机器人**不要**试图直连。

---

### 3.2 面板是累计口径，看不出「最近 5 分钟」

**现状**：OpenObserve v1.2.0 的 `rate()` / `increase()` 对 OTLP CUMULATIVE 计数器**恒为 0**（已实测：计数 1→3 的跳变后整个 5m 窗口仍是 0；`irate` / `delta` / `idelta` / `deriv` 全部同样为 0；30m/1h 窗口虽有值但恒定不随窗口移动）。所以面板只能画累计值。

**已排除的方案**：`offset` 差分做面板**不行**——实测在数据缺口处整段空洞（服务重启时刻正好是缺口），会把最关键的时刻画成空白。告警侧用 `offset` 差分没这个问题（instant 查询能向前找样本）。

**建议做法**：等 OpenObserve 升级后复测 `rate()`；或在导出侧改用 **DELTA 临时性**（OTLP 支持）重投一份序列专供速率面板。后者代价是要改埋点配置，不建议现在做。

**工作量**：复测 0.2 天；改埋点 1 天（**建议先不做**）。

---

### 3.3 冷却参数未做成配置键【已修 2026-12-10】

**现状**：`StockSourceCooldown` 的 `DefaultBaseCooldown = 60s`、`DefaultMaxCooldown = 10min` 是**常量**。东财对本机 IP 的 TLS 握手是关闭的（第二十五轮已确认），所以这台机器上「主源永远在冷却」——如果哪天换网络环境主源恢复，60s 的首次冷却未必合适。

**建议做法**：加 `Stock:CooldownBaseSeconds` / `Stock:CooldownMaxSeconds` 两个配置键（与现有 6 个 `Stock:*` 键同一风格，见 `STOCK_API_REFERENCE.md`），默认值保持现状。

**验收**：改配置后日志里的「剩余 00:00:55」随配置变化；单测覆盖非法值回退。

**工作量**：0.3 天。

---

### 3.4 股票聚合端点仍是全量内存聚合

**事实**：`StockPortfolioService` 里有 **59 处** `ToListAsync()`，其中 `StockPortfolioService.cs:110-112` 明确是「持仓 + 现金 + 出入金」三张表**全量取出**：

```csharp
holdings = await db.StockHoldings.OrderBy(h => h.Id).ToListAsync(ct);
cashes   = await db.StockAccountCashes.OrderBy(c => c.Id).ToListAsync(ct);
flows    = await db.StockCapitalFlows.OrderBy(f => f.Id).ToListAsync(ct);
```

流水型表已分页（第八、十二轮），但持仓/现金/出入金在聚合计算（净值、归因、回放）里仍整表进内存。当前账本规模下没问题（实测 1000 条流水 23ms），但它决定了「账本涨到几万条会怎样」。

**建议做法**：**先不加索引也不改查询**——先在 `STOCK_API_REFERENCE.md` 的「仍未做」里明确记下这个上限，并给聚合端点补一个耗时指标（`StockMetricsService` 已有 `endpoint` 维度，直接复用）观察真实增长。**只有当指标显示慢下来再优化**，避免为想象中的规模提前改口径（改动会牵动对账与归因，风险不对称）。

**工作量**：补文档 0.1 天；加观察指标 0.2 天。

---

## 四、工具链：跨平台与构建陷阱

### 4.1 linux / mac 的 `bh` 未同步本轮 Windows 改动

**事实**（grep 核实）：

| 能力 | Windows `bh.ps1` | Linux `tools/bh/linux/native/bh.sh` |
|---|---|---|
| `openobserve preset` 子命令 | ✅ | ❌ 未同步（`grep preset` 无结果） |
| `Get-PortOwnerInfo`（端口占用者分类） | ✅（第十一轮） | ❌ 未同步（`grep -c` = 0） |
| `Resolve-ServiceList` 单服务返回数组的修正 | ✅（第十轮） | 需复核 |

**为什么值得记**：Linux 那套是**独立的另一份脚本**（`STOCK_NEXT_STEPS.md` 第 13 条已注明），Windows 上修过的 bug 在 Linux 上会**原样再犯一遍**——尤其是 `Resolve-ServiceList` 那个「`bh stop server` 打印 done 却什么都没停」的坑。

**建议做法**：把 Windows 已修的三处（`Resolve-ServiceList` 返回 `,@(...)`、端口占用者分类、`openobserve preset`）逐条对照移植，并在 Linux 上跑一遍 `bh stop` / `bh start` / `bh openobserve preset` 验证。**注意**：这几处 Linux 上的行为可能本来就不同（systemd 没有「端口被外来进程占着」这种 Windows 特有场景），移植前先确认是否真的需要。

**工作量**：0.5～1 天。

---

### 4.2 `bh start` 跑的是 `out/native`，`dotnet build` 改不到它【已修 2026-12-10】

**事实**：`bh start` 启动的是 `out\native\webui\bh-webui.exe`（`$OutDir` 优先 `apps\`，否则 `out\native`）。本轮第一次修复「看起来没生效」就是因为用 `dotnet build` 构建到了 `bin/Debug`。

**现状**：这条已经在 memory 里，但**没写进 `AGENTS.md`**——而 `AGENTS.md` 才是每轮都会被读到的文件。

**建议做法**：在 `AGENTS.md` 的「构建与静态分析」一节加一句：「**验证 WebUI 改动必须 `bh build webui`**（`bh start` 跑 `out\native\`，直接 `dotnet build` 改不到运行中的二进制）」。顺带把「带指纹的 CSS 会被浏览器缓存，验证前强制刷新」也写进去。

**工作量**：0.1 天（改文档）。

---

### 4.3 没有 WebUI 的自动化回归【已修 2026-12-10】

**事实**：本轮的暗色 / 对比度 / 排版问题全部是**手工审计**抓出来的，审计脚本用完即删。仓库里没有 `tests/webui-e2e`（已确认不存在），也没有 `package.json`。

**为什么值得做**：第 1 节列的 5 个 P0 问题里，有 3 个（1.1 chip、1.2 白字压亮底、1.3 text-muted）是**同一种模式的重复**——前景写死、背景走变量。手工审计能发现一次，但下一次新增页面时几乎必然再犯。

**建议做法**：把本轮的审计口径固化成一个小脚本（不引入 node 依赖声明——可以用 `dotnet` 侧的 Playwright，或干脆做成一个「打开页面截图 + 检查 `app.css` 是否含字面量颜色」的静态检查）。**最低成本版本**：写一条 grep 规则进 CI 或 pre-commit，拦下 `.razor` 里的 `color:#xxx` / `background:#fxx` 字面量。

**工作量**：静态检查 0.3 天；完整 e2e 1 天（建议先做前者）。

---

## 五、明确不建议现在做的（附理由）

| 想法 | 为什么不做 |
|---|---|
| 给每个页面手写一套 `[data-bs-theme="dark"]` 覆盖 | 变量化（1.5 建议做法①）之后就不需要了；手写覆盖会让 `app.css` 继续膨胀，且新页面一定会忘 |
| 把 `text-muted` 的 `#708090` 直接改成 `#91a0b0 !important` | 这是把「两处规则打架」换成另一处打架；正确做法是删掉 1539 那条 |
| 现在就给聚合端点加索引 / 改查询 | 当前规模下 1000 条流水 23ms；改动会牵动对账与归因口径，风险与收益不对称。先补耗时指标观察（3.4） |
| 为了面板「看近期速率」改 OTLP 临时性 | 要动埋点配置，且当前累计口径 + 告警 offset 差分已覆盖「最近」语义（3.2） |
| 把 `.bg-light` 那条全局覆盖删掉 | 它是本轮刚加的、覆盖全项目 16+ 处的正确修法；1.5 说的「硬编码色绕过覆盖」是**另一件事**，不要顺手清掉 |

---

## 六、建议的推进顺序

| 顺序 | 内容 | 理由 | 预估 |
|---|---|---|---|
| 1 | 1.3 `text-muted` 删掉 `!important` 那条 | 一行改动、全站约 40 处受益、且是「两条规则打架」的正确解法 | 0.2 天 |
| 2 | 1.1 + 1.2 chip / 标签前景变量化 | 对比度最低（1.92 / 2.36），用户会直接看不见选项 | 0.5 天 |
| 3 | 4.2 `AGENTS.md` 补构建陷阱 | 防止下一轮再踩「改了不生效」 | 0.1 天 |
| 4 | 1.4 `/not-found` 样式挪进 CSS | 唯一整页不跟随主题的页面 | 0.3 天 |
| 5 | 4.3 静态检查拦 `.razor` 里的颜色字面量 | 防止 1.5 那类问题复发 | 0.3 天 |
| 6 | 2.1 变量体系收敛 | 消除「改错位置不生效」的陷阱 | 0.5 天 |
| 7 | 1.5 页面内硬编码色变量化（9 个页面） | 机械但量大，建议单独一轮 | 1～1.5 天 |
| 8 | 3.1 配 webhook 并真实验证一次 | 不做则告警等于没做 | 0.2 天 |
| 9 | 2.3 前端导出改 blob | 后端已优化，别让前端抵消 | 0.5 天 |
| 10 | 4.1 linux/mac `bh` 同步 | 独立一轮，需先确认哪些真需要 | 0.5～1 天 |

每轮的固定收尾沿用既有约定：**改代码 → `dotnet test` 全绿 → `bh stop` / `bh build` / `bh start` → 真实界面/接口验证（含空数据与边界）→ 测试数据清干净 → 更新本文档与 `STOCK_REVIEW_2026-12-09.md` → commit → 中文结论先行**。
