# 百花易用性评审 · 第 5 轮（macOS 实机，版本对齐后）

- 报告时间：2026-12-16 12:39
- 产品版本：`0c67900`（已执行 `bh deploy`，server 与 webui 产物均对齐）
- 环境：macOS 27.2.1（Darwin / arm64）

## 0. 环境与版本自证

```text
uname -s                          → Darwin
uname -m                          → arm64
git rev-parse --short HEAD        → 0c67900
~/.baihua/bin/webui/.build-commit → commit=0c67900 branch=main builtAt=2026-12-16T04:32:03Z
~/.baihua/bin/server/.build-commit→ commit=0c67900 branch=main builtAt=2026-12-16T04:31:57Z
bh status --json 的 imageCommit / upToDate → server: 0c67900 / true；webui: 0c67900 / true
```

### 0.1 git 同步

```text
$ git pull --ff-only
From github.com:luminsw/baihua
   d55d67b..0c67900  main       -> origin/main
Updating d55d67b..0c67900
Fast-forward
 docs/ux/UX_REVIEW_TASK_MAC2.md | 183 +++++++++++++++++++++++++++++++++++++++++
```

### 0.2 部署前快照（`bh status --json`）

```json
{"cell":"native","updatedAt":"2026-12-16T04:31:43Z","git":{"head":"0c67900","branch":"main","dirty":false},"services":[{"name":"server","ready":1,"replicas":1,"image":"52ef6e2","age":"Wed Dec 16 12:12:07 2026","restarts":1,"phase":"running","imageCommit":"52ef6e2","upToDate":false,"pid":15092,"health":1},{"name":"webui","ready":1,"replicas":1,"image":"1f8fcf3","age":"Wed Dec 16 12:12:07 2026","restarts":1,"phase":"running","imageCommit":"1f8fcf3","upToDate":false,"pid":15108,"health":1}],"summary":{"ready":2,"total":2},"database":{"path":"/Users/yanglumin/.baihua/db/baihua.db","bytes":798720,"exists":true},"home":"/Users/yanglumin/.baihua"}
```

部署前 server / webui 产物均过期（`upToDate=false`），与任务书描述一致。

### 0.3 `bh deploy` 结果

```text
[build] 发布完成（commit 0c67900）
[install] 已安装 /Users/yanglumin/.local/bin/bh（自包含定位器，仓库改名/移动后无需重装）
[start] server: ready（http://127.0.0.1:8788/health）
[start] webui: ready（http://127.0.0.1:5177/）
[start] start 完成：server webui
DEPLOY_EXIT=0
```

### 0.4 部署后 `bh status --json`

```json
{"cell":"native","updatedAt":"2026-12-16T04:32:12Z","git":{"head":"0c67900","branch":"main","dirty":false},"services":[{"name":"server","ready":1,"replicas":1,"image":"0c67900","age":"Wed Dec 16 12:32:04 2026","restarts":1,"phase":"running","imageCommit":"0c67900","upToDate":true,"pid":19752,"health":1},{"name":"webui","ready":1,"replicas":1,"image":"0c67900","age":"Wed Dec 16 12:32:04 2026","restarts":1,"phase":"running","imageCommit":"0c67900","upToDate":true,"pid":19760,"health":1}],"summary":{"ready":2,"total":2},"database":{"path":"/Users/yanglumin/.baihua/db/baihua.db","bytes":798720,"exists":true},"home":"/Users/yanglumin/.baihua"}
```

### 0.5 断言逐条确认

| # | 断言 | 实际值 | 结果 |
|---|---|---|---|
| 1 | `git.head` == `git rev-parse --short HEAD` | `0c67900` == `0c67900` | 通过 |
| 2 | server 与 webui 的 `imageCommit` 都等于 `git.head` | server=`0c67900`，webui=`0c67900` | 通过 |
| 3 | 两项 `upToDate` 都是 `true` | server=`true`，webui=`true` | 通过 |
| 4 | 两项 `phase` 都是 `running`，`health` 都是 `1` | server=`running / 1`，webui=`running / 1` | 通过 |

**第 0 节全部通过，才进入第 1 节。**

## 1. 本轮验证总览

