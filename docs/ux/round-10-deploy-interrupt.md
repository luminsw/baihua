# 第 10 轮：macOS 用户操作中撞上 `bh deploy`

- 日期：2026-12-16
- 机器：Mac mini（Mac18,5 / Apple M6 / 16GB），macOS 27.2.1，.NET SDK 11
- 访问地址：`http://127.0.0.1:5177`（WebUI 直连，不经 nginx），后端 `8788`，SQLite 单库
- 本轮只记录、不修代码；未执行 `bh proxy install`，测试中未点击「保存」，`CompanyInvoices` 始终为 0 行

## 0. 版本自证

```text
$ git pull --ff-only
Already up to date.

$ git rev-parse --short HEAD
b784f61

$ bh status --json   # 测试开始时
git.head = b784f61, dirty = false
server: phase=running, health=1, imageCommit=b784f61, upToDate=true
webui : phase=running, health=1, imageCommit=b784f61, upToDate=true
summary: ready=2 / total=2
```

两场场景分别触发了一次真实的 `bh deploy`（commit `b784f61`，均 exit 0）。结束后复查 `bh status --json` 仍为
`head=b784f61`、`server/webui running + health=1 + upToDate=true`、`ready=2/2`；工作区除本报告与截图外未改任何源码。

## 1. 测试方法

- 用 Playwright Chromium（headless，1440×1000）打开 `http://127.0.0.1:5177`，经 CLI 授权链接登录（token 不落盘、不写入本报告），进入「公司记账 → 发票」。
- 每个场景由脚本在独立进程里 spawn `bh deploy`，与浏览器操作并行；同进程给 deploy 输出逐行打时间戳，和页面帧时间共用同一时钟。
- **连续截图**：页面每约 400ms 截一张并同步采集 DOM/URL/重连框/OCR 进度/字段值。场景 1 共 65 帧，场景 2 共 54 帧（个别帧在整页导航瞬间截图失败，已跳过）。截图存 `docs/ux/shots/mac10/`。
- 对照 `~/.baihua/logs/server.log`、`~/.baihua/logs/webui.log` 与 `bh deploy` 输出复核停服、启动和 OCR 请求中止时间。

两次实测 `bh deploy` 的停服窗口与第 9 轮同一量级：从停止服务到 `webui ready` 约 7.0–7.1s（但用户实际看到的“卡住→刷新→要重新授权”超过 10s，见下）。

## 2. 结论摘要

1. **断线提示**：停服后约 0.2–0.3s 出现居中白色弹窗，**全是英文**，并且**同时显示两句互相矛盾的状态**：
   `Rejoining the server...` 与 `Rejoin failed... trying again in 5 seconds.`（随后 4/3/2/1/0 递减，还出现 `1 seconds`、`0 seconds`）。没有任何“部署 / 更新 / 维护 / 请稍候 / 数据是否保留”的说明。
2. **自动重连**：有自动重试（约 5s 一次倒计时）。但服务重启后 Blazor Server circuit 已不存在，`Blazor.reconnect()` / `resumeCircuit()` 失败后走 `location.reload()`。整页刷新后**登录态也失效**（认证 token 未持久化到部署可写路径 + Data Protection key 随发布产物被替换），页面被 302 到 `/login?returnUrl=%2Fcompany-accounting` 的「需要授权访问 / 请在服务器本机终端运行 `bh dashboard`」页。
3. **OCR 进度和已填字段**：OCR 进行中撞部署时，进度停在「已等待 6 秒」不再更新；请求在停服时被 `application aborted the connection` 中止，未完成；刷新后待保存原件、OCR 进度/结果、预填字段**全部丢失**，重新授权后是空表单、无 OCR 消息、无附件。
4. **手工填一半的表单**：断线弹窗期间背景 DOM 里**暂时还看得见**填好的值（但被遮罩盖住、不可操作）；约 10.3s 后自动刷新到登录页，5 个已填字段**全部丢失**，重新授权后为全新空表单。
5. **“会不会以为是自己操作错了”**：会。页面先显示英文 `Rejoin failed`，随后自己跳回“需要授权访问，请运行 `bh dashboard`”，输入全部消失，全程没有一句“服务正在更新/部署导致”。用户很容易理解为授权过期、上传失败或自己点了什么。

