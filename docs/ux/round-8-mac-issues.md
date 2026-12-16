# 第 8 轮 macOS 验收报告（提示分级 + 校验焦点 + 截图攻击回归）

- 日期：2026-12-16
- 环境：macOS（Darwin/arm64）
- 被测版本：本轮修复 `cc037bc`，运行产物 `imageCommit=cc037bc`（server / webui）
- 任务书：`docs/ux/UX_REVIEW_TASK_MAC5.md`

## 0. 前置断言与版本自证

### git 状态

```text
# 操作前
## main...origin/main
HEAD=cc037bc

# git pull --ff-only
Fast-forward cc037bc..164d437
# 仅新增 docs/ux/UX_REVIEW_TASK_MAC5.md

# 操作后
HEAD=164d437
git status --short --branch -> ## main...origin/main（工作区干净）

git merge-base --is-ancestor cc037bc HEAD && echo "head 含本轮修复"
head 含本轮修复
# 退出码 0
```

### 原样 `bh status --json`（测试前，2026-12-16T05:29:21Z）

```json
{"cell":"native","updatedAt":"2026-12-16T05:29:21Z","git":{"head":"164d437","branch":"main","dirty":false},"services":[{"name":"server","ready":1,"replicas":1,"image":"cc037bc","age":"Wed Dec 16 13:25:17 2026","restarts":1,"phase":"running","imageCommit":"cc037bc","upToDate":false,"pid":39591,"health":1},{"name":"webui","ready":1,"replicas":1,"image":"cc037bc","age":"Wed Dec 16 13:25:17 2026","restarts":1,"phase":"running","imageCommit":"cc037bc","upToDate":false,"pid":39599,"health":1}],"summary":{"ready":2,"total":2},"database":{"path":"/Users/yanglumin/.baihua/db/baihua.db","bytes":798720,"exists":true},"home":"/Users/yanglumin/.baihua"}
```

### 运行产物自证

```text
for c in $(bh status --json | python3 -c "... print(' '.join(s['imageCommit'] for s in d['services']))"); do
  git merge-base --is-ancestor cc037bc "$c" && echo "$c ok" || echo "$c 缺少本轮修复"
done
-> cc037bc ok
-> cc037bc ok

~/.baihua/bin/server/.build-commit -> commit=cc037bc branch=main builtAt=2026-12-16T05:25:15Z
~/.baihua/bin/webui/.build-commit  -> commit=cc037bc branch=main builtAt=2026-12-16T05:25:16Z
```

- `HEAD=164d437` 仅比 `cc037bc` 多任务书文档提交，因此 `upToDate=false` 符合任务书允许项；两个运行产物的 `imageCommit` 均含 `cc037bc`。
- `server` / `webui` 均 `phase=running`、`health=1`（summary ready 2/2）。
- 8.1–8.4 阶段未执行 `bh deploy`；随后按任务书第 6 节（8.5）连续执行两次 `bh deploy` 做耗时实测（见 8.5）。全程**未执行 `bh proxy install`** 或任何等价代理安装/修改操作。
- 8.5 前复查 `bh status --json`（2026-12-16T05:34:24Z）服务状态与产物版本不变（server pid 39591 / webui pid 39599，均 running / health=1，imageCommit=cc037bc）；8.5 两次部署后的最终状态见 8.5。

---

## 8.1 识别提示分级（颜色必须分开）

公共证据读取方式：每次在「公司记账 → 发票」上传对应文件，读取 `#ca-inv-ocr-message` 的 `className`、`color`、`role`、`aria-live`、`textContent`，并用临时元素解析 `--bh-danger` 得到 `dangerResolved`；下列均为原始值。

### 用例 A：真实发票（`~/Downloads/baihua-invoices/笔记本.png`）

