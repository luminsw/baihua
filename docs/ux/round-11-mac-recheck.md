# 第 11 轮：第 10 轮问题的 macOS 复验记录

- 日期：2026-12-16
- 代码：`c6d25a7`（被测修复 `20d2ef4`）
- 机器：Mac mini（Mac18,5 / Apple M6 / 16GB），macOS 27.2.1
- 对应：`docs/ux/round-10-deploy-interrupt.md`（第 10 轮报告）、`docs/ux/round-10-fixes.md`（修复记录）
- 性质：只复验第 10 轮问题，只记录不修代码；不新增场景

## 1. 结论速览

| 第 10 轮发现 | 第 11 轮复验结果 |
|---|---|
| 发现 1：停服弹窗英文、两句矛盾 | **已修**。停服期间弹窗全中文，任意时刻只显示一条状态，「正在重新连接百花…」与「N 秒后重试…」不再并存 |
| 发现 2：部署后登录态丢失 | **已修**。两次 `bh deploy` 后自动刷新均直接 200 回到 `/company-accounting`，无 302、未跳 `/login`、无需重新授权 |
| 发现 3/4：OCR 进度与半填表单丢失 | **未修（已知范围，不算回归）**。刷新后字段/OCR/待保存原件仍清空；页面前置提示新增了弹窗里的「服务可能正在更新；页面重新加载后，未保存的填写内容会丢失。」，但 OCR 区域本身没有「已中断」说明，刷新后也没有草稿恢复提示 |
| 附加核对：OCR 中部署、刷新后是否直接回发票页 | **否**。刷新后保持登录、回到公司记账页，但落点是默认「流水」tab，需要再点「发票」（刷新 URL 不带 tab 参数） |

## 2. 版本与前置状态

```
$ git rev-parse --short HEAD
c6d25a7
$ bh status --json   # git
branch=main  head=c6d25a7  dirty=false
$ bh status --json   # 测试开始前
imageCommit=20d2ef4  upToDate=false   # HEAD 只多一个 docs commit
```

第一次 `bh deploy` 之后，两次场景结束时的 `bh status` 均为：
`server`/`webui` running、`health=1`、`imageCommit=c6d25a7`、`upToDate=true`。
本轮 `git pull --ff-only` 前已是最新，无新提交。

## 3. 第一步：重新授权一次（预期行为）

Data Protection key 从 `webui/data/dp-keys` 挪到 `data/dp-keys`，旧 cookie 失效属预期。本轮用**全新浏览器上下文**（未带旧 cookie）走一次 CLI token 授权，并把授权后的 cookie 保存复用给两个场景：

| 时间 | 请求 | 结果 |
|---|---|---|
| 14:22:45 | `GET /company-accounting` | 302 → `/login?returnUrl=%2Fcompany-accounting` → 200 授权访问页（`s11.0-01`） |
| 14:22:47 | `GET /?cli-token=<redacted>`（`POST /api/auth/cli-token` 取的 5 分钟一次性令牌，值不落日志/报告） | 302 → `/` → 200 首页（`s11.0-02`） |
| 14:22:48 | `GET /company-accounting` | 200 公司记账页，流水 tab 已加载（`s11.0-03`） |

授权后浏览器保存了一个 `webui_auth` cookie；后续两次场景入口、两次部署后的自动刷新都复用它，**没有再出现授权页**。

### 数据目录旁证（两次部署后均相同）

```
~/.baihua/bin/data/
  auth-tokens.json                                  160 B   14:22
  dp-keys/key-<uuid>.xml                            998 B   14:16
~/.baihua/bin/webui/data/
  No such file or directory
```

- `dp-keys` 的 key 文件 mtime 仍是 14:16（首次修复后的部署生成），两次 `bh deploy` 都没换 key ring。
- `auth-tokens.json` 在 14:22 授权后从 78 B 变为 160 B，之后两次部署未再变化；说明状态确实落在发布目录之外，`mv live → .old → rm -rf .old` 碰不到它。
- `~/.baihua/bin/webui/data` 不存在（旧位置已被 swap 清掉，未重建）。

## 4. 场景 2：发票表单手工填一半，撞上 `bh deploy`

