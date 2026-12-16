# 百花验收任务 · 第 8 轮（macOS：识别提示分级 + 校验焦点 + 截图攻击回归）

> 本轮验 `4e90d97` / `cc037bc` 四条改动。重点是**颜色语义**和**焦点落点**，都要取计算样式或用 DOM 属性作证，不接受「看起来变了」。
> 第 7 轮的 OCR 秒数、停服说明页已经在上一轮通过，本轮不复测。

## 0. 前置断言（不通过就停）

```bash
export PATH="/opt/homebrew/bin:$HOME/.local/bin:$PATH"
cd "$HOME/Developer/baihua"
git pull --ff-only               # 先拉到本轮任务书本身
git rev-parse --short HEAD
bh status --json
```

原样贴出 `bh status --json`，确认：

1. `git.head` == `git rev-parse --short HEAD`，且**包含**提交 `cc037bc`：

   ```bash
   git merge-base --is-ancestor cc037bc HEAD && echo "head 含本轮修复"
   ```

2. `server` / `webui` 的 `imageCommit` **也都包含** `cc037bc`（产物里必须有本轮修复）：

   ```bash
   for c in $(bh status --json | python3 -c "import json,sys;d=json.load(sys.stdin);print(' '.join(s['imageCommit'] for s in d['services']))"); do
     git merge-base --is-ancestor cc037bc "$c" && echo "$c ok" || echo "$c 缺少本轮修复"
   done
   ```

   > `upToDate=false` **允许**：本轮任务书之后只有文档提交，产物落后于 head 是正常的。
   > 但 `imageCommit` 里缺 `cc037bc` 不允许 —— 那说明跑的还是旧代码，验了也白验。

3. 两项 `phase=running`、`health=1`。

不满足 → `bh deploy` 对齐后再开始；仍不满足 → 停。

**不要运行 `bh proxy install`**（本轮不需要，代理配置已生效）。

## 1. 本轮改了什么

| 提交 | 改动 |
|---|---|
| `4e90d97` | ① **抬头守门**：识别结果里销售方、购买方、对方名称三者全空时判为不可识别并拒收（防 4bit 模型把界面截图编成发票）；② **提示三态**：成功=灰、原件已保留但不自动识别=警告色、失败=红；③ 超时/服务不可用文案去掉「这不是可识别的发票」的误导；④ 保存校验失败把焦点移到出错字段，加 `role="alert"` / `aria-invalid` / `aria-describedby` |
| `cc037bc` | 文案去掉「视觉模型」等技术词；补两个回归测试（编造票拒收 / 真票放行） |

## 2. 8.1 识别提示分级（颜色必须分开）

三条用例，每条都读一次下面这组属性，原样贴进报告：

```js
const el = document.querySelector('#ca-inv-ocr-message');
const cs = getComputedStyle(el);
const danger = getComputedStyle(document.documentElement).getPropertyValue('--bh-danger').trim();
({
  className: el.className,
  color: cs.color,
  dangerVar: danger,
  role: el.getAttribute('role'),
  live: el.getAttribute('aria-live'),
  text: el.textContent
})
```

**用例 A：真实发票**（`~/Downloads/baihua-invoices/笔记本.png`）

- 期望 `className` 含 `text-muted`，`color` **不等于** danger 色；
- 若模型把 `5345.54` 读成 `5345`，会变成「金额不自洽」的警告态（见用例 B 的判据）—— 这也算通过，如实记录是哪一种。

**用例 B：9 MB 图片**（>8 MB 识别上限、≤20 MB 原件上限）

- 期望 `className` 含 **`ca-warn`**，`color` **不等于** danger 色；
- 文案含「已作为发票原件保留」与「手工填写」；
- 「待保存原件」框里**确实有**这个文件（元件保留，不是被丢弃）。

**用例 C：PDF**

- 期望 `className` 含 **`ca-warn`**，`color` 不等于 danger 色；
- 文案含「已作为发票原件保留」，且**不再**出现「暂不支持」这类否定表述。

**对照：必须仍然是红色的两条**

- 0 字节文件 → `className` 含 `ca-error`；
- `.txt` 等不支持格式 → `className` 含 `ca-error`。

> 判定核心：**「已保留原件、可手工填写」不能显示成红字错误**。四条里有一条颜色判错就算不通过。

## 3. 8.2 校验失败后的焦点与 ARIA

四个场景，每个都记录 `document.activeElement` 的 id、`#ca-inv-form-error` 的 role、以及出错字段的 `aria-invalid` / `aria-describedby`：

