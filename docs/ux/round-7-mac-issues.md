# 百花第 7 轮 macOS 验收报告（OCR 进度反馈 + 停服说明页 + 回归 + 探索）

- 验收时间：2026-12-16 13:08–13:13（本地时间）
- 验收范围：`0c4de82` / `c10f071`（OCR 阶段文案与已用秒数、nginx 停服说明页）；7.3 发票金额自洽回归；7.4 上传异常文件与键盘/焦点探索
- 验证地址：`http://192.168.3.19/company-accounting`（公司记账 → 发票 → 新增发票）
- 约束遵守：本轮**未执行 `bh proxy install`** 或任何等价代理安装/修改操作（按用户要求全程禁止）；未修改仓库业务代码。

## 0. 前置断言与版本自证

```text
$ git rev-parse --short HEAD
5081ce7
$ git merge-base --is-ancestor c10f071 HEAD; echo $?
0
$ git log -2 --oneline
5081ce7 docs(ux): 新增第 7 轮 mac 任务书（OCR 进度 + 停服说明页验收）
c10f071 fix(bh): mac 上 nginx 优先 reload，避免 brew services restart 吞掉新配置
```

首次执行 `bh status --json` 时 `git.head=5081ce7`，但 server/webui 的 `imageCommit=0c4de82`、`upToDate=false`（与 HEAD 不一致）。按任务书执行 `bh deploy` 对齐，退出码 0：

```text
[build] 发布完成（commit 5081ce7）
[start] server: ready（http://127.0.0.1:8788/health）
[start] webui: ready（http://127.0.0.1:5177/）
[start] start 完成：server webui
DEPLOY_EXIT=0
```

部署后第 0 节 `bh status --json` 原样输出：

```json
{"cell":"native","updatedAt":"2026-12-16T05:08:18Z","git":{"head":"5081ce7","branch":"main","dirty":false},"services":[{"name":"server","ready":1,"replicas":1,"image":"5081ce7","age":"Wed Dec 16 13:08:11 2026","restarts":1,"phase":"running","imageCommit":"5081ce7","upToDate":true,"pid":32832,"health":1},{"name":"webui","ready":1,"replicas":1,"image":"5081ce7","age":"Wed Dec 16 13:08:11 2026","restarts":1,"phase":"running","imageCommit":"5081ce7","upToDate":true,"pid":32840,"health":1}],"summary":{"ready":2,"total":2},"database":{"path":"/Users/yanglumin/.baihua/db/baihua.db","bytes":798720,"exists":true},"home":"/Users/yanglumin/.baihua"}
```

7.2 停服后重新 `bh start`，pid 变为 34640 / 34656，其余版本与健康字段不变；结束时再次核验：

```json
{"cell":"native","updatedAt":"2026-12-16T05:12:41Z","git":{"head":"5081ce7","branch":"main","dirty":false},"services":[{"name":"server","ready":1,"replicas":1,"image":"5081ce7","age":"Wed Dec 16 13:10:33 2026","restarts":1,"phase":"running","imageCommit":"5081ce7","upToDate":true,"pid":34640,"health":1},{"name":"webui","ready":1,"replicas":1,"image":"5081ce7","age":"Wed Dec 16 13:10:33 2026","restarts":1,"phase":"running","imageCommit":"5081ce7","upToDate":true,"pid":34656,"health":1}],"summary":{"ready":2,"total":2},"database":{"path":"/Users/yanglumin/.baihua/db/baihua.db","bytes":798720,"exists":true},"home":"/Users/yanglumin/.baihua"}
```

### 断言逐条确认

| # | 断言 | 实际值 | 结果 |
|---|---|---|---|
| 1 | `git.head` 等于 `git rev-parse --short HEAD`，且 ≥ `c10f071` | `5081ce7 == 5081ce7`；`git merge-base --is-ancestor c10f071 HEAD` 退出码 `0` | 通过 |
| 2 | `server` / `webui` 的 `imageCommit` 都等于 `git.head`，`upToDate` 都为 `true` | server=`5081ce7 / true`，webui=`5081ce7 / true` | 通过 |
| 3 | 两项 `phase=running`、`health=1` | server=`running / 1`，webui=`running / 1` | 通过 |