填写字段（只填不点保存）：`#ca-inv-number`=`HALF-20261216-01`、`#ca-inv-counterparty`=`手工半填测试公司`、`#ca-inv-item`=`咨询服务`、`#ca-inv-excl`=`1234.56`、`#ca-inv-note`=`部署中断测试：这半张表单填写内容是否保留`（基线见 `s11.2-01-form-half-filled.png`）。

### 时间线（2026-12-16）

| 时间 | 事件 |
|---|---|
| 14:23:06.650 | `GET /company-accounting` **200**（复用授权 cookie，无 `/login`） |
| 14:23:06–11 | 填 5 个字段并 Tab 提交 ✓ |
| 14:23:11.678 | spawn `bh deploy`（因 HEAD 20d2ef4→c6d25a7，本次为全量重发布：publish server 14:23:12.466 → webui 14:23:20.944，总耗时 22.142s） |
| 14:23:26.690 | 停 server；26.735 停 webui；26.811「服务已停止」 |
| 14:23:26.748 | 页面 WebSocket 关闭；26.774 首次 100ms 采样已见弹窗打开（`components-reconnect-show components-reconnect-retrying`，倒计时 5 秒） |
| 14:23:28–31 | 连续截图：倒计时 4 秒（`s11.2-03`）、1 秒（`s11.2-04`）、5 秒（`s11.2-02`） |
| 14:23:31.570 | server ready；33.818 webui ready；33.820 deploy 退出（**停服窗口 7.128s**） |
| 14:23:37.028 | 自动重连触发整页刷新：`GET /company-accounting` → **200**；37.043 `framenavigated` 仍为 `/company-accounting`，全程无 `/login` 请求（弹窗可见约 **10.3s**） |
| 14:23:37+ | 落点公司记账页（`s11.2-05`），默认「流水」tab |
| 14:23:47 | 手动点「发票」tab：空表单（`s11.2-06`） |

### 重点 1：弹窗是否全中文

- 100ms 轮询共 **343** 个样本，`englishCount=0`、`dualCount=0`。
- 轮询可见文本去重（数字归一化后）只有一种：
  `百花暂时没有响应，<N> 秒后重试… | 服务可能正在更新；页面重新加载后，未保存的填写内容会丢失。`
- 102 帧截图（350ms 一帧）里弹窗画面全为上述中文；帧 DOM 快照里弹窗 5 段文案及「重试」/「恢复」按钮均为中文，未见 `Rejoining` / `failed` / `seconds` 等英文残留。
- 第 10 轮「英文句子」与「秒数后重试」并存的画面**不再出现**。

### 重点 2：「正在重新连接」与「N 秒后重试」是否同时出现

- **不再同时出现**。
- 场景 2 的 100ms 轮询中首次采到弹窗时已是 retrying 状态（「正在重新连接百花…」的首尝试态只存在了极短时间，没被 100ms 轮询捕到）。
- 场景 1 用页面内 `MutationObserver` 完整记录了弹窗的 35 条属性/文本变更：
  - 首条：`open=true, class=components-reconnect-show`，仅 first-attempt 可见（`firstVis=true, repVis=false`），页面时钟 10029.60 ms；
  - 9 ms 后（10038.60 ms）：`class=components-reconnect-show components-reconnect-retrying`，此时 `firstVis=false, repVis=true` —— 即使 `show` 类没有清掉，`first-attempt` 的计算样式 `display` 也是 `none`，CSS 互斥兜底生效；
  - 35 条记录中 `bothVis=true` 出现 **0** 次；两个场景的 100ms 轮询（343 + 275 个样本）`dualCount` 均为 **0**。
- 唯一可见的「正在重新连接百花…」状态只持续约 9 ms（低于截图帧间隔，没有截到），之后全程是「百花暂时没有响应，N 秒后重试…」那一句。

### 重点 3：自动刷新后是否需要重新授权

**不需要。**
- 刷新请求 `GET /company-accounting` 直接 **200**，不是 302；Playwright 未记录到任何 `/login` 文档请求；`webui.log` 14:23:36/37 也是 `GET /company-accounting - 200`（日志里 14:23:37 那条来自 `192.168.3.19` 的 `/login` 是局域网其他设备，不是本次测试浏览器）。
- 新 webui 进程日志无「Data Protection key 找不到 / 反伪造令牌无法解密」类错误。
- 另：场景 1 的入口（14:24:52.891 `GET /company-accounting`）用同一份 cookie 在新上下文里也是 200，说明 cookie 在部署后不仅当次刷新可用，新开页面也有效。