## 3. 场景 1：上传真发票，OCR 进行中执行 `bh deploy`

文件：`~/Downloads/baihua-invoices/笔记本.png`（397.8 KB，真发票）。未点保存。

### 3.1 时间线（本地时间 2026-12-16）

| 时间 | 相对上传 | 事件 | 页面 / 日志证据 |
|---|---:|---|---|
| 14:02:43.272 | +0.0s | 上传并开始 OCR | `#ca-inv-ocr-busy` 出现「正在上传并解析发票图片…」「已等待 0 秒」；待保存原件框显示「待保存原件（尚未保存）：笔记本.png（397.8 KB）」 |
| 14:02:46.605 | +3.33s | 进入模型阶段，**同刻另起终端执行 `bh deploy`** | 仍显示「正在调用本机视觉模型识别文字（通常 10–30 秒）…」「已等待 3 秒」；`webui.log` 记 `POST http://127.0.0.1:8788/api/company-accounting/invoices/ocr` |
| 14:02:50.186 | +6.91s | `bh deploy` 停止 server / webui | deploy 输出 `[build] 停止 server…` / `停止 webui…`；`webui.log` 14:02:50 `Application is shutting down...`、`the application aborted the connection.`；此时 OCR 停格在「已等待 6 秒」 |
| 14:02:50.486 | +7.21s | 重连弹窗首次进入 DOM（`open=true`） | 显示英文重连 + 倒计时；背景 OCR 进度仍停在「已等待 6 秒」；字段为空、待保存原件仍在 |
| 14:02:55.016 | +11.74s | server ready | deploy 输出 `[start] server: ready` |
| 14:02:57.28 | +14.01s | webui ready、deploy 结束 | deploy 输出 `[start] webui: ready（http://127.0.0.1:5177/）`；总耗时 10.68s（从 14:02:46.605 起） |
| 14:03:00.603 | +17.33s | 自动刷新 → 302 → 登录授权页 | `webui.log` 14:03:00 `GET /company-accounting - 302`、`GET /login?returnUrl=%2Fcompany-accounting - 200`；页面变为「需要授权访问」，`#ca-inv-*` 全部消失 |
| 之后重新授权复查 | — | 发票页为全新空表单 | 字段全空、`#ca-inv-ocr-message` 为 null、无待保存原件框 |

关键时长：停服（14:02:50.19）→ webui ready（14:02:57.28）= **7.09s**；弹窗出现（14:02:50.49）→ 跳到登录页（14:03:00.60）= **10.11s**。多出的约 3s 是等下一轮 5 秒重试窗口。

### 3.2 发现

#### 发现 1：重连弹窗全英文、同时显示两句矛盾状态，且不解释原因

- **位置**：`services/Baihua.Web/Components/Layout/ReconnectModal.razor:9-25`（文案）、`ReconnectModal.razor.css:10-20`（状态显隐）、`ReconnectModal.razor.js:11-20`。
- **现象**：
  - 弹窗可见文字为 `Rejoining the server...` 与 `Rejoin failed... trying again in 5 seconds.` **同时显示**（后续帧为 4/3/2/1/0 秒；还出现 `1 seconds`、`0 seconds`）。DOM 检查两个 `<p>` 的 `visible` 均为 true（`components-reconnect-first-attempt-visible` / `components-reconnect-repeated-attempt-visible`）。
  - 没有中文、没有百花名称、没有“服务更新/部署/维护”语境，也没有“请稍候/输入是否保留”的说明。截图：`s10.1-03-modal-freezes-ocr.png`、`s10.1-04-modal-countdown.png`、`s10.2-02-modal-over-filled-form.png`。