**第 0 节全部通过，进入第 7 轮验证。**

缓存规避说明：第 7.1 / 7.3 / 7.4 使用全新的无缓存 Playwright Chromium 上下文，登录后重新导航到目标页；7.2 使用真实 Safari 窗口重新导航。

## 1. 验证结果总览

| 小节 | 验证项 | 判定 |
|---|---|---|
| 7.1 | OCR 进度反馈（阶段文案 + 已用秒数） | **通过**（四条判定全中） |
| 7.2 | 停服说明页（首页 200 / API 502 / 真浏览器 / dashboard 口径） | **通过**（四条判定全中 + dashboard 口径一致） |
| 7.3 | 回归：发票金额自洽（`TEST-20261216-C`） | **通过**（红字拦截 + 未入库） |
| 7.4 | 探索新问题（上传异常文件 + 键盘/焦点） | 记录 3 条：1 条 P1、2 条 P2；未改代码 |

## 2. 7.1 OCR 进度反馈（P1 修复验收）

### 操作

使用真实发票图片 `~/Downloads/baihua-invoices/笔记本.png`。打开「公司记账 → 发票 → 新增发票」，选中该文件后以约 150ms 间隔持续采样（远超任务书要求的每秒一次、至少采到第 8 秒），读取 `#ca-inv-ocr-busy`（阶段文案）、`#ca-inv-ocr-elapsed`（已用秒数）以及 `#ca-inv-ocr-message`，并在早期阶段、模型阶段、第 8 秒及完成时分别截图。

### 实际结果

- 选图后 **0.176 秒**首次看到 `#ca-inv-ocr-busy` = `正在上传并解析发票图片…`、`#ca-inv-ocr-elapsed` = `已等待 0 秒`，无空白等待。
- 已等待 `0 / 1 / 2` 秒期间均显示上传阶段文案；在第 `3` 秒（采样 `t=3.162s`）切换为 `正在调用本机视觉模型识别文字（通常 10–30 秒）…`。
- 秒数从 `0` 递增到 `12`，共 13 个不同值且单调不减。
- 从选图到结果出现总耗时 **13.122 秒**（服务端 OCR 请求 `12888.18ms`）。识别完成时 `#ca-inv-ocr-busy` 与 `#ca-inv-ocr-elapsed` 消失，出现结果提示（实际模型读数取整为 `5345 / 53 / 5399`，命中金额不自洽分支）：
  `已识别并填入表单，但金额不自洽：5345 + 53 ≠ 5399。识别模型可能读错了小数，请核对金额后再保存（清空其中一项可让系统推算）`，样式 `class="small mb-2 ca-error"`。
- 完成后等待 1.2 秒复查：`busy=null`、`elapsed=null`，结果提示保持不变，计时器未继续运行。

时间序列（每个已用秒数首次出现的一帧 + 完成帧）：

```text
t=0.176s  busy="正在上传并解析发票图片…"                              elapsed="已等待 0 秒"
t=1.167s  busy="正在上传并解析发票图片…"                              elapsed="已等待 1 秒"
t=2.239s  busy="正在上传并解析发票图片…"                              elapsed="已等待 2 秒"
t=3.162s  busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 3 秒"
t=4.313s  busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 4 秒"
t=5.232s  busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 5 秒"
t=6.153s  busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 6 秒"
t=7.230s  busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 7 秒"
t=8.150s  busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 8 秒"
t=9.141s  busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 9 秒"
t=10.212s busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 10 秒"
t=11.284s busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 11 秒"
t=12.203s busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…"      elapsed="已等待 12 秒"
t=13.122s （识别完成）busy=null  elapsed=null  message="已识别并填入表单，但金额不自洽：5345 + 53 ≠ 5399。…"
```