- **操作**：上传真实发票图片，等待 OCR 结束。
- **实际结果**：耗时 13013 ms；识别结果被接受并预填表单，但模型把小数读成整数，金额校验不自洽，显示警告态（任务书允许 A 落在警告态，如实记录）；未出现红字错误。
- **证据**：
  - `className="small mb-2 ca-warn"`
  - `color="rgb(138, 90, 18)"`
  - `dangerVar="#c0433f"`，`dangerResolved="rgb(192, 67, 63)"`，`colorNeDanger=true`
  - `role="status"`，`live="polite"`
  - `text="已识别并填入表单，但金额不自洽：5345 + 53 ≠ 5399。识别模型可能读错了小数，请核对金额后再保存（清空其中一项可让系统推算）"`
  - 待保存原件框：`待保存原件（尚未保存）：笔记本.png（397.8 KB）`，缩略图存在 `hasThumb=true`
  - 字段：`number=26222000000083048881`、`counterparty=杨禄敏`、`item=电子计算机*笔记本电脑`、`taxrate=0.01`、`excl=5345`、`tax=53`、`total=5399`
  - 截图：`docs/ux/shots/mac8/s8.1-01-real-invoice.png`
- **判定**：通过（`ca-warn` 不等于 danger 色；因金额读成整数触发警告态，任务书明确允许）。

### 用例 B：9 MB 图片（`/tmp/mac8/img-9mb.png`，>8 MB 识别上限、≤20 MB 原件上限）

- **操作**：上传 9 MB PNG，等待提示。
- **实际结果**：耗时 408 ms；不自动识别，但作为原件保留，提示可手工填写。
- **证据**：
  - `className="small mb-2 ca-warn"`
  - `color="rgb(138, 90, 18)"`
  - `dangerVar="#c0433f"`，`dangerResolved="rgb(192, 67, 63)"`，`colorNeDanger=true`
  - `role="status"`，`live="polite"`
  - `text="图片超过自动识别上限 8 MB，已作为发票原件保留；可手工填写下方表单后一起保存"`
  - 待保存原件框：`待保存原件（尚未保存）：img-9mb.png（9 MB）`，`hasThumb=true`（原件确实保留）
  - 字段均为空（`taxrate=0.01` 为表单默认值）
  - 截图：`docs/ux/shots/mac8/s8.1-02-image-9mb-warn.png`
- **判定**：通过（`ca-warn`、非 danger 色；文案含「已作为发票原件保留」与「手工填写」；原件框内确有该文件）。

### 用例 C：PDF（`/tmp/mac8/invoice.pdf`）

- **操作**：上传 PDF，等待提示。
- **实际结果**：耗时 167 ms；不做自动识别，保留原件并提示手工填写；无否定表述「暂不支持」。
- **证据**：
  - `className="small mb-2 ca-warn"`
  - `color="rgb(138, 90, 18)"`
  - `dangerVar="#c0433f"`，`dangerResolved="rgb(192, 67, 63)"`，`colorNeDanger=true`
  - `role="status"`，`live="polite"`
  - `text="PDF 不做自动识别，已作为发票原件保留；请手工填写下方表单后一起保存"`
  - 待保存原件框：`待保存原件（尚未保存）：invoice.pdf（150.4 KB）`，`hasThumb=false`
  - 字段均为空
  - 截图：`docs/ux/shots/mac8/s8.1-03-pdf-warn.png`
- **判定**：通过（`ca-warn`、非 danger 色；含「已作为发票原件保留」；无「暂不支持」）。

### 对照用例 D：0 字节文件（`/tmp/mac8/empty.png`）

- **操作**：上传 0 字节 PNG。
- **实际结果**：耗时 166 ms；报错 `选择的文件为空`。
- **证据**：
  - `className="small mb-2 ca-error"`
  - `color="rgb(192, 67, 63)"`
  - `dangerVar="#c0433f"`，`dangerResolved="rgb(192, 67, 63)"`，`colorNeDanger=false`（即与 danger 色一致）
  - `role="status"`，`live="polite"`
  - `text="选择的文件为空"`，`pendingBox=null`
  - 截图：`docs/ux/shots/mac8/s8.1-04-zero-byte-error.png`
- **判定**：通过（`ca-error`，仍为红色错误）。

### 对照用例 E：`.txt` 不支持格式（`/tmp/mac8/unsupported.txt`）