- **后果**：中文用户看不懂发生了什么；`Rejoin failed` 容易被理解成“刚才上传/识别失败”；“正在重连”和“重连失败”同时出现自相矛盾；用户可能反复刷新或以为是自己操作导致。
- **建议**：中文化并按状态只显示一句（如“百花正在更新，请稍候，页面会自动恢复”“X 秒后重试”）；修正 `retrying` 时 first-attempt 文案未隐藏的 CSS/模板问题；避免 `1 seconds` 这类单复数；若服务端能给出部署/维护信号，区分“服务更新中”与“网络断开”。

#### 发现 2：自动重连最终整页刷新并跳到授权页，登录态与未保存内容全部丢失

- **位置**：`services/Baihua.Web/Components/Layout/ReconnectModal.razor.js:23-46`（`Blazor.reconnect()` false → `Blazor.resumeCircuit()` false → `location.reload()`）；`services/Baihua.Web/Services/AuthService.cs:23-24, 93-137`；`services/Baihua.Web/Middleware/AuthenticationMiddleware.cs:92-97, 126-135`；`tools/bh/mac/native/bh.sh` 的 `swap_in`。
- **现象**：
  - 服务在停服 7.09s 后已 ready，但弹窗仍按 5s 倒计时跑到 0；停服 +10.1s 才 `location.reload()`，随后 `GET /company-accounting` 被 302 到 `/login?returnUrl=%2Fcompany-accounting`（`webui.log` 14:03:00）。最终停在「需要授权访问 / 请在服务器本机终端运行 `bh dashboard`」页（`s10.1-05-after-reload-login.png`）。
  - 登录 Cookie 失效有代码与日志两处证据：
    1. `AuthService` 将 token 存到 `Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..","..","..","..","..","data","auth-tokens.json")`。部署形态的 BaseDirectory 是 `/Users/yanglumin/.baihua/bin/webui/`（日志 `Content root path`），上跳 5 级即 `/data/auth-tokens.json`；本机不存在 `/data`（`ls: /data: No such file or directory`），`~/.baihua` 与仓库下也找不到 `auth-tokens.json`，`SaveTokens()` 异常被吞。进程重启后活跃 token 为空 → Cookie 验不过 → 302 登录页。
    2. `webui.log` 每次启动在发布目录内新建 Data Protection key：14:02:56 `Writing data to file '/Users/yanglumin/.baihua/bin/webui/data/dp-keys/key-9caf...xml'`；刷新后的登录页 14:03:00 报 `ERR ... The antiforgery token could not be decrypted ... key ... was not found in key ring`。`data/` 位于每次被 `.old-<svc>` 替换并删除的 live 目录里。
  - `bh deploy` 采用第 9 轮的暂存发布 + `swap_in`，构建期不再停服，但 swap 替换的是整个 `~/.baihua/bin/webui`（含其下运行期生成的 `data/`）。
- **后果**：每次部署后已登录用户都会被踢回授权页，需要重新 `bh dashboard`；整页刷新让表单/OCR 状态全部丢失；用户实际不可操作时间 = 7.1s 停服 + 3.3s 等重试 + 重新授权时间，比停服窗口长得多；用户会以为会话过期或自己误操作。
- **建议**：把认证 token 文件和 Data Protection key ring 移到发布目录外的持久可写目录（例如 `$BAIHUA_HOME/state` 或 `~/.baihua/data`，并与服务模式共用一致路径），不要让 `swap_in` 删掉；补一条“deploy 后保持登录”的验收。重连遇到 circuit 不存在时直接刷新，不要等下一轮 5s 倒计时；刷新前给出“服务已更新，即将重新加载页面”的提示。

#### 发现 3：OCR 进度停在「已等待 6 秒」，请求被停服中止，无失败提示

