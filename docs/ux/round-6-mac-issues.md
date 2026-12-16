# 百花第 6 轮 macOS 验收报告（发票金额自洽提示）

- 验收时间：2026-12-16 12:50–12:53（本地时间）
- 验收范围：`2e727da` 引入的「发票金额自洽校验」在界面上的实际效果
- 验证地址：`http://192.168.3.19/company-accounting`（公司记账 → 发票 → 新增发票）

## 0. 前置断言与版本自证

```text
$ git rev-parse --short HEAD
e52553b
$ git merge-base --is-ancestor 2e727da HEAD; echo $?
0
$ git log -3 --oneline
e52553b docs(ux): 新增第 6 轮 mac 验收任务书（发票金额自洽提示）
2e727da fix(ux): OCR 预填后立即校验发票金额自洽，保存前给出可读提示
5f98c89 docs(ux): 新增第 5 轮 mac 实机验证报告（版本对齐后）
```

`e52553b` 是 `2e727da` 的后代（仅在其上追加第 6 轮任务书文档，未改业务代码）。

首次执行 `bh status --json` 时，服务仍运行在 `2e727da` 产物上（server / webui `imageCommit=2e727da`、`upToDate=false`，与当前 `git.head=e52553b` 不一致）。按任务书要求先执行 `bh deploy` 对齐：

```text
[build] 发布完成（commit e52553b）
[install] 已安装 /Users/yanglumin/.local/bin/bh（自包含定位器，仓库改名/移动后无需重装）
[start] server: ready（http://127.0.0.1:8788/health）
[start] webui: ready（http://127.0.0.1:5177/）
[start] start 完成：server webui
DEPLOY_EXIT=0
```

部署后 `bh status --json` 原样输出：

```json
{"cell":"native","updatedAt":"2026-12-16T04:50:17Z","git":{"head":"e52553b","branch":"main","dirty":false},"services":[{"name":"server","ready":1,"replicas":1,"image":"e52553b","age":"Wed Dec 16 12:50:09 2026","restarts":1,"phase":"running","imageCommit":"e52553b","upToDate":true,"pid":26971,"health":1},{"name":"webui","ready":1,"replicas":1,"image":"e52553b","age":"Wed Dec 16 12:50:09 2026","restarts":1,"phase":"running","imageCommit":"e52553b","upToDate":true,"pid":26979,"health":1}],"summary":{"ready":2,"total":2},"database":{"path":"/Users/yanglumin/.baihua/db/baihua.db","bytes":798720,"exists":true},"home":"/Users/yanglumin/.baihua"}
```

构建产物版本标记：

```text
~/.baihua/bin/webui/.build-commit → commit=e52553b branch=main builtAt=2026-12-16T04:50:08Z
~/.baihua/bin/server/.build-commit→ commit=e52553b branch=main builtAt=2026-12-16T04:50:05Z
```

文案存在于产物中：

```text
$ python3 -c "print('金额不自洽'.encode('utf-8') in open('/Users/yanglumin/.baihua/bin/webui/bh-webui.dll','rb').read())"
True
```

### 断言逐条确认

| # | 断言 | 实际值 | 结果 |
|---|---|---|---|
| 1 | `git.head` 等于 `git rev-parse --short HEAD`，且 ≥ `2e727da` | `e52553b` == `e52553b`，且 `git merge-base --is-ancestor 2e727da HEAD` 退出码 0 | 通过 |
| 2 | `server` / `webui` 的 `imageCommit` 都等于 `git.head` | server=`e52553b`，webui=`e52553b` | 通过 |
| 3 | 两项 `upToDate=true`、`phase=running`、`health=1` | server=`true / running / 1`，webui=`true / running / 1` | 通过 |

**第 0 节全部通过，进入第 1 节验证。**

缓存规避说明：使用全新的无缓存 Playwright 浏览器上下文打开页面，并在页面加载后发送了 `Meta+Shift+R`（Cmd+Shift+R）；headless Chromium 下该快捷键未触发导航，脚本随即回退执行 `page.reload({ waitUntil: 'networkidle' })`，保证页面与前端资源均为当前产物的全新加载结果。

## 1. 验证结果总览

| 小节 | 验证项 | 判定 |
|---|---|---|
| 6.1 | 手动构造不自洽 → 保存必须被拦 | **通过**（文案正确 + 确认未入库） |
| 6.2 | OCR 预填后的即时提示 | **通过**（命中「模型读错 → 金额不自洽红字」分支） |
| 6.3 | 只填两项 → 正常保存并推算 | **通过**（保存成功，价税合计 `5,399.00`；测试发票已清理） |

### 6.1 手动构造不自洽 → 保存必须被拦