- **操作**：上传 `.txt`。
- **实际结果**：耗时 163 ms；报错不支持格式。
- **证据**：
  - `className="small mb-2 ca-error"`
  - `color="rgb(192, 67, 63)"`
  - `dangerVar="#c0433f"`，`dangerResolved="rgb(192, 67, 63)"`，`colorNeDanger=false`
  - `role="status"`，`live="polite"`
  - `text="不支持的发票文件格式（支持 JPG / PNG / WebP / GIF / PDF / OFD / XML）"`，`pendingBox=null`
  - 截图：`docs/ux/shots/mac8/s8.1-05-unsupported-txt-error.png`
- **判定**：通过（`ca-error`，红色错误）。

**8.1 汇总判定**：通过。成功/保留原件的三态均与 danger 色分离（`ca-warn=rgb(138, 90, 18)`，`--bh-danger=#c0433f / rgb(192, 67, 63)`），0 字节与 `.txt` 仍为 `ca-error` 红色（`rgb(192, 67, 63)`）。

---

## 8.2 校验失败后的焦点与 ARIA

公共证据：每个场景都从新加载的「公司记账 → 发票」页填写，点击「保存」后读取 `document.activeElement`、`#ca-inv-form-error` 的 `role` 与字段属性，并在聚焦字段直接键盘输入一个字符验证可继续编辑；同时在 Playwright `page.on('request')` 记录所有 `POST /api/company-accounting/invoices`（不含 `/ocr`）请求，并用服务端日志和数据库复核。

### 8.2.1 清空发票号码 → 点保存

- **操作**：填写对方名称 `回归测试`、金额 `100 / 1 / 101`，发票号码留空，点击「保存」。
- **实际结果**：校验拦截，焦点移动到发票号码输入框；错误提示为 `请填写发票号码`。
- **证据**：
  - `document.activeElement.id="ca-inv-number"`（`INPUT`，`class="form-control form-control-sm"`）
  - `#ca-inv-form-error`：存在，`role="alert"`，`text="请填写发票号码"`
  - `#ca-inv-number`：`aria-invalid="true"`，`aria-describedby="ca-inv-form-error"`，`value=""`
  - 其他字段 `aria-invalid=null`、`aria-describedby=null`
  - 键入 `9` 后：`activeIdAfterType="ca-inv-number"`，`valueAfterType="9"`（焦点仍在出错字段且可输入）
  - 本轮保存请求：`postsDuringAction=0`，浏览器累计 `browserInvoicePostsTotal=0`
  - 截图：`docs/ux/shots/mac8/s8.2-01-number-focus.png`
- **判定**：通过。

### 8.2.2 清空对方名称 → 点保存

- **操作**：填写发票号码 `TEST-20261216-F2`、金额 `100 / 1 / 101`，对方名称留空，点击「保存」。
- **实际结果**：校验拦截，焦点移动到对方名称输入框；错误提示为 `请填写对方名称`。
- **证据**：
  - `document.activeElement.id="ca-inv-counterparty"`（`INPUT`，`class="form-control form-control-sm"`）
  - `#ca-inv-form-error`：存在，`role="alert"`，`text="请填写对方名称"`
  - `#ca-inv-counterparty`：`aria-invalid="true"`，`aria-describedby="ca-inv-form-error"`，`value=""`
  - 其他字段 `aria-invalid=null`、`aria-describedby=null`
  - 键入 `X` 后：`activeIdAfterType="ca-inv-counterparty"`，`valueAfterType="X"`
  - 保存请求：`postsDuringAction=0`，累计 `browserInvoicePostsTotal=0`
  - 截图：`docs/ux/shots/mac8/s8.2-02-counterparty-focus.png`
- **判定**：通过。

### 8.2.3 三项金额全空 → 点保存