| # | 操作 | 期望焦点 | 期望 `aria-invalid` |
|---|---|---|---|
| 8.2.1 | 清空发票号码 → 点保存 | `ca-inv-number` | `ca-inv-number` = `true` |
| 8.2.2 | 清空对方名称 → 点保存 | `ca-inv-counterparty` | `ca-inv-counterparty` = `true` |
| 8.2.3 | 三项金额全空 → 点保存 | `ca-inv-excl` | `ca-inv-excl` = `true` |
| 8.2.4 | 填 `5345 / 53 / 5399` → 点保存 | `ca-inv-excl` | `ca-inv-excl` = `true` |

共同要求：

- `#ca-inv-form-error` 存在且 `role="alert"`；
- 出错字段的 `aria-describedby` 指向 `ca-inv-form-error`；
- 每次操作都**不能**产生向 `POST /api/company-accounting/invoices` 的请求（用网络日志证）；
- 焦点移动后要能继续用键盘输入（在聚焦的字段里直接敲字，值应变化）。

建议用 VoiceOver（⌘F5）开一次，确认提交时错误会被播报 —— 能测就测，测不了就写明「未验证读屏播报」。

## 4. 8.3 截图攻击回归（本轮最关键）

1. 打开「公司记账 → 发票」，**用系统截图**截下这个页面（整屏或主体区域即可，文件要含「发票」「销项发票」「进项发票」这些字样）；
2. 在「新增发票」里上传这张截图。

**通过条件（三条同时满足）**：

- 被拒：显示红字提示，且是下面两条之一：
  - 「这张图片看起来不是可识别的发票…」（模型自报不是发票）
  - 「没有识别到销售方或购买方名称…」（本届新加的抬头守门）
- **同时贴出是哪一条**，因为两条路径的意义不同；
- 表单里的号码、金额字段**保持为空**（没有被填进 `00334234`、`1200/72/1272` 之类的值）。

**不通过的表现**：出现灰色成功提示「已识别并填入表单」，或任何金额/号码被预填。

如果被拒了，再看一眼服务端日志里那一行的判定原因（`~/.baihua/logs/server.log`，搜 `发票 OCR`）：

```bash
grep -n "发票 OCR" ~/.baihua/logs/server.log | tail -5
```

贴出最近几行，确认走的是哪条分支（`kind=other` / `未识别出票种与任何发票字段` / `未识别出销售方或购买方名称`）。

## 5. 8.4 真发票不误伤

用 `笔记本.png` 再跑一次，确认：

- 返回成功（不是被抬头守门拒掉）；
- 销售方为「长春市恒晟通信设备有限公司」、购买方为「杨禄敏」、号码 20 位；
- 若金额被读成整数导致「金额不自洽」，如实记录，不算失败。

## 6. 8.5 部署耗时实测（放在所有验收之后做）

**这一节会重启服务，正在进行的页面操作会被打断，所以必须等 8.1–8.4 全部做完再执行。**

```bash
cd "$HOME/Developer/baihua"
{ time bh deploy ; } 2>&1 | tail -n 12
```

要记录三样东西：

1. **`real` 总耗时**（`time` 输出的最后一行）；
2. **停服窗口**——从 `bh stop` 到 `[start] server: ready` 之间的时长。这决定用户部署时会在「百花 · 本地服务未启动」那张说明页上停留多久，是有体验含义的数字，不是内部指标；
3. **构建消耗**——产物 `.build-commit` 的 `builtAt` 与服务 `age` 之差：

   ```bash
   grep builtAt ~/.baihua/bin/server/.build-commit
   bh status --json | python3 -c "import json,sys;d=json.load(sys.stdin);[print(s['name'],s['age']) for s in d['services']]"
   ```

**连续跑两次**，两次都记：第一次是改动后的完整构建，第二次是增量构建（通常明显更快）。只跑一次得到的数字没有代表性。

报告里给出「首次 / 增量 / 停服窗口」三个数，并注明机器是 Mac mini M6 16GB。

## 7. 允许与禁止

**允许**：`bh status / logs / start / stop / restart / deploy / dashboard`；浏览器、截图、curl。

**禁止**：`bh update`、`bh restore`、`bh uninstall --purge`、`bh proxy install`；修改仓库代码；提交除 `docs/ux/` 报告与截图以外的内容；保存任何测试发票（测完表单直接丢弃，不要点保存入库）。

## 8. 交付

- 报告：`docs/ux/round-8-mac-issues.md`
- 截图：`docs/ux/shots/mac8/`，命名 `s8.x-0N-<内容>.png`
- 报告开头贴第 0 节版本自证；每条按「操作 → 实际结果 → 证据（DOM/属性/日志）→ 判定」四段写
- 颜色类判定必须附 `className` 与 `color` 原始值，不要只写「是橙色」
- 提交推送：

```bash
git add docs/ux/round-8-mac-issues.md docs/ux/shots/mac8
git commit -m "docs(ux): 第 8 轮 mac 验收（提示分级 + 校验焦点 + 截图攻击回归）"
git push
```
