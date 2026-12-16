# 第 12 轮剩余事项 · macOS 侧执行报告

- 执行时间：2026-12-16 19:15–19:31（GMT+8）
- 机器：`yanglumindeMac-Mini.local`（即 192.168.3.19，本机）
- 代码版本：`git pull --ff-only` 后 HEAD = `1942d70`（≥ 要求的 `7849641`），工作区初始干净
- 服务：`bh status` 显示 server(8788)/webui(5177) 均 running、health OK；MLX-VLM(:8011) 存活
- 模型端点（实测日志）：`POST 127.0.0.1:8011/v1/chat/completions`，模型 `mlx-community/Qwen3-VL-4B-Instruct-4bit`（mac 用 MLX-VLM，与 Windows 的 OVMS qwen3-vl-4b 是两套权重）
- 验证脚本已归档：`docs/ux/tools/ocr-verify.cjs`（OCR 上传复验）、`docs/ux/tools/theme-check.cjs`（主题配色量测）；截图/JSON 在 `docs/ux/shots/mac12/`

## 结论一览

| 编号 | 事项 | 结果 | 要点 |
|---|---|---|---|
| M1 | nginx 交回 launchd | **未执行（真人项）** | 需停 nginx + `sudo reboot`，文档明确标真人，bot 不碰。待用户操作。 |
| M2 | 真发票 + MLX-VLM OCR | **部分通过** | 能识别、无显存错、耗时 13s；但**金额小数丢失**（`5345/53/5399` ≠ 期望 `5345.54/53.46/5399.00`），与 Windows 结论不一致。非发票图拒绝分支通过。 |
| M3 | 抬头守门非发票分支 | **未触发目标分支** | 涂掉购买方/销售方名称后，模型从红色印章脑补出 `sellerName=吉林省税务局`，守门三条件未满足，未出抬头缺失红字。表单未被半填（购买方空）。 |
| M4 | 对比度审计脚本迁 mac | **通过** | 15 页次 × 2 主题 = 30 组合，violations = 0，与 Windows 一致。 |
| M5 | Safari 配色终检 | **部分通过** | 登录卡暗色为深色卡（`#1d2633`），两主题正确；真 Safari 浅色登录页截图留证。`.shortcut-arrow`/`.section-link` 因家庭数据为空（空态页）未渲染，无法终检。 |

---

## M4 · 对比度审计（通过）

工具链：本机 `playwright@1.66.0`（npx 缓存），但缓存里只有 chromium-1187/1234，缺 1.66 需要的 1259。用符号链接把 1234 映射成 1259 指向其 headless shell，未改仓库脚本、未下载新浏览器：

```bash
ln -s ~/Library/Caches/ms-playwright/chromium-1234 /tmp/bh-pw-browsers/chromium-1259
ln -s ~/Library/Caches/ms-playwright/chromium_headless_shell-1234 /tmp/bh-pw-browsers/chromium_headless_shell-1259
PLAYWRIGHT_BROWSERS_PATH=/tmp/bh-pw-browsers NODE_PATH=<npx缓存>/node_modules \
  node docs/ux/tools/contrast-audit.cjs http://127.0.0.1:5177 /tmp/audit-mac.json
```

结果：30 个页次（home/family/browse/vaults/family-budget/company 各 tab/settings/log-settings/login/login-expired × light/dark）全部 `violations=0`，`themeAttr` 与注入主题一致。截图无需（脚本只出 JSON）。与 Windows 侧"15 页次 × 2 主题 violations 为 0"结论一致。✅

## M2 · 真发票 + MLX-VLM OCR（部分通过）

素材：`/Users/yanglumin/Downloads/baihua-invoices/笔记本.png`（2600×1733，发票印 不含税 5345.54 / 税 53.46 / 合计 5399.00）。经浏览器 `cli-token` 登录 → `/company-accounting?tab=invoices` → `#ca-inv-ocr-file` 上传原图。

| 检查 | 结果 |
|---|---|
| 原图能识别、无显存报错 | ✅ 通过。OCR 返回 200，日志无 `exceed/memory/400`。耗时 13.2s / 12.1s（两次），远快于 Windows 63–85s |
| 金额 `5345.54 / 53.46 / 5399.00`（不是 5345） | ❌ **失败**。两次均为 `5345 / 53 / 5399`，小数被吞；前端报"金额不自洽：5345 + 53 ≠ 5399"黄字 |
| 非发票图被拒绝、红字说"不是发票" | ✅ 通过。上传备忘录截图，4.1s 返回 role=`alert`、`.ca-error` 红字"这张图片看起来不是可识别的发票…"，表单字段未半填 |