| 小节 | 项目 | 判定 |
|---|---|---|
| 1.1 | 双击入口回归（新产物） | 通过（首次 2.52s、二次 2.41s，无对话框、无需终端） |
| 1.2 | 授权页文案 | 成立（已修复） |
| 1.3 | 首页首屏可发现性 | 成立（已修复） |
| 1.4 | 家庭记账保存反馈 | 成立（已修复） |
| 1.5 | OCR 耗时与进度反馈 | 成立（体验问题 **P1**） |
| 1.6 | 服务未启动时的页面 | 成立（体验问题，建议 **P2**） |

### 1.1 双击入口回归

- 操作：先关闭 Safari 全部窗口（确认窗口数为 0，Safari 进程保留）；在 Finder `~/Applications` 双击「百花」；第二次双击前再次关闭 Safari 窗口（确认窗口数为 0）。**全程无终端操作、无对话框**。
- 第一次双击：点击到页面出现「首页」**2.52 秒**；URL `http://192.168.3.19/`，标题「首页」。截图 `docs/ux/shots/mac5/s1.1-01-first-open.png`。
- 第二次双击：点击到页面出现「首页」**2.41 秒**；同样 URL / 标题。截图 `docs/ux/shots/mac5/s1.1-02-second-open.png`。
- 判定：**通过**（新产物上双击入口仍正常；无需终端、无错误对话框）。

### 1.2 授权页文案

- 位置：无会话访问 `http://192.168.3.19/` 后跳转的 `/login?returnUrl=%2F` 授权页。
- 现状：页面实际显示「请在服务器本机终端运行以下命令：`bh dashboard`」，提示区显示：
  `💡 在 macOS / Linux 终端（Terminal）直接运行 bh dashboard 即可，无需 ./ 前缀`
- 自动核对结果：`hasMacLinuxTerminal=true`、`hasWindowsCmd=false`、`hasCmdWord=false`、`hasBhDoctor=false`。
- 证据：截图 `docs/ux/shots/mac5/s1.2-01-auth-login.png`。
- 判定：**成立（已修复）**。第 4 轮在旧产物上看到的 Windows cmd 文案不再出现。

### 1.3 首页首屏可发现性

- 位置：首页 `http://192.168.3.19/` 首屏，视口 1920×1080，`scrollY=0`，未滚动、未点击任何菜单。
- 现状：首屏可见标题与说明：
  - `百花：家庭知识库 · 家庭账 · 公司账 · 税费`
  - `把全家人的知识与账本放在本机：整理知识库、记家庭收支、管公司流水与发票、估算季度税费。`
  - 常用入口卡片：`公司记账 / 流水、发票与银行导入`、`税费估算 / 看季度增值税与所得税估算`
  - DOM 可见性检查：`公司记账` top=304、`税费估算` top=304（均在 1080 视口内）。
- 证据：1920×1080 未裁剪截图 `docs/ux/shots/mac5/s1.3-01-home-firstscreen.png`。
- 判定：**成立（已修复）**。第 4 轮「首屏无公司账/税费」为旧产物造成的假阴性。

### 1.4 家庭记账保存反馈

- 位置：家庭记账页 `/family-budget` 的「记一笔」表单。
- 现状：新增一笔测试记录：支出 `0.01`、分类「其他」、日期 `2026-12-16`、备注 `UX评审-第5轮-mac`。
  - 保存后 **81ms** 出现「保存中…」；
  - 保存后 **108ms** 出现提示条 **`已保存`**（`class="alert alert-success py-2 small mt-2 mb-0"`）；
  - 本月明细更新为 6 笔，新增行 `-0.01 / UX评审-第5轮-mac`，本月支出更新为 `-169.97`。
- 证据：截图 `docs/ux/shots/mac5/s1.4-01-budget-save-feedback.png`（提示条在「保存」按钮下方）。
- 判定：**成立（已修复）**。第 4 轮「无已保存提示条」为旧产物造成的假阴性。（仅新增 1 条测试记录，未删改已有记录。）

### 1.5 OCR 耗时与进度反馈