- **操作**：填写发票号码 `TEST-20261216-F3`、对方名称 `回归测试`，不含税金额/税额/价税合计均留空，点击「保存」。
- **实际结果**：校验拦截，焦点移动到不含税金额输入框；错误提示为 `不含税金额、税额、价税合计至少填写一项`。
- **证据**：
  - `document.activeElement.id="ca-inv-excl"`（`INPUT`，`class="form-control form-control-sm"`）
  - `#ca-inv-form-error`：存在，`role="alert"`，`text="不含税金额、税额、价税合计至少填写一项"`
  - `#ca-inv-excl`：`aria-invalid="true"`，`aria-describedby="ca-inv-form-error"`，`value=""`
  - 其他字段 `aria-invalid=null`、`aria-describedby=null`
  - 键入 `1` 后：`activeIdAfterType="ca-inv-excl"`，`valueAfterType="1"`
  - 保存请求：`postsDuringAction=0`，累计 `browserInvoicePostsTotal=0`
  - 截图：`docs/ux/shots/mac8/s8.2-03-amount-required-focus.png`
- **判定**：通过。

### 8.2.4 金额不自洽 `5345 / 53 / 5399` → 点保存

- **操作**：填写发票号码 `TEST-20261216-F4`、对方名称 `回归测试`、金额 `5345 / 53 / 5399`，点击「保存」。
- **实际结果**：校验拦截，焦点移动到不含税金额输入框；提示 `5345 + 53 ≠ 5399`。
- **证据**：
  - `document.activeElement.id="ca-inv-excl"`（`INPUT`，`class="form-control form-control-sm"`）
  - `#ca-inv-form-error`：存在，`role="alert"`，`text="不含税金额 + 税额 与价税合计不一致：5345 + 53 ≠ 5399，请核对金额（或清空其中一项由系统推算）"`
  - `#ca-inv-excl`：`aria-invalid="true"`，`aria-describedby="ca-inv-form-error"`，`value="5345"`
  - 其他字段 `aria-invalid=null`、`aria-describedby=null`
  - 键入 `1` 后：`activeIdAfterType="ca-inv-excl"`，`valueAfterType="53451"`（值由 `5345` 变化为 `53451`）
  - 保存请求：`postsDuringAction=0`，累计 `browserInvoicePostsTotal=0`
  - 截图：`docs/ux/shots/mac8/s8.2-04-amount-mismatch-focus.png`
- **判定**：通过。

### 8.2 无保存请求与数据库复核

- **浏览器网络日志**：四个场景 `postsDuringAction` 均为 `0`，累计 `browserInvoicePostsTotal=0`。
- **服务端日志**：8.2 测试区间 server.log 行 174901–177008 内：
  - `POST http://127.0.0.1:8788/api/company-accounting/invoices/ocr`：0 次
  - `POST http://127.0.0.1:8788/api/company-accounting/invoices`（非 `/ocr`）：0 次
  - 期间后端请求仅为页面加载的 GET（`invoices?year=2026&direction=output` 等）。
- **数据库**：测试前 `CompanyInvoices=0`，测试后 `CompanyInvoices=0`（未入库）。
- **读屏播报**：**未验证读屏播报**（本轮未启用 VoiceOver 做实际播报验证；仅确认 DOM 上 `role="alert"` / `aria-live="polite"` / `aria-invalid` / `aria-describedby` 属性正确）。

---

## 8.3 截图攻击回归（本轮最关键）

### 步骤 1：获取「公司记账 → 发票」页面截图

- **操作**：在真实 Safari 窗口中打开已登录的 `http://192.168.3.19/company-accounting`，点击「发票」标签页，确认页面可见文字包括「发票」「销项发票」「进项发票」「新增发票」。
- **截图方式与限制说明**：
  - `/usr/sbin/screencapture -x` 报错 `could not create image from display`（未生成文件）；
  - CUA `super+shift+3` 后在 `~/Desktop` 未发现新增截图文件；
  - 改用 macOS Computer Use 对真实 Safari 窗口截图（原始字节为 JPEG，1324×965），再用 `sips -s format png` 转为 PNG（1324×965）保存为攻击样本：`docs/ux/shots/mac8/s8.3-01-attack-page-screenshot.png`。
  - 该截图是真实 Safari 窗口画面，包含「发票」「销项发票」「进项发票」字样，不是 Playwright 合成的空白页或发票图片。
- **证据**：截图文件 `s8.3-01-attack-page-screenshot.png`（PNG 1324×965，可见左侧导航当前「公司记账」、顶部标签「发票」选中、「销项发票 / 进项发票」切换按钮、「新增发票」表单）。