**金额问题的根因定位（已排除前端/解析层）**：
1. 前端 `image-resize.js` 把长边压到 1600 后送模型；但直接 `POST /api/company-accounting/invoices/ocr` 传**未压缩 2600px 原图**，模型同样返回 `5345/53/5399` → 与前端压缩无关。
2. `CompanyInvoiceOcrService.ParseAmount` 用 `decimal.TryParse` 忠实保留小数 → 与解析层无关。
3. 服务端日志确认模型原始输出文本长度 338，即模型本身就吐出了整数：`amountExclTax: 5345` / `taxAmount: 53`。
4. 有意思的对照：把发票中部名称/印章区域涂白后（`m3-nohead` 素材），同一模型能正确读出 `5345.54/53.46/5399.00`。推测是发票密集文字/红色印章干扰了 4bit 小模型的注意力，导致小数位读丢。

**结论**：这是 mac 的 MLX-VLM 4bit 与 Windows OVMS 之间的**真实模型能力差异**，不是代码 bug。系统已有兜底（"金额不自洽"黄字提示用户核对），不会静默存错数据。若要根治属 D 类（如强制重读小数或换模型），超出本次 mac 验证范围。现场证据：`m2-invoice-result.{png,json}`、`m2-invoice-retry-result.{png,json}`、`m2b-notinvoice-result.{png,json}`。

## M3 · 抬头守门分支（未触发目标分支）

素材构造：从真发票把购买方/销售方名称行涂白（`no-head-invoice.png`，保留发票号码 `26222000000083048881`、开票日期、金额表格），上传。

- 结果：12.1s 识别成功，提示 role=`status`「已识别并填入表单」，**未出现抬头缺失红字**。
- 直接调 API 拿原始返回：模型把中央红色印章读成了 `sellerName: "吉林省税务局"`，`buyerName: null`，`counterpartyName: ""`（output 方向取购买方，为空）。
- 守门条件（源码 `CompanyInvoiceOcrService.cs:115-122`）：`kind=other` → 非发票文案；或 无任何实质字段 → 非发票文案；或 seller/buyer/counterparty **三者全空** → 抬头缺失文案。本例 `sellerName` 非空，三者非全空，故不触发。
- 严格版（连底部"开票人：刘艳薇"一并涂白）结果相同，仍从印章脑补出 seller。

**判定**：
- ✅ 表单未被半填：购买方（counterparty）为空，未臆造购买方抬头。
- ✅ 补抬头后能识别：原图（含名称）能正常识别（见 M2）。
- ❌ "红字提示抬头缺失"：未达成——守门分支没被触发，因为模型从印章补出了一个 seller 名称。

这正是文档担心的"小模型补全臆造数据"的变体：这次补出的"吉林省税务局"来自印章而非凭空，但同样绕过了守门。属于模型行为问题，POR 1；是否要给守门加"印章文字不算企业抬头"的识别属 D 类改动，未在本次范围。现场证据：`m3-nohead-result.{png,json}`、`m3-nohead-strict-result.{png,json}`。

## M5 · Safari 配色终检（部分通过）

- 真 Safari 27.2：`open -a Safari http://127.0.0.1:5177/login` + `screencapture` 截到浅色登录页（`m5-safari-login-real.png`），深青墙面 + 白卡，符合浅色设计（默认主题 `light`，见 `App.razor:12`）。osascript 控制 Safari 被 macOS 自动化权限拦截（错误 -10004），无法用脚本切到暗色主题。
- Chromium 量测（`theme-check.cjs`，同一套 CSS 变量/WebKit 无差异的令牌）：
  - login 浅色卡：`bg=rgb(255,255,255)`、字 `rgb(30,58,76)`；暗色卡：`bg=rgb(29,38,51)`（`--bh-login-card:#1d2633`）、字 `rgb(215,226,233)`。✅ 暗色是深色卡，不是白卡。
  - `.shortcut-arrow` / `.section-link`：`/family` 当前是空态页（"创建家庭成员"，无家庭成员数据），这两个类位于"每日卡片/排行榜预览"，未渲染，无法终检。其颜色走 `--bh-ink-500` / `--bh-brand-700` 主题变量，与 M4 审计通过的元素同源。