### 证据

- 采样统计：`uploadSamplesCount=19`（已用秒数 <3 的帧全部为上传文案）、`modelSamplesCount=64`（已用秒数 ≥3 的帧全部为模型文案）、`noModelEarly=true`、`distinctElapsedCount=13`、`monotonic=true`、`busyGoneAtEnd=true`。
- 服务端日志（`~/.baihua/logs/server.log` 第 161218 / 161244 / 161248 行）：
  ```text
  [13:09:26 INF] Request starting HTTP/1.1 POST http://127.0.0.1:8788/api/company-accounting/invoices/ocr - application/json; charset=utf-8 null
  [13:09:39 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 338）
  [13:09:39 INF] Request finished HTTP/1.1 POST http://127.0.0.1:8788/api/company-accounting/invoices/ocr - 200 null application/json; charset=utf-8 12888.1806ms
  ```
- 截图：`docs/ux/shots/mac7/s7.1-01-ocr-progress-early.png`（t=0.176s，上传阶段 + 已等待 0 秒）、`s7.1-02-ocr-progress-model.png`（t=3.162s，模型阶段 + 已等待 3 秒）、`s7.1-03-ocr-progress-8s.png`（t=8.150s，已等待 8 秒）、`s7.1-04-ocr-result.png`（完成结果提示）。

### 判定

**通过（四条判定全中）**：

| 判定标准 | 证据 | 结果 |
|---|---|---|
| 选图后 1 秒内出现阶段提示与计数 | t=0.176s 出现上传文案 + `已等待 0 秒` | 通过 |
| 前 3 秒上传文案，之后切换模型文案 | 已用 0/1/2 秒全为上传文案（19 帧）；3 秒起全为模型文案（64 帧），无提前出现 | 通过 |
| 秒数实际递增（至少 3 个不同值且单调） | `0→12` 共 13 个值，单调不减 | 通过 |
| 完成后阶段提示与秒数消失，出现结果提示 | 13.122s 时 busy/elapsed 为 null，出现结果提示；1.2s 后仍为 null | 通过 |

模型本次将金额读为整数 `5345 / 53 / 5399`，因此触发了既有的金额不自洽红字提示，属于如实记录的正常分支。

## 3. 7.2 停服说明页（P2 修复验收）

### 操作

```bash
bh stop
sleep 3
curl -s -o /tmp/o.html -w "status=%{http_code} type=%{content_type}\n" http://192.168.3.19/
grep -o "<title>[^<]*</title>" /tmp/o.html
grep -c "本地服务没有运行" /tmp/o.html
curl -s -o /dev/null -w "api=%{http_code}\n" http://192.168.3.19/api/company-accounting/invoices
```

随后用真实 Safari 窗口打开 `http://192.168.3.19/` 并截图；在停服状态下执行 `bh dashboard`，记录终端输出与 Safari 最终页面；最后执行 `bh start` 恢复并复查状态与首页状态码。全程未执行 `bh proxy install`。

### 实际结果

- 停服 `bh stop` 输出：`[stop] stop 完成：server webui`。
- 首页返回 `200` 且 `content_type=text/html`；标题为 `百花 · 本地服务未启动`；`本地服务没有运行` 出现 1 次；正文包含三条恢复方式（`双击「百花」图标`、`bh start`、`bh dashboard`）。
- `/api/company-accounting/invoices` 仍返回 **502**，说明说明页只替换页面，没有污染接口返回。
- 真实 Safari 窗口正常渲染说明页（非乱码/非空白），页面标题为「百花 · 本地服务未启动」，正文列出三条恢复方式，并有「重新加载」按钮。
- 停服状态下 `bh dashboard` 终端输出：
  ```text
  [dashboard] CLI token 获取失败（WebUI 未就绪？先 bh start / bh logs webui）
  [dashboard] URL: http://192.168.3.19/
  DASHBOARD_EXIT=0
  ```
  Safari 最终窗口标题/URL 为 `百花 · 本地服务未启动` / `192.168.3.19/`，页面内容为停服说明页；与终端「WebUI 未就绪」及打开根地址的表达一致，没有出现矛盾信息（没有 502 裸页、没有旧缓存应用页）。