### 重点 4：半填内容还在不在（已知未修）

- 刷新落点：公司记账页、默认「流水」tab（页头账号与登录态正常，流水数据正常显示）。
- 点回「发票」后：9 个字段为空、税率回到默认 `0.01`、没有附件/缩略图；刷新前填的 5 个字段**全部丢失**。
- 页面提示情况：
  - 刷新**前**：弹窗文案里有明确说明「服务可能正在更新；页面重新加载后，未保存的填写内容会丢失。」
  - 刷新**后**：没有任何草稿恢复入口或「上次填写已丢失」的提示，直接是干净的空表单。

## 5. 场景 1：上传真发票、OCR 进行中撞上 `bh deploy`

测试图：`~/Downloads/baihua-invoices/笔记本.png`（397.8 KB）。

### 时间线（2026-12-16）

| 时间 | 事件 |
|---|---|
| 14:24:52.891 | `GET /company-accounting` **200**（复用同一 cookie，第二次部署后仍免授权） |
| 14:24:55.355 | 选择文件上传 `笔记本.png` |
| 14:24:55.623 | 进入 OCR 忙碌：`正在上传并解析发票图片…`、`已等待 0 秒`；待保存原件 `笔记本.png（397.8 KB）` + 缩略图出现 |
| 14:24:58.642 | 进入模型阶段：`正在调用本机视觉模型识别文字（通常 10–30 秒）…`、`已等待 3 秒`（部署前 `已等待 4 秒`，`s11.1-01`） |
| 14:24:59.922 | spawn `bh deploy`（增量：publish server 14:25:00.309 / webui 14:25:01.862，总耗时 10.008s） |
| 14:25:02.819 | 停 server；02.876 停 webui；02.958「服务已停止」；02.894 WebSocket 关闭；`/_blazor/negotiate` 连续 `ERR_CONNECTION_REFUSED` ×10（02.903–02.911） |
| 14:25:02.90 | 弹窗首尝试态「正在重新连接百花…」单独可见约 9ms，随即切 retrying 互斥只留重试句（见第 4 节 MutationObserver 记录） |
| 14:25:07.681 | server ready；09.927 webui ready；09.930 deploy 退出（**停服窗口 7.108s**） |
| 14:25:02.8–13.0 | OCR 区保持忙碌，文案冻在「正在调用本机视觉模型识别文字（通常 10–30 秒）…」「已等待 7 秒」（`s11.1-02`、`s11.1-03`） |
| 14:25:13.165 | 自动重连触发整页刷新：`GET /company-accounting` → **200**；13.172 `framenavigated` 仍为 `/company-accounting`，无 `/login`（弹窗可见约 **10.3s**） |
| 14:25:13+ | 落点公司记账页，默认「流水」tab（`s11.1-04`） |
| 14:25:24.965 | 手动点「发票」tab：空表单、无 OCR 进度、无待保存原件（`s11.1-05`） |

### 重点 1：OCR 停滞时页面有没有说明

- **OCR 区域自身没有任何中断说明**：停服后 `#ca-inv-ocr-busy` 一直保留，文案与倒计时冻结在「正在调用本机视觉模型识别文字（通常 10–30 秒）…」「已等待 7 秒」约 10 秒，直到整页刷新；`#ca-inv-ocr-message` 始终为空，没有「已中断 / 失败 / 请重试」字样。
- 停服瞬间后端实际已失败：`server.log` 在 14:25:02 记录 `[ERR] 识别发票失败`、`POST /api/company-accounting/invoices/ocr - 499 ... 7446ms`；`webui.log` 同时记录 shutting down + 连接中止。
- 页面上唯一相关提示仍是重连弹窗的通用说明：「服务可能正在更新；页面重新加载后，未保存的填写内容会丢失。」——它告诉了用户「会丢未保存内容」，但没有点明 OCR 已经中止；背景里冻住的「已等待 7 秒」在弹窗期间仍像在跑。

### 重点 2：刷新后是否直接回到发票页