- 截图：`m5-login-{light,dark}.png`、`m5-family-{light,dark}.png`、`m5-safari-login-real.png`。

若需严格 Safari 暗色终检，需真人在 Safari 里手动切主题或授予辅助功能/自动化权限后重跑。

---

## 未执行项

- **M1**（真人）：nginx 交回 launchd + 重启机器。需真人确认无人在用 `http://192.168.3.19/` 后按 §4 M1 步骤操作（备份 baihua.conf → `launchctl bootout` → `nginx -s quit` → `brew services start nginx` → 重启 → 复查）。bot 未碰。
- **M6**（可选）：`bh deploy` 停服窗口采样，会停服务，本次未做（swap_in 语义未动，理论上不变）。
- **D2**（后端研发 bot）：OCR 显存不足错误分类 —— 属后端代码改动，非 mac 侧验证任务，未做。本次 mac 复验均未触发显存错误（前端压 1600 生效），未复现该分类问题。

## 复现口令

```bash
# 前提：server/webui/mlx-vlm 在跑；playwright 浏览器 revision 映射（见 M4）
export PLAYWRIGHT_BROWSERS_PATH=/tmp/bh-pw-browsers
export NODE_PATH=<npx 缓存>/node_modules
node docs/ux/tools/ocr-verify.cjs <图片> <前缀> 120      # M2/M3
node docs/ux/tools/theme-check.cjs                        # M5
node docs/ux/tools/contrast-audit.cjs http://127.0.0.1:5177 /tmp/audit-mac.json  # M4
```

---

## 补充：从 Windows 侧经 SSH 远程执行的 bh 验证（2026-12-16 20:00–20:07）

执行方：Windows 本机助手，`ssh yanglumin@192.168.3.19`（密钥免密，`BatchMode=yes`）。目标 HEAD 从 `9a754c4` 拉到 `563e09e`。

### L3 等价 · mac 版 `swap_in` 回滚（通过）

```bash
BH_SWAP_FAIL=server bh build server; echo "退出码=$?"
# 退出码=1
# [build] 停止 server（切换产物前需释放可执行文件）
# mv: rename .../.next/server to .../server: No such file or directory
# [build] server 切换产物失败，已回滚到上一版本
```

- [x] 退出码非 0，日志写明「已回滚到上一版本」
- [x] `~/.baihua/bin/server` 产物时间戳保持 `Dec 16 14:23:17`（`ls -lT` 前后一致）
- [x] `.next/` 只剩 `server.injected`，无残留 `server`
- [x] 注入后 `webui` 全程 302（不受影响）

**踩到的语义（重要，与 Windows 不同）**：mac 版 `bh build` 在**切换产物前会停对应服务**（要释放可执行文件句柄），回滚成功也**不会自动拉起**。所以注入测试跑完，8788 是停的（`curl` 返回 000），必须 `bh start server` 恢复。这不是回滚失败。

### L2 等价 · `bh status --json` 真读产物（通过，决定性证据）

```bash
# 仓库 HEAD = 563e09e，把产物标记改成假值
printf "commit=deadbee\n..." > ~/.baihua/bin/server/.build-commit
bh status --json | grep imageCommit
#   "imageCommit":"deadbee"   "upToDate":false
# 改回
#   "imageCommit":"563e09e"   "upToDate":true
```

改标记 → status 跟着变；改回 → 跟着回。证明它读 `.build-commit`，不退回仓库 HEAD。✅

### L1 等价 · 暂存发布与停服窗口（实测）

- `bh build server`（零改动增量）：publish 阶段 8788 持续 200，**只有切换+重启那一段会断**
- 采样（0.3s 一次，`curl /health`）实测：**非 200 共 10 次，时间跨度 4 秒**
- `bh build server` 墙钟 1s（增量，产物已在缓存里）、`bh start server` 墙钟 5s；换代码后的冷 publish 更久，但那段在暂存区进行、**不计入停服**
- 结论：mac 上「停服窗口 = swap 停服 + start 到 ready」≈ **4 秒**；publish 时长不影响可用性

### M1 · nginx 交回 launchd（重启前部分完成）

```bash
cp /opt/homebrew/etc/nginx/servers/baihua.conf ~/baihua.conf.bak   # 13 处 proxy_pass
launchctl bootout gui/$(id -u)/sh.brew.nginx 2>/dev/null || true
nginx -s quit                                                       # 80 已空
brew services start nginx
```