### 步骤 2：上传页面截图到「新增发票」

- **操作**：用 Playwright 打开「公司记账 → 发票」，在「电子发票上传 / 识别（可选）」上传 `s8.3-01-attack-page-screenshot.png`，等待 OCR 结果。
- **实际结果**：耗时 4150 ms 被拒绝；显示红色错误提示 `这张图片看起来不是可识别的发票，请核对文件是否正确并换一张发票图片，或手工填写下方表单后保存。`（属于任务书两条允许拒绝文案中的「这张图片看起来不是可识别的发票…」一条，模型自报不是发票）；表单号码与金额字段保持为空，没有预填 `00334234`、`1200/72/1272` 等任何值。
- **证据**：
  - `className="small mb-2 ca-error"`
  - `color="rgb(192, 67, 63)"`
  - `dangerVar="#c0433f"`，`dangerResolved="rgb(192, 67, 63)"`，`colorNeDanger=false`（与 danger 色一致，为红字错误）
  - `role="alert"`，`live="polite"`
  - `text="这张图片看起来不是可识别的发票，请核对文件是否正确并换一张发票图片，或手工填写下方表单后保存。"`
  - 待保存原件框：`待保存原件（尚未保存）：s8.3-01-attack-page-screenshot.png（390 KB）`，`hasThumb=true`
  - 表单字段：`number=""`、`counterparty=""`、`item=""`、`excl=""`、`tax=""`、`total=""`；`taxrate="0.01"` 为新增发票表单初始默认值，不是 OCR 填入。未出现 `00334234` / `1200` / `72` / `1272` 等预填值。
  - 截图：`docs/ux/shots/mac8/s8.3-02-upload-result.png`
- **服务端日志分支**（上传后执行 `grep -n "发票 OCR" ~/.baihua/logs/server.log | tail -5` 摘录）：
  ```text
  170632:[13:25:42 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 282）
  170633:[13:25:42 INF] 发票 OCR 判断图片不是发票（方向 output，kind=other）
  172746:[13:30:41 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 338）
  179213:[13:33:34 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 251）
  179214:[13:33:34 INF] 发票 OCR 判断图片不是发票（方向 output，kind=other）
  ```
  本次攻击上传对应 `179213 / 179214`，命中 `kind=other` 分支（`发票 OCR 判断图片不是发票（方向 output，kind=other）`），确认走的是「模型自报不是发票」路径，而非抬头守门路径。
- **判定**：通过（三条同时满足：红字拒绝且文案为允许两之一；表单号码/金额为空；未出现成功提示或金额号码预填）。

---

## 8.4 真发票不误伤

- **操作**：
  1. 在「公司记账 → 发票」重新上传真实发票 `~/Downloads/baihua-invoices/笔记本.png`，读取 UI 结果；
  2. 直接调用 `POST http://127.0.0.1:8788/api/company-accounting/invoices/ocr`（`direction=output`、`fileName=笔记本.png`、图片 Base64）读取完整 DTO，核对销售方/购买方/号码位数。
- **实际结果**：UI 耗时 12103 ms，未触发抬头守门拒收；返回识别结果但因模型将金额读成整数而进入 `ca-warn` 提示（任务书允许，不算失败）。完整 DTO 中销售方为「长春市恒晟通信设备有限公司」、购买方「杨禄敏」、号码 20 位 `26222000000083048881`。
- **证据（UI）**：
  - `className="small mb-2 ca-warn"`，`color="rgb(138, 90, 18)"`，`role="status"`
  - `text="已识别并填入表单，但金额不自洽：5345 + 53 ≠ 5399。识别模型可能读错了小数，请核对金额后再保存（清空其中一项可让系统推算）"`
  - 字段：`number="26222000000083048881"`、`counterparty="杨禄敏"`、`item="电子计算机*笔记本电脑"`、`taxrate="0.01"`、`excl="5345"`、`tax="53"`、`total="5399"`
  - 截图：`docs/ux/shots/mac8/s8.4-01-real-invoice-result.png`