- 恢复执行 `bh start`：`[start] server: ready（http://127.0.0.1:8788/health）`、`[start] webui: ready（http://127.0.0.1:5177/）`、`[start] start 完成：server webui`；`bh status --json` 两项 `running / health=1 / upToDate=true`；`curl` 恢复后首页返回 `302`。

### 证据

```text
[stop] stop 完成：server webui
status=200 type=text/html
<title>百花 · 本地服务未启动</title>
1
api=502
--- recovery methods ---
双击「百花」图标
bh start
bh dashboard
```

停服时 Safari 可访问性树（节选）：

```text
HTML内容 Description: 百花 · 本地服务未启动, URL: 192.168.3.19/
标题 本地服务没有运行, Value: 1
文本 你看到的是 nginx 给出的提示页：入口是通的，但百花的服务进程（WebUI 5177 / 后端 8788）当前不在。 数据都存在本机，没有任何东西丢失。
文本 1. 双击「百花」图标：在「应用程序」、启动台，或聚焦搜索里输入「百花」。它会自动启动服务并打开首页。
文本 2. 打开终端，运行 bh start
文本 3. 或者运行 bh dashboard：启动服务后直接打开已带登录令牌的首页。
按钮 重新加载
```

恢复输出：

```text
[start] server: ready（http://127.0.0.1:8788/health）
[start] webui: ready（http://127.0.0.1:5177/）
[start] start 完成：server webui
恢复后 status=302
```

- 停服状态 `bh status --json`：server/webui 均 `phase=stopped`、`ready=0`、`health=0`，`summary={"ready":0,"total":2}`。
- 截图：`docs/ux/shots/mac7/s7.2-01-offline-page-safari.png`（真实 Safari 窗口打开停服说明页）、`docs/ux/shots/mac7/s7.2-02-dashboard-offline.png`（停服下执行 `bh dashboard` 后 Safari 最终仍落在说明页）。

### 判定

**通过（四条判定全中 + 额外 dashboard 口径一致）**：

| 判定标准 | 证据 | 结果 |
|---|---|---|
| 首页返回 200 且 `content_type` 为 `text/html` | `status=200 type=text/html` | 通过 |
| 标题正确，正文含「本地服务没有运行」与三条恢复方式 | `<title>百花 · 本地服务未启动</title>`；计数 `1`；三条文案均 grep 命中 | 通过 |
| `/api/company-accounting/invoices` 仍为 502 | `api=502` | 通过 |
| 真实浏览器窗口渲染并截图 | Safari 实窗截图 `s7.2-01-offline-page-safari.png` 与 AX 文本 | 通过 |

额外项：停服 `bh dashboard` 终端提示「WebUI 未就绪」并打开根地址，Safari 落到同一张说明页，口径一致，判定通过。

## 4. 7.3 回归：发票金额自洽

### 操作

在公司记账 → 发票 → 新增发票中填写：号码 `TEST-20261216-C`、对方 `回归测试`、不含税 `5345`、税额 `53`、价税合计 `5399`，点击「保存」。记录请求、提示文本、列表与刷新后的结果，并检查接口与数据库；未在测试后删除（本来未入库）。

### 实际结果

- 保存后未入库，未发出任何创建发票的非 GET 请求（`writesAfterClick=[]`、`writesTotal=[]`）。
- 出现红字提示，文本与任务书期望逐字一致：
  `不含税金额 + 税额 与价税合计不一致：5345 + 53 ≠ 5399，请核对金额（或清空其中一项由系统推算）`
  元素类名 `ca-error small mt-2`。