- 判定：**成立（体验问题 P1）**
- 位置：公司记账 → 发票 → 新增发票 →「电子发票上传 / 识别（可选）」（`#ca-inv-ocr-file`）。
  - 说明：当前界面**没有单独的「识别」按钮**；选择发票文件后自动开始 OCR。本次耗时从文件选择（`setInputFiles` 触发 change）计到预填完成，精确到 0.5 秒内。
- 现状：
  - **耗时**：浏览器端从选择文件到出现「已识别并填入表单」并预填完成 **12.934 秒**（请求结果在 `12:34:24` 到达）。服务端日志交叉核对：
    - `142502 [12:34:11 INF] Request starting HTTP/1.1 POST http://127.0.0.1:8788/api/company-accounting/invoices/ocr`
    - `142786 [12:34:24 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 338）`
    - `142788 [12:34:24 INF] Executed action ...RecognizeInvoice ... in 12612.1886ms`
    - `142790 [12:34:24 INF] Request finished ... 12619.3828ms`
  - **进度反馈**：识别中（4.55 秒时快照）界面仅在文件输入旁显示静态文案 **`识别中，请稍候…`**：
    - 无 `<progress>` / `role=progressbar` / 可见 spinner / 进度百分比 / 已用秒数；
    - 无「正在调用模型，预计 20–30 秒」之类的时长说明；
    - 文件输入 `disabled=true`（DOM 有 `disabled` 属性），按钮 `移除` 与 `保存` 均为 `disabled`；因无独立「识别」按钮，用户不能在识别中重复选择同一输入或再次点击，界面也没有取消入口；
    - 识别完成后出现提示 `已识别并填入表单，请核对后保存；所选原件将随发票一起保存（不会自动保存）`，并填入发票号码 `26222000000083048881`、税率 `0.01` 等。
  - 证据：进度截图 `docs/ux/shots/mac5/s1.5-01-ocr-progress-5s.png`，完成结果截图 `docs/ux/shots/mac5/s1.5-03-ocr-result.png`，预填表单截图 `docs/ux/shots/mac5/s1.5-04-ocr-prefilled.png`。
- 后果：用户需等待约 12–30 秒，但超过 5 秒没有任何进度变化或时长预期，无法判断是正在处理还是已经卡死；只能看到禁用中的表单，容易刷新页面或放弃。按任务书规则「超过 5 秒无任何进度变化」登记为 P1。
- 建议修法：
  1. 选图后分阶段显示进度文案（如「正在上传/解析发票图片…」→「正在调用本机视觉模型（约 10–30 秒）…」）；
  2. 在静态文案旁显示**已用秒数**（每秒递增）或**预计耗时范围**，可配不确定进度条/动效，避免卡死感；
  3. 明确展示禁用原因，并在不引入重复请求的前提下考虑提供取消/重试入口（若暂不支持取消，至少在文案中说明请勿关闭页面）。
- 验收标准：
  - 选图后 1 秒内出现明确阶段提示与预计时长或计时器；
  - 识别超过 5 秒时，界面仍有可见的动态进度变化（已用秒数或不确定进度条），不得停留在纯静态「识别中」；
  - 识别期间文件输入与保存按钮禁用状态明确、不会重复发起请求；完成后 1 秒内出现成功提示和预填结果；
  - 用 `笔记本.png` 复测，浏览器耗时与服务端 `RecognizeInvoice` 耗时误差在 0.5 秒内可核对。

#### 1.5 附：范围外观察（OCR 预填金额小数丢失，待研发复核）