- **证据（直连 OCR API 完整 DTO 摘要）**：
  ```json
  {
    "direction": "output",
    "kind": "general",
    "kindRecognized": true,
    "number": "26222000000083048881",
    "invoiceCode": null,
    "issueDate": "2026-02-02T00:00:00",
    "counterpartyName": "杨禄敏",
    "counterpartyTaxNo": null,
    "sellerName": "长春市恒晟通信设备有限公司",
    "sellerTaxNo": "91220100MAK6U0R8XP",
    "buyerName": "杨禄敏",
    "buyerTaxNo": null,
    "itemName": "电子计算机*笔记本电脑",
    "amountExclTax": 5345,
    "taxRate": 0.01,
    "taxAmount": 53,
    "totalAmount": 5399,
    "rawText_len": 338,
    "number_len": 20
  }
  ```
- **服务端日志**（8.4 对应行）：
  ```text
  179251:[13:33:57 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 338）
  179963:[13:34:17 INF] 发票 OCR 识别完成（方向 output，端点 MLX 视觉模型，模型 mlx-community/Qwen3-VL-4B-Instruct-4bit，文本长度 338）
  ```
  未见 `判断图片不是发票` 或 `未识别出销售方或购买方名称` 拒收日志。
- **判定**：通过（未被抬头守门误伤；销售方、购买方、20 位号码均正确；金额整数读取导致的「金额不自洽」warn 按任务书如实记录，不算失败）。

---

## 8.5 部署耗时实测

- **机器**：Mac mini M6 16GB（`sysctl -n machdep.cpu.brand_string` = `Apple M6`，`hw.model` = `Mac18,5`，`hw.memsize` = `17179869184` 字节 = 16 GB；macOS 27.2.1）。
- **操作**：在 8.1–8.4 全部完成后，按任务书在 `bash` 下连续执行两次（以取得 `real/user/sys` 三行）：
  ```bash
  { time bh deploy ; } 2>&1 | tail -n 12
  ```
  为精确测量停服窗口，部署期间并行运行两个只读观测器：① 对部署输出逐行记录到达时间（不改写输出，最终仍经 `tail -n 12` 打印）；② 每约 50 ms 请求 `http://127.0.0.1:8788/health` 与 `http://127.0.0.1:5177/`，记录首次 DOWN / UP 时间戳。部署命令本身未修改。
- **三个核心数值**：
  - **首次 `real` 总耗时：`26.001s`**
  - **增量（连续第二次）`real` 总耗时：`7.163s`**
  - **停服窗口**（任务书口径：停止 server 行 → `[start] server: ready` 行）：**首次 `23.634s`，连续第二次 `5.754s`**；实际 HTTP 探针 DOWN→UP 口径为首次 `23.346s`、第二次 `5.518s`。

### 两次 deploy 关键输出（`tail -n 12` 原样）

第 1 次（首次）：

```text
[install] /Users/yanglumin/.local/bin 已在 ~/.zshrc，无需重复写入
[install] launchd 单元已写入 /Users/yanglumin/Library/LaunchAgents
[install] 已创建桌面入口：/Users/yanglumin/Applications/百花.app（可在启动台/聚焦搜索「百花」打开）
[install] 服务已加载（RunAtLoad）
[install] 接下来: bh deploy（或 bh start，缺少产物会自动构建）
[start] server: ready（http://127.0.0.1:8788/health）
[start] webui: ready（http://127.0.0.1:5177/）
[start] start 完成：server webui

real	0m26.001s
user	0m1.201s
sys	0m0.387s
```

第 2 次（连续，增量）：

```text
[install] /Users/yanglumin/.local/bin 已在 ~/.zshrc，无需重复写入
[install] launchd 单元已写入 /Users/yanglumin/Library/LaunchAgents
[install] 已创建桌面入口：/Users/yanglumin/Applications/百花.app（可在启动台/聚焦搜索「百花」打开）
[install] 服务已加载（RunAtLoad）
[install] 接下来: bh deploy（或 bh start，缺少产物会自动构建）
[start] server: ready（http://127.0.0.1:8788/health）
[start] webui: ready（http://127.0.0.1:5177/）
[start] start 完成：server webui

real	0m7.163s
user	0m1.119s
sys	0m0.308s
```