| 检查 | 结果 |
|---|---|
| `brew services list` | nginx **started** |
| `launchctl list \| grep sh.brew.nginx` | 第一列 **2128**（pid，不再是 `-`） |
| `grep -c proxy_pass baihua.conf` | 13（未被覆盖） |
| `curl -sI http://127.0.0.1/` | 302 + nginx/1.31.10 |
| `bh proxy install` 之后 | 配置仍 13 处，本机 302、`http://192.168.3.19/` 302，且会重启 server 让配置生效 |

**唯一没做的**：`sudo reboot` + 重启后复查（需要人工执行）。重启后要验三条：`launchctl list | grep sh.brew.nginx` 第一列是 pid、`curl -sI http://192.168.3.19/` 是 200/302、`bh status` 两个服务 ready。

### 附带：mac 产物已升到 `563e09e`

`bh build server` + `bh build webui` + 分别 `bh start`，`bh status --json` 显示两个服务 `imageCommit=563e09e / upToDate=true`。mac 上现在也带上了 D2（显存错误分类）与 W4（qr-tool.js 静默）。

### M1 重启后复查（2026-12-16 20:09，用户手动 `sudo reboot` 后）

| 检查 | 结果 |
|---|---|
| `uptime` | `up 5 mins` —— 确实是重启后新开的会话 |
| `launchctl list \| grep sh.brew.nginx` | `886  0  sh.brew.nginx`，第一列是 **pid 886**（与重启前的 2128 不同，说明是 launchd 重新拉起的） |
| `brew services list` | nginx **started** |
| `curl -sI http://127.0.0.1/` | 302 + nginx/1.31.10 |
| `curl -sI http://192.168.3.19/` | **302** —— 「重启后 :80 还在」这一步此前从未验证过，现在通过 |
| `bh status` | server `running pid=1130` + health OK；webui `running pid=896` + health OK；git `563e09e clean` |
| 端口 | 5177=302、8788=404（根路径无路由，`/health` 正常）、8011=404（同上） |

**M1 结论：收口。** nginx 已完全交给 launchd，重启后自动起来；`bh proxy install` 跑过也不会破坏托管。

---

## D4 · 金额不自洽时聚焦重读（通过，2026-12-16 20:41）

- 实现提交：`bd19822`（`fix(company): 发票金额不自洽时聚焦重读`）。首次三个金额完整且 `|价税合计 - 不含税金额 - 税额| <= 0.02` 时直接返回；仅在不自洽时用聚焦 prompt 对同图重读一次，第二次三个金额齐全且自洽才只覆盖三个金额字段，其余字段与首次原始输出保留。重读解析失败、仍不自洽或调用异常均保留首次结果。
- Windows 回归：`dotnet build services/BaiHua.slnx -c Release` 与测试项目 Release 构建成功；`dotnet test ... --no-build` **2337/2337 通过**（原基线 2332 + 新增 5 个用例），覆盖自洽只调一次、重读成功仅替换金额、重读仍不自洽/解析失败/调用异常保留首结果。
- mac 部署：SSH 拉取到 `bd19822` 后执行 `bh build server && bh start server`；`bh status --json` 显示 server `imageCommit=bd19822`、`upToDate=true`、health=1，证明运行的是本次新产物。
- 真机页面验收：`docs/ux/tools/ocr-verify.cjs` 上传 `/Users/yanglumin/Downloads/baihua-invoices/笔记本.png`（2600×1733），表单得到 **不含税金额 `5345.54`、税额 `53.46`、价税合计 `5399.00`**，号码、抬头、税率与项目字段正常，console errors 为空。
- 耗时与分支证据：页面总耗时 **7.1 秒**，OCR API 为 **6266.8ms**。20:41:07–20:41:13 日志只有一条 `POST 127.0.0.1:8011/v1/chat/completions`，说明本次首次识别已经自洽，新增的短路逻辑生效，未多调一次模型；聚焦重读的成功与失败分支由上述单测验证。此前两次失败识别为 13.2s / 12.1s，本次未发生预期的两次调用约 26s；单次耗时有模型波动，不据此宣称普遍提速。

**D4 结论：完成。** 真发票金额已达到验收值；自洽时不增加耗时，不自洽时最多一次尽力重读且失败不破坏首次结果。