- **位置**：`services/Baihua.Web/Components/CompanyAccounting/CompanyInvoicesTab.razor:146-155`（忙碌文案/计时）、`:1307-1324`（每秒刷新 `_ocrElapsed`）；请求由 WebUI 服务端发往 `8788/api/company-accounting/invoices/ocr`。
- **现象**：
  - 部署开始后 OCR 正常走到「已等待 6 秒」；停服弹窗出现后，进度文案/计时**冻在 6 秒**，直到整页刷新都没有变化（`s10.1-03-modal-freezes-ocr.png`）。
  - `webui.log`：14:02:43 `Start processing HTTP request POST http://127.0.0.1:8788/api/company-accounting/invoices/ocr`；14:02:50 `Application is shutting down...`、`the application aborted the connection.`。`server.log` 中 14:02:43 之后本次 OCR 没有「发票 OCR 识别完成」记录。
  - 刷新前后对比：弹窗期间 `#ca-inv-ocr-busy` 仍在（卡在 6 秒），`#ca-inv-ocr-message` 为 null、字段全空；刷新到登录页后，连待保存原件框和忙碌态也一起消失；重新授权后 `ocrMessage=null`、`pendingBox=null`、字段全空（`s10.1-06-after-reauth-empty.png`）。
- **后果**：页面看上去还在识别，实际请求已经随着旧进程死掉；用户白等十几秒，上传的原件与预填结果全部丢失，却没有“识别失败/被中断”的提示，容易怀疑图片有问题或模型卡死。
- **建议**：断线时在 OCR 区域明确显示“连接中断，本次识别已中止，请重新上传/识别”，不要停留在「已等待 N 秒」的假运行状态；重连或刷新后恢复时告知上次 OCR 被服务更新打断；可把已选原件/表单做本地暂存，重登后提示恢复或一键重试；如部署前检测到 OCR 忙碌，可考虑延后切换或至少发出明确警告。

## 4. 场景 2：手工填一半发票表单，执行 `bh deploy`

在发票页手工填写 5 个字段（只填不保存，未上传附件）：

| 字段 | 填写值 |
|---|---|
| 发票号码 (`#ca-inv-number`) | `HALF-20261216-01` |
| 对方名称 (`#ca-inv-counterparty`) | `手工半填测试公司` |
| 项目名称 (`#ca-inv-item`) | `咨询服务` |
| 不含税金额 (`#ca-inv-excl`) | `1234.56` |
| 备注 (`#ca-inv-note`) | `部署中断测试：这半张表单填写内容是否会保留` |

其余（发票代码、对方税号、税额、价税合计）留空；税率保持默认 `0.01`。填写完成后稳定约 0.6s 再启动 deploy。截图：`s10.2-01-form-half-filled.png`。

### 4.1 时间线（本地时间）

| 时间 | 相对 deploy 启动 | 事件 | 页面 / 日志证据 |
|---|---:|---|---|
| 14:03:35.075 | 0.0s | 启动 `bh deploy` | 事先字段均在；部署先发布到 `.next`，页面保持在线 |
| 14:03:37.228 | +2.15s | 停服切换 | `webui.log` 停服；页面约 0.15s 后弹出英文重连框 |
| 14:03:37.378 | +2.30s | 重连弹窗出现 | 背景遮罩下 5 个字段值仍可见（`s10.2-02`、`s10.2-03`）；倒计时 5→4→3→2→1→0 |
| 14:03:41.928 | +6.85s | server ready | deploy 输出 `[start] server: ready` |
| 14:03:44.188 | +9.11s | webui ready、deploy 结束 | 停服→webui ready = **6.96s**；deploy 总耗时 9.12s |
| 14:03:47.671 | +12.60s | 自动刷新 → `GET /company-accounting` 302 → `/login?returnUrl=%2Fcompany-accounting` | 弹窗可见约 **10.29s**；页面变为授权页（`s10.2-04-after-reload-login.png`） |
| 重新授权后复查 | — | 发票页为全新空表单 | 5 个字段全空、无附件、无错误提示（`s10.2-05-after-reauth-empty.png`），DB `CompanyInvoices=0` |

### 4.2 发现 4：手工半填表单在部署后全部丢失，断线期间却“看起来还在”

- **位置**：`services/Baihua.Web/Components/CompanyAccounting/CompanyInvoicesTab.razor:244-324`（字段 `@bind` 只存在于 circuit 状态，无本地草稿）；刷新/登录失效链路同发现 2。
- **现象**：
  - 停服前：5 个字段值正确，未保存。
  - 弹窗期间：背景 DOM 里这 5 个值仍显示（截图 `s10.2-02-modal-over-filled-form.png`、`s10.2-03-before-reload-1s.png`），但页面被遮罩并 inert，无法点击/继续输入；没有任何“未保存内容将丢失”的提示。
  - 自动刷新后：页面落在授权页，字段全部消失；重新授权进入公司记账 → 发票是空表单（字段为 `""`，备注等均空）。