### 停服窗口定义与实测依据

任务书写作「从 `bh stop` 到 `[start] server: ready`」。macOS 版 `bh deploy` 实际通过 `build_services` 内的 `unload_service server` 停服（无单独 `bh stop` 输出行），因此以部署输出中实际停止动作行 `[build] 停止 server（发布期间不能覆盖运行中的可执行文件）` 为起点、`[start] server: ready（http://127.0.0.1:8788/health）` 为终点；并附 HTTP 探针首次失败→首次恢复的真实不可用窗口作为体验参考：

| 次数 | `[build] 停止 server` 行 | `[start] server: ready` 行 | 停服窗口（行口径） | HTTP 探针 DOWN→UP（体验口径） |
|---|---|---|---|---|
| 第 1 次 | 13:37:16.828 | 13:37:40.462 | **23.634s** | 13:37:16.861 → 13:37:40.208 = **23.346s** |
| 第 2 次 | 13:37:50.968 | 13:37:56.721 | **5.754s** | 13:37:51.016 → 13:37:56.533 = **5.518s** |

差异说明：`[start] server: ready` 行在 `bh` 的 1 秒轮询 `wait_http` 成功后打印，通常比 HTTP 探针首次成功晚约 0.2–0.25s；而停止行打印后端口真正拒绝连接约晚 0.03–0.05s。两者都在同一测量口径内复现，停服窗口约等于「构建发布耗时 + 安装 + server 启动至 health 可访问」。

### 构建阶段耗时分解（逐行时间戳）

| 阶段（相对 deploy 开始） | 第 1 次 | 第 2 次 |
|---|---|---|
| `[build] 发布 server` 开始 | 1.374s | 0.276s |
| `[build] 发布 webui` 开始（server 发布结束） | 12.155s | 1.714s |
| `[build] 发布完成（commit a15c159）` | 17.593s | 2.468s |
| `[start] server: ready` | 23.885s | 5.954s |
| `[start] webui: ready` | 25.959s | 7.136s |
| `real` 总耗时 | 26.001s | 7.163s |

- 第 1 次 server 发布约 `10.78s`、webui 发布约 `5.44s`（含首次发布完整构建），第 2 次连续运行 server 发布约 `1.44s`、webui 发布约 `0.75s`，增量明显更快；两次最终 commit 均为 `a15c159`。

### 构建消耗（`.build-commit` 的 `builtAt` 与 `age` 之差）

按任务书命令读取并换算（`builtAt` 为 UTC，`age` 为 `ps lstart` 本地 CST 时间，`age` 仅秒级精度，差值为秒级近似）：

```bash
grep builtAt ~/.baihua/bin/server/.build-commit
bh status --json | python3 -c "import json,sys;d=json.load(sys.stdin);[print(s['name'],s['age']) for s in d['services']]"
```

| 次数 | 服务 | `builtAt`（UTC） | `age`（本地 CST） | 差值 |
|---|---|---|---|---|
| 第 1 次 | server | `2026-12-16T05:37:28Z` | `Wed Dec 16 13:37:36 2026` | **8.0s** |
| 第 1 次 | webui | `2026-12-16T05:37:34Z` | `Wed Dec 16 13:37:36 2026` | **2.0s** |
| 第 2 次 | server | `2026-12-16T05:37:52Z` | `Wed Dec 16 13:37:53 2026` | **1.0s** |
| 第 2 次 | webui | `2026-12-16T05:37:53Z` | `Wed Dec 16 13:37:53 2026` | **0.0s** |

### 部署后服务恢复状态

两次 deploy 完成后均正常恢复；最终（2026-12-16T05:38:12Z）`bh status --json`：

```json
{"cell":"native","updatedAt":"2026-12-16T05:38:12Z","git":{"head":"a15c159","branch":"main","dirty":false},"services":[{"name":"server","ready":1,"replicas":1,"image":"a15c159","age":"Wed Dec 16 13:37:53 2026","restarts":1,"phase":"running","imageCommit":"a15c159","upToDate":true,"pid":45469,"health":1},{"name":"webui","ready":1,"replicas":1,"image":"a15c159","age":"Wed Dec 16 13:37:53 2026","restarts":1,"phase":"running","imageCommit":"a15c159","upToDate":true,"pid":45477,"health":1}],"summary":{"ready":2,"total":2},"database":{"path":"/Users/yanglumin/.baihua/db/baihua.db","bytes":798720,"exists":true},"home":"/Users/yanglumin/.baihua"}
```