- 列表立即查询 `TEST-20261216-C` 行数为 0；刷新后仍为 0；发票查询接口（200）响应不包含该号码（响应为 `[]`，长度 2）；数据库 `CompanyInvoices` 总行数为 0。
- 没有出现保存成功提示或弹窗（`flash=null`、`modalOpen=false`）。

### 证据

```json
{
  "beforeSubmit": {"number":"TEST-20261216-C","counterparty":"回归测试","excl":"5345","tax":"53","total":"5399"},
  "afterSubmit": {
    "errors": [{"text":"不含税金额 + 税额 与价税合计不一致：5345 + 53 ≠ 5399，请核对金额（或清空其中一项由系统推算）","className":"ca-error small mt-2"}],
    "flash": null,
    "modalOpen": false
  },
  "writesAfterClick": [],
  "rowsImmediatelyC": 0,
  "rowsAfterReloadC": 0,
  "apiCheck": {"status": 200, "containsTestNumber": false, "length": 2},
  "writesTotal": []
}
```

- 服务端日志（`~/.baihua/logs/server.log` 第 162724 行附近，13:10:53–13:10:54）仅见发票列表 GET，无 `POST /api/company-accounting/invoices`：
  ```text
  [13:10:53 INF] Request finished HTTP/1.1 GET http://127.0.0.1:8788/api/company-accounting/invoices?year=2026&direction=output - 200 null application/json; charset=utf-8 3.2432ms
  [13:10:54 INF] Request starting HTTP/1.1 GET http://192.168.3.19/api/company-accounting/invoices?year=2026&direction=output - null null
  [13:10:54 INF] Request finished HTTP/1.1 GET http://192.168.3.19/api/company-accounting/invoices?year=2026&direction=output - 200 null application/json; charset=utf-8 7.541ms
  ```
- 数据库只读查询：`sqlite3 -readonly ~/.baihua/db/baihua.db "select count(*) from CompanyInvoices; ..."` → `0`。
- 截图：`docs/ux/shots/mac7/s7.3-01-invoice-error.png`（表单值 + 红字提示 + 列表 0 张）。

### 判定

**通过**。红字校验文案逐字命中，确实未向后端提交创建请求、未入库；测试数据无需删除，数据库无残留（总数 0）。

## 5. 7.4 探索性检查（限时 20 分钟，只记录不改代码）

范围选择两个方向（未全做）：**上传异常文件**、**键盘与焦点**。测试期间未修改任何代码，也未点击会成功保存的操作；最终 `CompanyInvoices` 总数为 0。

### 操作

1. 上传异常文件：每次刷新表单后，通过发票上传控件依次选择：`unsupported.txt`（文本）、`empty.png`（0 字节）、真实 `笔记本.pdf`（150.4 KB）、`img-9mb.png`（9 MB 图片）、`pdf-21mb.pdf`（21 MB PDF）、`not-invoice.png`（百花公司记账页界面 PNG 截图，219.3 KB，非发票）。记录 `#ca-inv-ocr-message` 文本/样式、待保存原件区域、是否调用 OCR 以及表单字段。
2. 键盘与焦点：在新增发票表单填写号码/金额，聚焦「保存」按 Enter 触发校验错误，读取 `document.activeElement`、`.ca-error` 的 ARIA 属性及金额字段的 `aria-invalid`/`aria-describedby`；另从 `#ca-inv-ocr-file` 起按 Tab 记录焦点顺序直到「保存」。

### 实际结果

异常文件上传结果汇总：