- **操作**：进入「公司记账 → 发票 → 新增发票」，填写发票号码 `TEST-20261216-A`、对方名称 `验收测试`、不含税金额 `5345`、税额 `53`、价税合计 `5399`，点击「保存」。
- **实际结果**：未保存成功；表单保存按钮下方立即出现红字校验提示，列表中没有出现该发票，刷新页面后仍不存在。整个保存动作未向后端发出任何 POST/PUT 请求。
- **证据**：
  - 提交前的表单值：`{"number":"TEST-20261216-A","counterparty":"验收测试","excl":"5345","tax":"53","total":"5399"}`
  - 错误元素：`div.ca-error.small.mt-2`（`class="ca-error small mt-2"`）
  - 错误文本（与期望逐字一致）：
    `不含税金额 + 税额 与价税合计不一致：5345 + 53 ≠ 5399，请核对金额（或清空其中一项由系统推算）`
  - 未入库证据：保存后发票列表不含 `TEST-20261216-A`；非 GET 发票接口请求记录为 `[]`；刷新后 `TEST-20261216-A`、`TEST-20261216-B` 行数均为 `0`。
  - 服务端日志交叉核对：`12:51:29`–`12:51:40` 期间仅有 `GET /api/company-accounting/invoices?year=2026&direction=output`（`~/.baihua/logs/server.log` 第 151200/151317/151665/151748 行），无 `POST /api/company-accounting/invoices`。
  - 截图：`docs/ux/shots/mac6/s6.1-01-error.png`（表单红字 + 列表共 0 张）、`docs/ux/shots/mac6/s6.1-02-list-absent.png`（列表空态）。
- **判定**：**通过**。文案正确且确实未入库，不存在「只出文案但实际入库」的校验绕过。

### 6.2 OCR 预填后的即时提示

- **操作**：刷新重置表单后，在「新增发票」上传 `~/Downloads/baihua-invoices/笔记本.png`，等待 OCR 识别完成，读取 `#ca-inv-excl` / `#ca-inv-tax` / `#ca-inv-total` 三个实际值及 `#ca-inv-ocr-message` 的文本与类名。
- **实际结果**：OCR 首次即读出整数金额（不自洽）：
  - 实际返回值：不含税 `5345`、税额 `53`、价税合计 `5399`（`5345 + 53 ≠ 5399`）；
  - `#ca-inv-ocr-message` 完整文本：
    `已识别并填入表单，但金额不自洽：5345 + 53 ≠ 5399。识别模型可能读错了小数，请核对金额后再保存（清空其中一项可让系统推算）`
  - 类名：`small mb-2 ca-error`，`classList.contains('ca-error') === true`；
  - 未显示普通成功文案「已识别并填入表单，请核对后保存…」，符合任务书表格第一行「读错 → 金额不自洽 + 三个数 + ca-error」的期望。
  - 本次识别耗时约 12.78 秒；因首次已命中不自洽分支，未再重试。
- **证据**：
  - 三个实际值：`excl="5345"`、`tax="53"`、`total="5399"`；`balanced=false`（`|5345 + 53 − 5399| = 1 > 0.01`）。
  - 完整文本与类名见上；OCR 预填的发票号码为 `26222000000083048881`，对方名称为 `杨禄敏`。
  - 截图：`docs/ux/shots/mac6/s6.2-01-ocr-result.png`（红字提示含三个数字与「金额不自洽」）。
  - 服务端日志（`~/.baihua/logs/server.log` 第 151799 / 151821 / 151823 / 151825 行）：
    ```text
    [12:51:40 INF] Request starting HTTP/1.1 POST http://127.0.0.1:8788/api/company-accounting/invoices/ocr - application/json; charset=utf-8 null
    [12:51:53 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 338）
    [12:51:53 INF] Executed action ...RecognizeInvoice ... in 12645.9848ms
    [12:51:53 INF] Request finished HTTP/1.1 POST http://127.0.0.1:8788/api/company-accounting/invoices/ocr - 200 null application/json; charset=utf-8 12650.805ms
    ```
- **判定**：**通过**（不自洽分支通过）。模型将 `5345.54 / 53.46 / 5399.00` 读成 `5345 / 53 / 5399` 时，界面按预期立即给出红字金额不自洽提示；仅提示、不自动改数，符合本次改动定位。

### 6.3 只填两项 → 应正常保存并推算（防误伤）