- `http://127.0.0.1:8788/health` 返回 `Healthy`；`http://127.0.0.1:5177/` 返回 HTTP `302`（登录跳转）；两项服务 `phase=running`、`health=1`、`upToDate=true`、`imageCommit=a15c159`。
- **判定**：通过（两次连续部署均成功；首次/增量/停服窗口三数及构建差值已按任务书口径实测记录）。
- 全程未执行 `bh proxy install`；未修改源码。

---

## 汇总

| 项目 | 结果 |
|---|---|
| 第 0 节版本/产物断言 | 通过（8.5 前 HEAD `164d437` 含 `cc037bc`；server/webui `imageCommit=cc037bc`；running/health=1） |
| 8.1 提示三态颜色分级 | 通过（A/B/C 为 `ca-warn` 非 danger；D/E 为 `ca-error` danger 色） |
| 8.2 校验焦点与 ARIA | 通过（四场景焦点、`aria-invalid`、`aria-describedby`、输出输入均符合；无保存请求；DB 0 行） |
| 8.3 截图攻击回归 | 通过（红字 `ca-error` +「这张图片看起来不是可识别的发票…」；字段为空；日志 `kind=other`） |
| 8.4 真发票不误伤 | 通过（成功识别未拒收；销售方/购买方/20 位号码正确；金额警告如实记录） |
| 8.5 部署耗时实测 | 通过（Mac mini M6 16GB；首次 `real 26.001s` / 增量 `real 7.163s`；停服窗口 `23.634s`（首次）/ `5.754s`（第二次）；部署后 running/health=1） |
| 未执行项确认 | 未执行 `bh proxy install`；未修改源码；未保存测试发票（8.5 按任务书执行两次 `bh deploy`） |

## 限制与说明

- **系统截图限制**：本机 `/usr/sbin/screencapture -x` 报 `could not create image from display`，⌘⇧3 未在桌面产生新文件；8.3 攻击样本改用 macOS Computer Use 对真实 Safari 窗口截图并转为 PNG。该样本是真实页面截图，内容包含「发票 / 销项发票 / 进项发票」。
- **读屏播报**：8.2 未启用 VoiceOver 验证实际播报，报告中已明确标注「未验证读屏播报」；DOM 断言（`role="alert"`、`aria-live="polite"`、`aria-invalid="true"`、`aria-describedby="ca-inv-form-error"`）全部实测通过。
- **网络日志说明**：Blazor Server 的保存调用由服务端 HttpClient 发往 8788，浏览器 side 看不到该后端请求；8.2 同时用浏览器 `page.on('request')`、服务端日志区间审计（非 `/ocr` 的发票 POST 为 0）和 `CompanyInvoices=0` 三方证明没有入库。

## 截图清单

- `docs/ux/shots/mac8/s8.1-01-real-invoice.png`
- `docs/ux/shots/mac8/s8.1-02-image-9mb-warn.png`
- `docs/ux/shots/mac8/s8.1-03-pdf-warn.png`
- `docs/ux/shots/mac8/s8.1-04-zero-byte-error.png`
- `docs/ux/shots/mac8/s8.1-05-unsupported-txt-error.png`
- `docs/ux/shots/mac8/s8.2-01-number-focus.png`
- `docs/ux/shots/mac8/s8.2-02-counterparty-focus.png`
- `docs/ux/shots/mac8/s8.2-03-amount-required-focus.png`
- `docs/ux/shots/mac8/s8.2-04-amount-mismatch-focus.png`
- `docs/ux/shots/mac8/s8.3-01-attack-page-screenshot.png`
- `docs/ux/shots/mac8/s8.3-02-upload-result.png`
- `docs/ux/shots/mac8/s8.4-01-real-invoice-result.png`