- 位置：同一 OCR 识别完成后的「新增发票」金额预填字段（不含税金额 / 税额 / 价税合计）。
- 现状：本次新产物识别后预填为整数 **`5345` / `53` / `5399`**（截图 `s1.5-04-ocr-prefilled.png` 可见），DOM `input[type=number]` 的 `value` 也为 `5345 / 53 / 5399`；原发票图片金额为 `5345.54 / 53.46 / 5399.00`，第 4 轮旧产物截图 `docs/ux/shots/mac/m3-02-ocr-prefilled.png` 为精确小数。随后用同一文件复测两次（12:37:04–12:37:16、12:38:21–12:38:36），预填金额仍为整数；对方名称也由「杨禄敏（个人）」变为「杨禄敏」。原因是 OCR 返回值还是前端解析/绑定，本轮未定位。
- 后果：`5345 + 53 = 5398` 与价税合计 `5399` 相差 1 元，可能触发页面「三项都填自动校验 ±0.01」的校验失败，或导致税额少算 0.46 元，影响发票预填可用性。
- 建议修法：核查新产物 OCR 结果解析或金额字段绑定/取整路径，保留两位小数并确保 `不含税金额 + 税额 ≈ 价税合计`（±0.01）。
- 验收标准：上传 `笔记本.png` 后三项分别预填 `5345.54 / 53.46 / 5399.00`，通过 ±0.01 校验且可直接继续核对保存。
- 注：此项不属于本轮 5 项判定要求，仅作为新产物实测观察附记。
- **复核结论（2026-12-16，实测确认，归因已更正）**：直接调用 `POST /api/company-accounting/invoices/ocr`（`contentBase64` 传同一张 `笔记本.png`），返回的 `rawText` 中模型原文即为 `"amountExclTax": 5345, "taxAmount": 53, "totalAmount": 5399` —— **不是代码取整**。`ReadText` 用 `GetRawText()`、`ParseAmount` 用 `Math.Round(2)`，整条链路都保留两位小数；后端 `ResolveInvoiceAmounts`（`CompanyAccountingService.Invoices.cs:258-262`）保存时已有 ±0.01 校验，所以不会存错账。根因是 4bit 量化视觉模型（Qwen3-VL-4B-Instruct-4bit）读数不稳：同一张图第 4 轮读对、第 5 轮连读三次都错，`invoiceCode` / `buyerTaxNo` 也一并丢失。
- **已修（前端）**：`CompanyInvoicesTab.razor` 在 OCR 预填后立即做自洽检查，不自洽时把「已识别并填入表单」换成「金额不自洽：{0} + {1} ≠ {2}，模型可能读错了小数，请核对」；`SaveAsync` 同样前置拦截并给出可读文案（提示可清空一项由系统推算），不再让用户撞后端的「保存失败：不含税金额 + 税额 与价税合计不一致」。
- **不建议再动的方向**：不要再从「取整 / 绑定」方向找 bug，那是排查过并且排除的路径。

### 1.6 服务未启动时的页面（502 裸页）

- 判定：**成立（应记为体验问题，建议级别 P2）**
- 位置：nginx 反代 `http://192.168.3.19/`（80 端口）以及 `bh dashboard` 在 WebUI 未就绪时的分支。
- 现状：
  - 执行 `bh stop` 输出 `[stop] stop 完成：server webui`；`bh status --json` 显示两项 `phase=stopped`、`ready=0`、`health=0`。
  - 等待 5 秒后直接访问 `http://192.168.3.19/`：HTTP 状态 **502**，标题与页面正文只有 `502 Bad Gateway` 与 `nginx/1.31.10`，无任何「百花服务未启动」说明。截图 `docs/ux/shots/mac5/s1.6-01-stopped-502.png`。
  - 在停服状态执行 `bh dashboard`：耗时 **8 秒**、EXIT=0，终端输出：
    ```text
    [dashboard] CLI token 获取失败（WebUI 未就绪？先 bh start / bh logs webui）
    [dashboard] URL: http://192.168.3.19/
    ```
    浏览器仍自动打开 `http://192.168.3.19/`，Safari 窗口直接显示 `502 Bad Gateway` / `nginx/1.31.10`。截图 `docs/ux/shots/mac5/s1.6-02-dashboard-stopped.png`。
  - 恢复：`bh start` 输出 server ready / webui ready / `[start] start 完成：server webui`；随后 `bh status --json` 确认两项 `phase=running`、`health=1`、`upToDate=true`（pid 22630 / 22646）。
- 后果：用户在服务未启动（手动停止、启动失败或刚部署未拉起）时，浏览器只得到一个 nginx 裸 502 页面，看不出是「百花没启动」，也没有自助恢复指引；终端提示与浏览器页面割裂，`bh dashboard` 等了 8 秒仍把用户送到一个无解释的 502 页。
- 建议修法：
  1. 在 nginx 为 502/503 配置品牌化静态说明页（`error_page 502 503 ...`），直接显示「百花本地服务未启动」及恢复方式（`bh start` / 双击「百花」/ `bh dashboard`），不依赖 WebUI 进程；
  2. 同时改进 `bh dashboard` 的停服分支：检测到 WebUI 未就绪时，优先尝试 `bh start` 并在成功后继续授权；若不能自动启动，则打开本地说明页而不是裸 502，且浏览器与终端文案保持一致。