**否。**
- 刷新后 URL 仍是 `/company-accounting`（不带 `?tab=`），页面保持登录、直接 200 加载，但默认停在「流水」tab。
- 手动点「发票」后是空表单：`ocrBusy=false`、无 OCR 文案、无待保存原件/缩略图、无字段；没有任何「上次 OCR 被服务更新中断」或「草稿已丢失」的说明。

## 6. 已知未修项（不算回归）与提示改善

| 项 | 第 10 轮 | 第 11 轮 |
|---|---|---|
| 半填表单刷新后 | 字段丢失，无提示 | 仍丢；弹窗新增了「页面重新加载后，未保存的填写内容会丢失」的事前提示；刷新后无恢复/丢失提示 |
| OCR 进度与待保存原件刷新后 | 丢失 | 仍丢；停服时 OCR 区域无中断说明（仍显示「已等待 7 秒」）；仍只剩弹窗通用提示 |
| 刷新后落点 | `/company-accounting` 默认 tab（第 10 轮为 `/login`） | 登录问题已修；但落点仍是默认「流水」tab，**没有回到「发票」tab**（第 10 轮报告未单独列此项，本轮按场景 1 问题如实记录） |

## 7. 截图索引（`docs/ux/shots/mac11/`）

| 文件 | 内容 |
|---|---|
| `s11.0-01-login-before-reauth.png` | 新上下文访问 `/company-accounting` 被重定向到授权访问页 |
| `s11.0-02-after-reauth.png` | 经 CLI token 授权后落到首页 |
| `s11.0-03-company-after-reauth.png` | 授权后访问公司记账页 200（流水 tab） |
| `s11.2-01-form-half-filled.png` | 场景 2 基线：发票表单手工填 5 个字段（未保存） |
| `s11.2-02-modal-retrying-5s.png` | 场景 2 停服弹窗（重试倒计时 5 秒，中文；背景半填字段仍在） |
| `s11.2-03-modal-retrying-4s.png` | 场景 2 停服弹窗（倒计时 4 秒） |
| `s11.2-04-modal-retrying-1s.png` | 场景 2 停服弹窗（倒计时 1 秒） |
| `s11.2-05-after-reload-company-accounting.png` | 场景 2 自动刷新后：直接回到公司记账页（仍登录，默认流水 tab） |
| `s11.2-06-after-reload-invoice-empty.png` | 场景 2 刷新后点「发票」：空表单 |
| `s11.1-01-ocr-model-stage.png` | 场景 1 部署前：OCR 模型阶段「已等待 4 秒」+ 待保存原件 `笔记本.png（397.8 KB）` |
| `s11.1-02-modal-over-ocr-4s.png` | 场景 1 停服弹窗（4 秒），背景 OCR 冻在「已等待 7 秒」 |
| `s11.1-03-modal-countdown-ocr-frozen-5s.png` | 场景 1 弹窗随后一轮重试倒计时（5 秒），OCR 仍冻在「已等待 7 秒」 |
| `s11.1-04-after-reload-company-accounting.png` | 场景 1 自动刷新后：直接回到公司记账页（仍登录，默认流水 tab） |
| `s11.1-05-after-reload-invoice-empty.png` | 场景 1 刷新后点「发票」：空表单、无 OCR 进度、无待保存原件 |

## 8. 限制与未做

- 只记录不修代码：本轮未修改任何仓库源码，`git status` 只有 `docs/ux/` 下新增（本报告 + 截图）。
- 浏览器全程用 Playwright headless 截屏（350ms 连续帧 + 100ms 弹窗轮询 + 页面内 MutationObserver），未用系统屏幕录制；整页导航瞬间个别帧截图失败，已忽略，不影响所列证据帧。
- 「正在重新连接百花…」首尝试态仅约 9ms，低于 350ms 帧间隔，没有截到图，由场景 1 的 MutationObserver 记录证实其存在与随后被互斥隐藏。
- 测试过程未点「保存」，本轮结束核对 `CompanyInvoices` 为 **0 行**。
- 未执行 `bh proxy install`；未实测 Windows / Linux（两端不在本轮范围）。
- 报告与日志未记录任何登录 token / cli-token 值（截图不含地址栏）。