| 文件 | 结果提示 | 样式 | 是否保留原件 |
|---|---|---|---|
| `unsupported.txt` | `不支持的发票文件格式（支持 JPG / PNG / WebP / GIF / PDF / OFD / XML）` | `ca-error`（红） | 否 |
| `empty.png`（0 B） | `选择的文件为空` | `ca-error`（红） | 否 |
| `invoice.pdf`（真实 PDF） | `PDF 暂不支持自动识别，已作为发票原件保留，请手工填写后保存` | `ca-error`（红） | **是**（`待保存原件（尚未保存）：invoice.pdf（150.4 KB）`） |
| `img-9mb.png`（9 MB） | `图片过大（最多 8 MB）` | `ca-error`（红） | **是**（`待保存原件（尚未保存）：img-9mb.png（9 MB）` + 缩略图） |
| `pdf-21mb.pdf`（21 MB） | `发票原件过大（最多 20 MB）` | `ca-error`（红） | 否 |
| `not-invoice.png`（界面截图） | `已识别并填入表单，请核对后保存；所选原件将随发票一起保存（不会自动保存）` | `text-muted`（灰，普通成功） | 是 |

`not-invoice.png` 实际被填入的字段（两次上传结果一致，耗时 5.5–6.0 秒）：

```json
{"kind":"general","date":"2024-12-16","number":"00334234","code":"","counterparty":"","taxno":"","item":"笔记本","taxrate":"0.06","excl":"1200","tax":"72","total":"1272"}
```

服务端日志确认两次对 `not-invoice.png` 均真实调用了 MLX 视觉模型并返回 200（`text length 288`）：

```text
[13:11:35 INF] Request starting ... POST .../api/company-accounting/invoices/ocr ...
[13:11:41 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 288）
[13:11:41 INF] Request finished ... 200 ... 5885.2744ms
[13:12:05 INF] Request starting ... POST .../api/company-accounting/invoices/ocr ...
[13:12:11 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 288）
[13:12:11 INF] Request finished ... 200 ... 5385.6046ms
```

键盘/焦点结果：

- 从 `#ca-inv-ocr-file` 连续 Tab，可依次经过方向、票种、状态、开票日期、发票号码、发票代码、对方名称、对方税号、项目名称、税率、不含税金额、税额、价税合计、关联流水、备注、可抵扣，**第 26 步到达「保存」**，表单可完整用 Tab 走完（Chromium 原生 date 输入占 4 个 Tab 停靠点）。
- 提交缺失必填项时（`TEST-20261216-FOCUS` 未填对方名称，聚焦「保存」按 Enter），出现红字 `请填写对方名称`，但焦点仍停在 `BUTTON`「保存」上，未移动到出错的「对方名称」字段或错误提示。
- 错误元素 `.ca-error` 的 `role` / `aria-live` / `aria-atomic` 均为 `null`；`#ca-inv-excl` / `#ca-inv-tax` / `#ca-inv-total` 的 `aria-invalid`、`aria-describedby` 均为 `null`。

### 证据

- 截图：`docs/ux/shots/mac7/s7.4-01-noninvoice-image.png`、`s7.4-01b-noninvoice-filled.png`（界面截图预览旁显示灰色成功提示，并可见填入的号码 `00334234`、日期 `2024-12-16`、项目 `笔记本`、税率 `0.06`、1200 / 72 / 1272）、`s7.4-02-image-too-large.png`（9 MB 图：原件保留框与红字「图片过大（最多 8 MB）」并存）、`s7.4-03-pdf-too-large.png`（21 MB PDF 拒绝）、`s7.4-04-error-focus.png`（缺对方名称红字，焦点仍在「保存」）。
- 焦点/ARIA 原始结果：
  ```json
  {
    "activeBeforeSubmit": {"tag":"BUTTON","text":"保存"},
    "focusAfterError": {
      "activeElement": {"tag":"BUTTON","id":null,"text":"保存","className":"btn btn-primary btn-sm"},
      "errorText": ["请填写对方名称"],
      "errorAria": [{"role":null,"ariaLive":null,"ariaAtomic":null}],
      "fields": [
        {"sel":"#ca-inv-excl","ariaInvalid":null,"ariaDescribedby":null},
        {"sel":"#ca-inv-tax","ariaInvalid":null,"ariaDescribedby":null},
        {"sel":"#ca-inv-total","ariaInvalid":null,"ariaDescribedby":null}
      ]
    },
    "tabSequenceStepsToSave": 26
  }
  ```

