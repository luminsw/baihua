# 百花验收任务 · 第 7 轮（macOS：OCR 进度反馈 + 停服说明页）

> 本轮验两条刚改的东西，外加一条回归；最后用剩余时间找新问题。
> 每一条都要有可核对的证据（文本、状态码、时间序列、截图），不接受「看起来正常」。

## 0. 前置断言（不通过就停）

```bash
export PATH="/opt/homebrew/bin:$HOME/.local/bin:$PATH"
cd "$HOME/Developer/baihua"
git rev-parse --short HEAD      # 必须 ≥ c10f071
bh status --json
```

原样贴出 `bh status --json`，并确认：

1. `git.head` == `git rev-parse --short HEAD`，且 **≥ `c10f071`**；
2. `server` / `webui` 的 `imageCommit` 都等于 `git.head`，`upToDate` 都为 `true`；
3. 两项 `phase=running`、`health=1`。

不满足 → `bh deploy` 对齐后再开始；仍不满足 → 停，不要进入第 1 节。

**本轮的 nginx 配置已经装好**（`bh proxy install` 已执行、已验证生效），**不要重跑 `bh proxy install`**，除非第 3 节明确失败需要排查。

## 1. 本轮改了什么

| 提交 | 内容 |
|---|---|
| `0c4de82` | ① OCR 识别期间显示阶段文案 + 已用秒数（原来是静态「识别中，请稍候…」，实测要等 12–30 秒）；② nginx 在 WebUI 未启动时返回品牌化说明页，不再给裸 `502 Bad Gateway`；③ 配套的 `bh proxy install` 复制说明页、模板加 `error_page` |
| `c10f071` | mac 上 `bh proxy install` 改为 nginx **优先 reload**（原来优先 `brew services restart`，在 nginx 由手动启动的机器上会把新配置弄丢） |

## 2. 7.1 OCR 进度反馈（P1 的修复验收）

用 `~/Downloads/baihua-invoices/笔记本.png`。**关键在于采样，不要只截一张完成图。**

操作：公司记账 → 发票 → 新增发票 → 选择该文件，随后**每秒读一次**下面两个元素，至少采到第 8 秒：

- `#ca-inv-ocr-busy`（阶段文案）
- `#ca-inv-ocr-elapsed`（已用秒数，格式「已等待 N 秒」）

把采样结果整理成时间序列贴进报告，例如：

```text
t=0.4s  busy="正在上传并解析发票图片…"            elapsed="已等待 0 秒"
t=3.2s  busy="正在调用本机视觉模型识别文字（通常 10–30 秒）…" elapsed="已等待 3 秒"
t=6.4s  busy="…"                                  elapsed="已等待 6 秒"
t=9.6s  （识别完成）busy 消失、出现结果提示
```

**判定标准（四条全中才算通过）**：

1. 选图后 **1 秒内**出现阶段提示与计数（不能是空白等待）；
2. 前 3 秒显示「正在上传并解析发票图片…」，之后切换为「正在调用本机视觉模型识别文字（通常 10–30 秒）…」；
3. 秒数**确实在递增**（至少 3 个不同值，且单调）；
4. 识别完成后阶段提示与秒数**消失**，出现「已识别并填入表单…」或「金额不自洽…」的结果提示。

**不成立的表现**：秒数停在 0；一直显示同一个静态文案；完成后计时器还在跑。

顺带记录：从选图到结果出现总耗时（模型读数不稳定，`5345.54` 可能又读成 `5345`，两种都正常，如实记录）。

## 3. 7.2 停服说明页（P2 的修复验收）

```bash
bh stop
sleep 3
curl -s -o /tmp/o.html -w "status=%{http_code} type=%{content_type}\n" http://192.168.3.19/
grep -o "<title>[^<]*</title>" /tmp/o.html
grep -c "本地服务没有运行" /tmp/o.html
curl -s -o /dev/null -w "api=%{http_code}\n" http://192.168.3.19/api/company-accounting/invoices
```

**判定标准（四条全中才算通过）**：

1. 首页返回 **200** 且 `content_type` 为 `text/html`（不是 502）；
2. 标题是 `百花 · 本地服务未启动`，正文含「本地服务没有运行」与三条恢复方式（双击「百花」/ `bh start` / `bh dashboard`）；
3. `/api/company-accounting/invoices` **仍然是 502**（说明页只替换页面，不能污染接口返回——否则移动端会把 HTML 当 JSON 解析）；
4. 浏览器用**真实窗口**打开 `http://192.168.3.19/` 看一眼，截图存证（curl 只能证明字节，不能证明渲染正常）。

额外一条：停服状态下执行 `bh dashboard`，记录终端输出与浏览器最终落到的页面，并判断二者是否**口径一致**（终端说「WebUI 未就绪」，浏览器应当就是那张说明页，而不是矛盾信息）。

完成后恢复：

```bash
bh start
bh status --json      # 两项 running、health=1
curl -s -o /dev/null -w "恢复后 status=%{http_code}\n" http://192.168.3.19/   # 期望 302（跳登录）
```

## 4. 7.3 回归：发票金额自洽（防止本轮改动破坏上一轮成果）

手动新增发票：号码 `TEST-20261216-C`、对方 `回归测试`、不含税 `5345`、税额 `53`、价税合计 `5399`，点保存。

- **期望**：出现红字「不含税金额 + 税额 与价税合计不一致：5345 + 53 ≠ 5399…」，且列表里没有这张票。
- 测完无需删除（本来就没入库）；若意外入库了，请删除并在报告里写明「回归失败」。

## 5. 7.4 用剩余时间找新问题（限时 20 分钟）

只做一件事：**在全新视角下走一遍，记录 P1/P2，不深挖、不修**。给几个方向，任选，不要全做：

- 新账套的空状态：新建一个账套后，五个页签（流水/账户/分类/发票/税务）分别是什么样子，有没有「不知道该干什么」的空白页；
- 导入流水：CSV 模板是否容易拿到、字段说明是否和实际解析一致；
- 上传异常文件：非发票图片、超大文件、PDF，提示是否说人话；
- 键盘与焦点：能否 Tab 走完新增发票表单，报错后焦点是否落在出错的字段上。

发现的每条按「位置 + 现状 + 后果 + 建议 + 判定级别」写，**不要为此改代码**。

## 6. 允许与禁止

**允许**：`bh status / logs / start / stop / restart / deploy / build / dashboard`；浏览器、curl、截图。

**禁止**：`bh update`、`bh restore`、`bh uninstall --purge`、`bh proxy install`（本轮不需要）；修改仓库代码；提交除 `docs/ux/` 报告与截图以外的东西。

## 7. 交付

- 报告：`docs/ux/round-7-mac-issues.md`
- 截图：`docs/ux/shots/mac7/`，命名 `s7.x-0N-<内容>.png`
- 报告开头贴第 0 节版本自证；每条按「操作 → 实际结果 → 证据 → 判定」四段写
- 提交推送：

```bash
git add docs/ux/round-7-mac-issues.md docs/ux/shots/mac7
git commit -m "docs(ux): 第 7 轮 mac 验收（OCR 进度反馈 + 停服说明页）"
git push
```