- **操作**：刷新重置表单后，新增发票：号码 `TEST-20261216-B`、对方 `验收测试`，只填不含税金额 `5345.54`、税额 `53.46`，价税合计留空；点击「保存」。
- **实际结果**：保存成功，未被自洽校验误拦；页面顶部出现提示 `发票已保存`，表单无 `.ca-error`；列表新增该发票，价税合计显示 `5,399.00`。
- **证据**：
  - 提交前表单值：`{"number":"TEST-20261216-B","counterparty":"验收测试","excl":"5345.54","tax":"53.46","total":""}`
  - 提示：`.ca-flash` 文本 `发票已保存`；表单错误 `formError=[]`。
  - 列表行单元格：
    `["2026-12-16","普票（含数电普票）","TEST-20261216-B","验收测试","5,345.54","1%","53.46","5,399.00","无","有效","未关联","编辑转记账作废 删除"]`
    其中价税合计列（第 8 列）为 **`5,399.00`**。
  - 服务端日志（`~/.baihua/logs/server.log` 第 152326 / 152345 行）：
    ```text
    [12:52:03 INF] Request starting HTTP/1.1 POST http://127.0.0.1:8788/api/company-accounting/invoices - application/json; charset=utf-8 null
    [12:52:03 INF] Request finished HTTP/1.1 POST http://127.0.0.1:8788/api/company-accounting/invoices - 200 null application/json; charset=utf-8 130.5894ms
    ```
  - 截图：`docs/ux/shots/mac6/s6.3-01-saved-full.png`（整页，含「发票已保存」与列表行；固定侧栏在整页拼接处有重复，不影响关键内容）、`docs/ux/shots/mac6/s6.3-02-saved-row.png`（列表行 `TEST-20261216-B`，价税合计 `5,399.00`）。
- **判定**：**通过**。只填两项时正常保存并按两项相加推算价税合计 `5,399.00`，未误伤正常流程。

### 6.3 测试后清理（已清理）

- **操作**：在发票列表中删除测试发票（6.1 的 `TEST-20261216-A` 未入库，无需删除；6.3 的 `TEST-20261216-B` 点击行内「删除」→ 弹窗点击「确认删除」）。
- **实际结果**：`TEST-20261216-B` 删除成功，页面提示 `发票已删除`；刷新后最终列表计数 `TEST-20261216-A = 0`、`TEST-20261216-B = 0`，页面显示「共 0 张 / 当前条件下没有发票」。
- **证据**：
  - 删除弹窗文本：`删除发票 确定删除这张误录的发票吗？ [普票（含数电普票）] TEST-20261216-B · 验收测试 · 5,399.00 · 2026-12-16 已关联流水的发票不能删除，请改为作废；删除后不可恢复。 取消 确认删除`
  - 清理结果：`remainingTestRows=0`，`A.existed=false`，`B.existed=true, deleted=true`；最终刷新后 `{"A":0,"B":0}`。
  - 服务端日志（`~/.baihua/logs/server.log` 第 152464 / 152484 行）：
    ```text
    [12:52:04 INF] Request starting HTTP/1.1 DELETE http://127.0.0.1:8788/api/company-accounting/invoices/d6d880eb-60b0-443c-8427-e996431abe16 - null null
    [12:52:04 INF] Request finished HTTP/1.1 DELETE http://127.0.0.1:8788/api/company-accounting/invoices/d6d880eb-60b0-443c-8427-e996431abe16 - 200 null application/json; charset=utf-8 40.9202ms
    ```
  - 截图：`docs/ux/shots/mac6/s6.3-03-cleaned.png`（清理后列表「共 0 张 / 当前条件下没有发票」）。
- **判定**：测试数据已清理完毕，无残留 `TEST-20261216-A/B`。

## 2. 截图清单

- `docs/ux/shots/mac6/s6.1-01-error.png` — 6.1 保存被拦红字提示（表单 + 列表 0 张）
- `docs/ux/shots/mac6/s6.1-02-list-absent.png` — 6.1 未入库列表空态
- `docs/ux/shots/mac6/s6.2-01-ocr-result.png` — 6.2 OCR 预填后红字「金额不自洽」
- `docs/ux/shots/mac6/s6.3-01-saved-full.png` — 6.3 整页保存成功（含「发票已保存」与发票行）
- `docs/ux/shots/mac6/s6.3-02-saved-row.png` — 6.3 列表行 `TEST-20261216-B`，价税合计 `5,399.00`
- `docs/ux/shots/mac6/s6.3-03-cleaned.png` — 清理后列表空态

## 3. 结论与补充说明

1. **6.1 主判据成立**：手动输入 `5345 / 53 / 5399` 点击保存，红字文案与任务书期望逐字一致，且未向后端发送创建请求、列表中查无此票；不存在绕过校验入库的情况。
2. **6.2 条件判据落在不自洽分支**：模型实际返回 `5345 / 53 / 5399`，`#ca-inv-ocr-message` 带 `ca-error` 类，文本为「已识别并填入表单，但金额不自洽：5345 + 53 ≠ 5399。…」，未误显示普通成功提示；首次即复现，未重试。
3. **6.3 防误伤成立**：只填不含税 `5345.54`、税额 `53.46`，价税合计留空可正常保存，后端推算并在列表显示 `5,399.00`。
4. **未覆盖/限制项**：本轮只验「发票金额自洽提示」单点；未重复验证 OCR 进度反馈、停服 502 等其他问题。第 5 轮附记的模型读数取整现象在 6.2 仍存在（模型读成整数），但本次改动按设计只做提示、不纠正读数，已通过红字提示覆盖该分支。无阻塞项。