### 发现列表

#### 发现 1（P1）非发票图片被判“识别成功”，自动填入臆造发票字段

- **位置**：公司记账 → 发票 → 新增发票 → 电子发票上传/识别（`#ca-inv-ocr-file` / `#ca-inv-ocr-message`）
- **现状**：上传一张明显不是发票的界面截图（`not-invoice.png`），5.5–6.0 秒后显示灰色普通成功提示「已识别并填入表单，请核对后保存；所选原件将随发票一起保存（不会自动保存）」，并填入号码 `00334234`、开票日期 `2024-12-16`、项目 `笔记本`、税率 `0.06`、不含税 1200、税额 72、价税合计 1272 等看似完整的发票数据；对方名称为空。
- **后果**：用户选错文件（截图/照片/无关图片）时系统不拒绝，反而生成金额自洽的虚假发票字段且用成功样式提示，只靠用户逐项核对；容易把臆造数据保存入账，污染账本与后续税费估算。
- **建议**：识别流程增加“是否有效发票”的校验/置信度或关键字段完整性判断；非发票或低置信度结果不显示普通成功文案，改为警示提示「未识别到有效发票信息，请更换图片或手工填写」，不要预填臆造字段（或要求用户确认后再填入）。
- **判定级别**：**P1**

#### 发现 2（P2）PDF / 超 OCR 上限的大图已保留原件，却显示红色错误样式且文案未说明“仅不自动识别”

- **位置**：新增发票 → 上传/识别提示区 `#ca-inv-ocr-message`
- **现状**：上传 `invoice.pdf` 后，上方已有「待保存原件（尚未保存）：invoice.pdf（150.4 KB）」，下方提示却是红色 `ca-error`：「PDF 暂不支持自动识别，已作为发票原件保留，请手工填写后保存」。上传 9 MB 图片（>8 MB OCR 上限、≤20 MB 原件上限）后显示红色 `图片过大（最多 8 MB）`，同时原件仍保留在待保存原件框；只有 21 MB PDF 才真正不保留并提示「发票原件过大（最多 20 MB）」。
- **后果**：红字“错误”与“已保留原件可手工填写”语义冲突，用户可能误以为文件未被接受而移除/反复重选；9 MB 图只看到“图片过大（最多 8 MB）”，不知道原件其实仍保留，和页面提示的“原件保存上限 20 MB”看起来矛盾。
- **建议**：区分错误与提示样式；PDF/大图已保留原件的场景用中性或警告色，并明确写「未自动识别，但原件已保留可手工填写」；超过 OCR 上限但已保留时文案改为「超过自动识别上限 8 MB，原件已保留，可手工填写」。
- **判定级别**：**P2**

#### 发现 3（P2）保存校验失败后焦点停在「保存」按钮，错误未关联字段且无 aria-live

- **位置**：新增发票表单的保存按钮、`.ca-error` 提示与出错字段
- **现状**：键盘聚焦「保存」按 Enter 提交缺失必填项时，红字 `请填写对方名称` 出现，但 `document.activeElement` 仍是「保存」按钮；`.ca-error` 无 `role` / `aria-live` / `aria-atomic`，金额等字段无 `aria-invalid` / `aria-describedby`。Tab 顺序本身可完整走完表单（第 26 步到「保存」）。
- **后果**：键盘/读屏用户提交后不知道哪个字段出错，也收不到读屏播报，需要 Shift+Tab 逐个查找；视觉上红字在底部，焦点却留在按钮，纠错路径不直接。
- **建议**：校验失败时把焦点移到首个出错字段（或可聚焦的错误摘要），给错误容器加 `role="alert"`/`aria-live`，并给出错字段设置 `aria-invalid` 与 `aria-describedby` 关联对应红字，同时保留字段旁提示。
- **判定级别**：**P2**