- **后果**：用户可能已经填了一半发票，仅因服务更新就全部白填；弹窗期间字段还在背景里持续可见，会强化“应该没丢”的错觉，刷新后突然消失，进一步加重“是不是我点错了/数据坏了”的感觉。`bh deploy` 是常规运维动作，不应让普通用户的在填表单静默丢失。
- **建议**：把发票未保存表单做本地草稿（至少号码、对方、项目、金额、备注等字段；重新进入发票页时提示“检测到未保存的草稿，是否恢复”），或在重连/刷新弹窗明确写“服务更新会重新加载页面，未保存内容将丢失，请先保存”；如部署前能检测到活跃编辑/OCR，可先提示或选择延后切换。当前 `returnUrl` 只保留 `/company-accounting`，未恢复发票 tab 或草稿。

## 5. 截图索引

| 文件 | 来源 / 时间 | 内容 |
|---|---|---|
| `shots/mac10/s10.1-01-ocr-uploading.png` | 场景 1 上传后 0.2s | OCR 开始，待保存原件与「已等待 0 秒」 |
| `shots/mac10/s10.1-02-ocr-model-stage-deploy-start.png` | 场景 1 上传 +3.3s | 模型识别阶段「已等待 3 秒」，deploy 已开始，页面仍正常 |
| `shots/mac10/s10.1-03-modal-freezes-ocr.png` | 场景 1 停服后 0.4s | 英文重连弹窗；背景 OCR 停在「已等待 6 秒」；字段空 |
| `shots/mac10/s10.1-04-modal-countdown.png` | 场景 1 停服后约 6s | 重连倒计时继续（4 秒），进度仍冻在 6 秒 |
| `shots/mac10/s10.1-05-after-reload-login.png` | 场景 1 停服后约 10s | 自动刷新后的「需要授权访问」页 |
| `shots/mac10/s10.1-06-after-reauth-empty.png` | 两场景后重新授权复查 | 发票页空表单、无 OCR 结果/附件（复检字段全空） |
| `shots/mac10/s10.2-01-form-half-filled.png` | 场景 2 部署前 | 手工填好的 5 个字段（未保存） |
| `shots/mac10/s10.2-02-modal-over-filled-form.png` | 场景 2 停服后约 0.8s | 英文重连弹窗（倒计时 3 秒）；背景仍可见已填字段 |
| `shots/mac10/s10.2-03-before-reload-1s.png` | 场景 2 停服后约 9.5s | 倒计时到 1 秒，字段仍在背景中（即将自动刷新） |
| `shots/mac10/s10.2-04-after-reload-login.png` | 场景 2 自动刷新后 | 「需要授权访问」页，已填字段消失 |
| `shots/mac10/s10.2-05-after-reauth-empty.png` | 同上复查截图副本 | 发票页空表单，DB 仍 0 行 |

## 6. 限制与未做

- 证据为 **Playwright Chromium（headless）页面连续截图**（~400ms/帧），不是系统级屏幕录制或真实 Safari 窗口；“用户是否会以为操作错”是根据页面上的可见文案与状态推断，未做真人访谈。
- 本轮只测 macOS `127.0.0.1:5177` 直连；未测 nginx `192.168.3.19` 入口、Windows（`bh.ps1`）与 Linux（`bh.sh`）。
- 发现 2 的根因（`AuthService` 路径与 Data Protection key 目录）来自代码/日志核对，尚未改代码验证修复；按要求本轮只记录不修复。
- 未测试部署期间点击弹窗（弹窗内当时只有重试/恢复按钮，正常重试中不可用）；未测试用户手动刷新页面与自动刷新的差异（结果都落在授权页）。
- 未点「保存」；`CompanyInvoices` 表 0 行；未执行 `bh proxy install`；仅新增本报告与 `docs/ux/shots/mac10/` 截图，未改源码。