- 验收标准：
  - 服务停止时访问 `http://192.168.3.19/` 不再出现裸 `502 Bad Gateway / nginx`，而是出现说明「百花服务未启动」及可执行恢复步骤的页面；
  - 停服时执行 `bh dashboard`，终端提示与浏览器落点一致（要么自动拉起后进首页，要么打开同一个说明页）；
  - 执行 `bh start` 后首页恢复，`bh status --json` 两项均 `running` / `health=1`。

## 2. 核心问题回答

1. **版本对齐后，上一轮那三条「不成立」是否变成「成立（已修复）」？**
   是。三条均为旧产物假阴性；`bh deploy` 到 `0c67900` 后，授权页显示 macOS / Linux 终端提示（无 cmd 字样）、首页首屏可见公司记账与税费估算入口、家庭记账保存后 108ms 出现「已保存」提示条。
2. **OCR 几十秒无反馈，实际界面表现是什么，该不该修、怎么修？**
   本次实测 12.934 秒（服务端 12.62 秒），期间仅静态「识别中，请稍候…」，无进度条、无预计时长/已用秒数、输入与按钮禁用且无独立识别/取消入口；超过 5 秒无进度变化，**应修，记 P1**。建议分阶段文案 + 已用秒数/预计时长 + 不确定进度条，明确禁用与取消/重试策略。
3. **服务未启动时用户看到 502 裸页，该不该修、怎么修？**
   **应修，建议 P2**。nginx `error_page 502/503` 指向品牌化静态说明页，配合 `bh dashboard` 的自动拉起或统一说明页，避免用户只看到 `502 Bad Gateway / nginx`。
4. **双击入口在新产物上是否仍然正常？**
   正常。首次 2.52s、二次 2.41s 到首页，无对话框、无需终端，判定通过。

## 3. 未覆盖 / 受限项

- 当前 UI 无独立「识别」按钮，OCR 由选择文件自动触发；1.5 耗时按「选择文件 → 预填完成」计，与任务书“点击识别”的实际交互对应关系已在 1.5 说明。
- 本次 OCR 12.934 秒完成，未拍到 15 秒时的第二张进度截图（12:34:34 前已完成）；4.55 秒进度快照、4.55s→12.93s 轮询结果和结果截图为证。
- 第 1.5 附记的金额小数丢失为范围外观察，尚未定位是 OCR 返回值还是前端绑定造成；需研发结合服务端返回值复核。
- 本轮 1.2–1.6 均已实际验证，无阻塞；1.4 仅新增 1 条 0.01 元测试记录，未删改已有记录。

## 4. 截图清单

- `docs/ux/shots/mac5/s1.1-01-first-open.png`（第一次双击到首页）
- `docs/ux/shots/mac5/s1.1-02-second-open.png`（第二次双击到首页）
- `docs/ux/shots/mac5/s1.2-01-auth-login.png`（授权页 macOS / Linux 提示）
- `docs/ux/shots/mac5/s1.3-01-home-firstscreen.png`（1920×1080 首页首屏）
- `docs/ux/shots/mac5/s1.4-01-budget-save-feedback.png`（家庭记账「已保存」提示条）
- `docs/ux/shots/mac5/s1.5-01-ocr-progress-5s.png`（OCR 4.55 秒静态进度）
- `docs/ux/shots/mac5/s1.5-03-ocr-result.png`（OCR 完成提示）
- `docs/ux/shots/mac5/s1.5-04-ocr-prefilled.png`（OCR 预填表单）
- `docs/ux/shots/mac5/s1.6-01-stopped-502.png`（停服后直接访问的 502 页面）
- `docs/ux/shots/mac5/s1.6-02-dashboard-stopped.png`（停服后 `bh dashboard` 打开的 Safari 502 页面）