### 判定

7.4 探索已完成（仅选两个方向，未做全量四个方向），共记录 1 条 P1、2 条 P2；按要求只记录问题、未修改代码、未产生入库测试数据。

## 6. 截图清单

- `docs/ux/shots/mac7/s7.1-01-ocr-progress-early.png` — 7.1 t=0.176s：上传阶段 + 已等待 0 秒
- `docs/ux/shots/mac7/s7.1-02-ocr-progress-model.png` — 7.1 t=3.162s：模型阶段 + 已等待 3 秒
- `docs/ux/shots/mac7/s7.1-03-ocr-progress-8s.png` — 7.1 t=8.150s：模型阶段 + 已等待 8 秒
- `docs/ux/shots/mac7/s7.1-04-ocr-result.png` — 7.1 完成：阶段/计时消失，出现金额不自洽红字
- `docs/ux/shots/mac7/s7.2-01-offline-page-safari.png` — 7.2 真实 Safari 窗口停服说明页
- `docs/ux/shots/mac7/s7.2-02-dashboard-offline.png` — 7.2 停服下执行 `bh dashboard` 后 Safari 最终页面
- `docs/ux/shots/mac7/s7.3-01-invoice-error.png` — 7.3 金额不自洽红字拦截 + 列表 0 张
- `docs/ux/shots/mac7/s7.4-01-noninvoice-image.png` — 7.4 非发票截图上传后灰色成功提示与原件预览
- `docs/ux/shots/mac7/s7.4-01b-noninvoice-filled.png` — 7.4 非发票截图被填入的号码/日期/金额字段
- `docs/ux/shots/mac7/s7.4-02-image-too-large.png` — 7.4 9 MB 图：原件保留框与红字「图片过大（最多 8 MB）」
- `docs/ux/shots/mac7/s7.4-03-pdf-too-large.png` — 7.4 21 MB PDF 拒绝提示
- `docs/ux/shots/mac7/s7.4-04-error-focus.png` — 7.4 缺对方名称红字与焦点仍在「保存」

## 7. 结论与补充说明

1. **7.1 通过**：四条判定全中；阶段文案按 0–2 秒上传、3 秒起模型切换，秒数 0→12 单调递增，完成后阶段与计时器消失并显示结果提示；总耗时 13.122 秒（模型把金额读成整数 `5345 / 53 / 5399`，触发既有金额不自洽红字分支）。
2. **7.2 通过**：首页 200 + `text/html`、标题/正文/三条恢复方式齐全，API 仍 502，真实 Safari 窗口渲染正常；停服 `bh dashboard` 的终端「WebUI 未就绪」与浏览器落到同一说明页口径一致；恢复后首页 302、服务两项 `running / health=1`。
3. **7.3 通过**：红字文案逐字命中，无创建请求，列表/刷新/接口/数据库均无 `TEST-20261216-C`；无残留测试数据。
4. **7.4 记录 3 条待跟进**：1 条 P1（非发票图片产生灰色成功提示与臆造预填数据）、2 条 P2（PDF/超限图保留原件却红色错误提示且未说明；报错后焦点停留保存按钮且无 aria-live/aria-invalid）。按要求未改代码、未深挖。
5. **未执行 `bh proxy install`**：全程遵守用户禁止要求，未运行 `bh proxy install` 或等价安装/修改系统代理的操作；nginx 仅按既有配置提供停服说明页。
6. **限制**：7.4 仅覆盖「上传异常文件」与「键盘/焦点」两个方向；未做新账套空状态、CSV 导入模板方向。7.4 焦点测试触发的是缺失必填项校验（`请填写对方名称`），金额不自洽错误使用同一 `.ca-error` 结构与保存按钮。
