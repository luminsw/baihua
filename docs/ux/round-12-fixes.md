# 第 12 轮修复记录（Windows 侧执行）

- 执行机：Windows `DESKTOP-M2BD5HT`，PowerShell 7.6.4，仓库 `C:\Users\lumin\src\baihua`
- 代码基线：`9ee4328`（本轮改动提交见文末；`1fda05c`/`fc876fa` 是 bot 的主题对比度检查与配色修复）
- 验证环境：真实服务实例（5177 / 8788）+ Playwright 驱动真实浏览器；`bh` 在本机实机运行；mac `192.168.3.19` 只做只读取证（未改任何东西）
- 说明：`round-12-task.md` 里四个批次由我在 Windows 侧完成；第 6 节是我在实施中发现的、任务书没写的问题，一并修了。

## 0. 结论速览

| 批次 | 内容 | 状态 | 关键数字 |
|---|---|---|---|
| 二 | tab 落点回写 URL | 通过 | 刷新后 `?tab=invoices` 仍在发票页，表单仍展开 |
| 一A | OCR 中断的前端提示 | 通过 | show 时 `role=alert`、进度节点 `display:none`；hide 时全部还原 |
| 一B | 发票表单 localStorage 草稿 | 通过 | 写入 / 恢复 / 丢弃三条路径全过，丢弃后 0 个残留 key |
| 三 | OCR 金额小数 prompt 约束 | 通过 | 真发票实测 `5345.54 + 53.46 = 5399.00`，角分保住 |
| 五 | Linux/Windows 暂存发布同构 | Windows 实机通过，Linux 仅语法检查 | `bh build` 12.2s、`bh build-restart` 15s、停服 9.6s |
| 四 | nginx 托管与账本残留核查 | 只报告，已查清 | nginx **不是** launchd 拉起的；账本 0 条残留 |
| 新增 P0 | 大图 OCR 失败被误报「AI 没响应」 | 已修并实测 | 2600px 原图从必失败 → 成功识别 |
| 新增 P1 | `aria-selected` 渲染成大写的 `"True"` | 已修 | 6 个 tab 全部输出小写 |

---

## 1. 批次二：tab 落点回写 URL

**问题**：切到「发票」后刷新，回落到默认「流水」tab。

**改动**：`services/Baihua.Web/Components/CompanyAccounting/CompanyAccountingPage.razor`

- 注入 `NavigationManager Nav`
- 新增唯一入口 `SetTab(string tab)`：设 `_tab` 后 `history.replaceState` 把 `?tab=<tab>` 写进地址栏
- `SelectTab` / `GoToAccounts` / `HandleAccountCreated` 全部改走 `SetTab`（`ViewLedgerMonth` 原本就调 `SelectTab`）

用 `replaceState` 而不是 `NavigateTo`：后者会重新匹配路由、回传参数、多渲染一次并重复拉 books。

**实测**（Playwright，5177）

| 检查 | 结果 |
|---|---|
| 点击「发票」后 URL | `/company-accounting?tab=invoices` |
| `replaceState` 引发的页面导航 | 0 次（`urlAfterClick` 之外无 framenavigated） |
| 刷新后 URL | 仍是 `?tab=invoices` |
| 刷新后选中的 tab | `发票`（`aria-selected="true"`） |
| 刷新后发票表单是否展开 | 是 |

## 2. 批次一A：OCR 中断的前端提示

**问题**：识别中途服务断开，弹窗只讲重连，背景里的「正在识别…已等待 7 秒」冻住，用户不知道这次识别已经废了。

**改动**：`services/Baihua.Web/Components/Layout/ReconnectModal.razor.js`

- 新增 `markOcrInterrupted()` / `clearOcrInterrupted()`
- `handleReconnectStateChanged` 的 `show` 分支：插入 `#ca-inv-ocr-interrupted`（`class="ca-error"`、`role="alert"`），文案「连接已断开，本次识别已中止；服务恢复后请重新选择文件再识别。」，同时把 `#ca-inv-ocr-busy` / `#ca-inv-ocr-elapsed` 设为 `display:none`
- `hide` 分支：移除提示并把两个节点的 `display` 还原

**为什么不删节点**：那两个 span 是 Blazor 渲染的，直接 remove 会让下一次 diff 找不到目标报错。只改 `display`。

**实测**（注入 `components-reconnect-state-changed` 事件，不是真停服）

| 场景 | 结果 |
|---|---|
| show | 提示存在、`role=alert`、busy 与 elapsed 均 `display:none` |
| hide | 提示消失、busy `display` 还原为 `""` |
| 页面上没有 busy 节点时 dispatch show | 不抛错 |

## 3. 批次一B：发票表单 localStorage 草稿

**问题**：填了一半的表单，刷新或服务重启后全丢（第 10 轮已记录，一直没修）。

**改动**：`CompanyInvoicesTab.razor` + `SharedResources.resx`

- 组件加 `[Parameter] public Guid BookId`，父组件传 `BookId="_activeBookId"`；草稿 key 按账本隔离：`bh:ca-inv-draft:{BookId:N}`
- 13 个输入框加 `@bind:after="QueueDraftSave"`（防抖 300ms 后写库）
- 进入页面读一次草稿，有内容就显示提示条 `#ca-inv-draft-notice`（`alert alert-warning`、`role="status"`，含「恢复」「丢弃」两个按钮）
- **不自动回填**：草稿可能和用户现在想填的东西冲突，交给用户点
- `ResetForm()` 末尾清草稿，避免保存成功后草稿又冒出来
- resx 新增 3 条：`CompanyAccounting_DraftFound` / `_DraftRestore` / `_DraftDiscard`

**实测**

| 步骤 | 结果 |
|---|---|
| 填号码/供应商/总额 | key `bh:ca-inv-draft:cbc776f05a4949fd9c04aa181425f191` 出现，payload 里 Number/Counterparty/Total=123.45 |
| 刷新 | 提示条出现，文案「检测到未保存的草稿（保存于 2026-12-16 18:09）」，表单为空（未自动回填） |
| 点「恢复」 | 号码/供应商/总额全部还原，提示条消失 |
| 点「丢弃」 | localStorage 该 key 数为 0，提示条消失；再刷新不再出现 |

## 4. 批次三：OCR 金额小数 prompt 约束

**问题**：模型把 `5345.54` 读成 `5345`，三项金额对不上，用户保存时才被后端 ±0.01 校验拦住。

**改动**：`services/Baihua.Modules.Family/Services/CompanyAccounting/CompanyInvoiceOcrService.cs` 的 `InvoicePrompt`

- 三个金额字段改成「逐位抄录、保留发票上的小数位、不要四舍五入 / 省略角分 / 自行换算」
- 加总则：「金额三字段必须与发票印刷字符逐位一致……含 0 的角分位也要写出来」
- **没有放宽容差**：`TryGetAmountMismatch` 仍是 `> 0.01m`。放宽等于把识别错误合法化。

**实测**（真发票 + 真模型，这是唯一有意义的验法）

- 素材：mac 上 `~/Downloads/baihua-invoices/笔记本.png`（2600×1733，由 `笔记本.pdf` 转来），复制到本机
- 模型：本机 OVMS `qwen3-vl-4b`（:8000）
- 路径：5177 页面 → 公司记账 → 发票 → 上传 → 读表单

| 字段 | 识别结果 |
|---|---|
| 发票号码 | `26222000000083048881` |
| 开票日期 | `2026-02-02` |
| 销售方 | `杨禄敏（个人）` |
| 项目 | `电子计算机*笔记本电脑` |
| 不含税金额 | `5345.54` ← 角分保住（此前是 `5345`） |
| 税额 | `53.46` |
| 价税合计 | `5399.00` |

自洽校验：`5345.54 + 53.46 = 5399.00`，精确相等；`53.46 / 5345.54 = 1.0000%`，与税率 0.01 一致。

耗时：1600px 图 84.6s，2600px 原图（走前端缩放）79.5s。**这个速度比 mac 上的 10–30s 慢很多**，见 6.4。

截图：`docs/ux/shots/mac12-win/s12w.4-01-ocr-big-image-ok.png`

## 5. 批次五：Linux / Windows 暂存发布同构

### 5.1 改了什么

对齐 mac 侧 `publish_service` → `swap_in` → `build_services` 的顺序：**先全部发布到暂存区，再停服，再切换**。

`tools/bh/linux/native/bh.sh`

- 新增 `STAGE_DIR="$BIN_DIR/.next"`；`publish_service` 输出改到 `$STAGE_DIR/<svc>`（开头 `rm -rf` 清残留）
- 新增 `swap_in()`：`mv live → .old-<svc>`、`mv stage → live`、删 `.old`；第二步失败回滚
- `build_services` 重写为「全部 publish → 停服 → swap → 删 `.next`」
- 原文里「Linux 不允许写入运行中的可执行文件（ETXTBSY）」的注释是**误判**：`ETXTBSY` 只影响直接覆盖，`rename` 不受限——已改正

`tools/bh/win/native/bh.ps1`

- `Invoke-Build` 重写：`$stageDir = Join-Path $OutDir '.next'`，每个服务先 `Remove-Item` 清残留再 publish
- **appsettings 保护跟着搬到暂存区**：原来靠 `$cfgPath = Join-Path $svcOut 'appsettings.json'` 判断「运行目录的配置与模板是否不同」；`$svcOut` 一旦变成暂存目录，`$cfgBefore` 永远是 `$null`，保护会静默失效。现在把 live 的 `appsettings.json` 写进 stage，模板另存 `appsettings.json.new`
- 切换：`Stop-One` → `Wait-PortClosed` → `Move-Item` → 失败回滚 → `Repair-LowIntegrityLabel`
- 提示文案改成「编译期间服务照常运行……」

### 5.2 Windows 实机实测

| 项 | 结果 |
|---|---|
| `bh build`（server+webui） | 墙钟 12.2s，publish 阶段服务全程可用 |
| `bh build` 后服务状态 | 停（符合语义：编译完不自动拉起，要 `bh build-restart`） |
| 产物是否切换成功 | 是，`server/`、`webui/` 的 exe 时间戳变成新构建时间，`.next` 已删除 |
| `bh build-restart` | 墙钟 15s |
| 停服窗口（100ms 级采样） | 5177：最后成功 18:12:35.830 → 首个恢复 18:12:45.396（**9.6s**）；8788：仅 1 个失败采样（**<1s**） |
| 失败后回滚 | 未实测（任务书第 5 节列为本轮不做） |

> 采样方法说明：第一次用 `Start-Job` 收集内存对象，`Receive-Job` 拿到 0 条（job 侧输出没回来），改用「job 每 200ms 追加一行到临时 CSV」才有数据。第一轮 `bh build` 的停服窗口因此没采到，只记录了「停完确实没自动拉起」。

### 5.3 Linux 侧

只做了 `bash -n tools/bh/linux/native/bh.sh`（退出码 0）。**没有实机跑过**——手上没有 Linux 环境；云电脑可用但我没切过去，因为 `bh build` 会停掉那台上的服务，属于不该顺手做的写操作。

## 6. 批次四：nginx 托管与账本残留（只报告）

### 6.1 nginx：问题成立，而且比「不受托管」更严重

| 检查 | 实际结果 |
|---|---|
| `brew services list` | `nginx  error  1  yanglumin  ~/Library/LaunchAgents/sh.brew.nginx.plist` |
| `launchctl list` | `-  1  sh.brew.nginx`（无 pid，上次退出码 1） |
| `launchctl print gui/501/sh.brew.nginx` | `state = not running`、`active count = 0`，程序是 `nginx -g daemon off` |
| 实际占着 :80 的进程 | `ps` → master pid **13585**，**PPID = 1**，启动时间 **2026-12-13 19:49**，命令是 `nginx: master process nginx`（**没有** `-g daemon off`） |
| `nginx -t` | 通过（配置本身没问题） |

结论：**:80 上的 nginx 是三天前手工以 daemon 方式起的游离进程**，被 launchd 收养成 PPID=1；launchd 自己那份服务因为端口被占，启动失败退出 1。

后果：**下次重启后 :80 会先没有**，然后 launchd 试着起（这时端口空了，多半能起）；但它起来读的是同一份配置，行为与现在不同源。也就是说「局域网入口能不能用」取决于一次没被验证过的重启。

建议（未改动，等确认）：先 `launchctl bootout gui/501/sh.brew.nginx` 再 `nginx -s quit`（或 kill 13585），然后 `brew services start nginx`，确认 launchd 里的 pid 非空、`curl -I http://127.0.0.1/` 通，再重启一次 Mac 复验。

### 6.2 账本残留：问题不成立

```
sqlite3 ~/.baihua/db/baihua.db "select count(*) from CompanyTransactions where Note like '%UX评审%';"  → 0
select Id,Name from CompanyBooks;  → 374831EE-...|我的公司
```

没有第 5 轮留下 0.01 元记录，只有一本「我的公司」。清点到此为止，没有删除任何数据。

## 7. 实施中新发现的问题

### 7.1 P0 大图 OCR 必失败，且被报成「本机 AI 没有响应」（已修）

**现象**：上传 2600×1733 的发票，等 9.1s 后红字「发票自动识别服务暂时不可用（本机 AI 没有响应，与图片内容无关）」。

**真实原因**（server.log）：

```
OVMS 返回 400: ... [GPU] Exceeded max size of memory object allocation:
requested 1224440064 bytes ...
```

图片太大，视觉编码要 1.2GB 显存，被 Intel GPU 插件拒绝。跟「AI 没响应」毫无关系。

**影响**：手机拍的发票普遍 3000×4000，**必然触发**。用户看到「服务不可用」会反复重试、或以为本机 AI 挂了。

**修法**（两步，都必要）：

1. 前端送识别前把长边压到 1600
   - 新增 `wwwroot/js/image-resize.js`：`createImageBitmap` → canvas → PNG base64
   - `App.razor` 引入；`OnOcrFileSelectedAsync` 里只替换**送 OCR 的那份**，`_pendingAttachment` 仍是原图（原件要原样保存）
2. `Program.cs` 的 `MaximumReceiveMessageSize` 从 `102400`（100KB）提到 8MB
   - 这条更隐蔽：Blazor Server 的 **JS 互操作返回值也走 SignalR**，压缩后 1600px PNG 的 base64 有 1~3MB，100KB 上限直接把这次调用打回去，异常又被我的 `catch` 吞了，表现跟没改一样

**实测**：同一张 2600×1733 原图，修复前 2 次都失败（9.1s 报错），修复后成功（79.5s，金额 `5345.54` 正确）。

### 7.2 P1 `aria-selected` 渲染成大写的 `"True"`（已修）

6 个 tab 写的是 `aria-selected="@(_tab == "ledger")"`，Blazor 把 bool 输出成 `"True"`/`"False"`。ARIA 规范要求小写，读屏软件和自动化选择器 `[aria-selected="true"]` 都匹配不到。

已批量改为 `@(_tab == "ledger" ? "true" : "false")`。

### 7.3 P1 Windows 切换产物时 exe 句柄未释放，`bh build` 中途报错退出（已修）

实机跑 `bh build-restart webui` 时：

```
Move-Item: The process cannot access the file because it is being used by another process.
```

`Stop-One` 已经 `Wait-ProcessExit` + `Wait-PortClosed`，但 exe 映像句柄还被持有几百毫秒——端口关了不等于文件可 rename（这是 Windows 与 mac/Linux 的关键差别，Linux 上 rename 运行中的文件本来就没问题）。

后果比报错本身严重：**服务被停了、产物没切换、`.next` 残留**，用户页面直接打不开。

修法：切换那一步加重试（20 次 × 300ms），仍失败才抛错。重试后同一命令一次通过。

### 7.4 P2 Windows 没有 `.build-commit`，`bh status` 报的是仓库 HEAD（已修）

mac/linux 的 `publish_service` 都写 `$out_dir/.build-commit`（commit / branch / builtAt），Windows 不写；`Show-StatusJson` 的 `imageCommit` 直接用 `$gitHead`。

这正是第 4 轮 mac 上踩过的坑：把「代码仓库最新」当成「运行的是最新」，于是验的是旧产物。Windows 侧现在补上：构建时写 marker，`status --json` 读 marker，`upToDate` 改为 `image == gitHead`。

实测：修复前 `image: "unknown"` / `upToDate: false`；构建后 `image: "9ee4328"` / `upToDate: true`。

### 7.5 P2 进度文案说「通常 10–30 秒」，实测 63–85 秒（已改文案）

Windows OVMS `qwen3-vl-4b` 上，真发票识别要 63–85s。第 60 秒时用户多半已经认为卡死了。

文案改为「通常 10–30 秒；大图首次识别可能到 1 分钟以上，下方有实时耗时」，保留原有的「已等待 N 秒」实时计数。

## 8. 未验证 / 遗留

> 逐条拆分（平台 / 谁做 / 步骤 / 验收）见 [`round-12-remaining.md`](round-12-remaining.md)。

- **Linux `bh build` 未实机验证**（只有 `bash -n`）。云电脑可用，但 `bh build` 会停那台上的服务，没顺手做。
- **swap 失败回滚未实测**（任务书第 5 节列为本轮不做）。
- **mac 侧增量没做**：`fc876fa` 的配色改动在 mac 上仍无复测数据（Windows 侧 `9ee4328` 之前已复验 11 项全过，那是另一件事）。
- **mac nginx** 按 6.1 的建议需要一次真人操作 + 一次重启才能确认，我没动。
- `docs/ux/tools/` 下的两个对比度审计脚本仍是 Windows 侧工具，mac 上跑需要 Playwright。

## 9. 复现方式

```powershell
# 1) 起一个临时实例（不要用 --urls，会被 appsettings.json 的 Kestrel 配置覆盖）
cd services\Baihua.Web
$env:Kestrel__Endpoints__Http__Url = "http://127.0.0.1:5188"
dotnet run --no-launch-profile

# 2) 批次一/二回归
node .tmp-verify\verify.cjs http://127.0.0.1:5188

# 3) 批次三（需要真发票 + 本机视觉模型在 8000）
node .tmp-verify\verify-ocr.cjs http://127.0.0.1:5177 .tmp-verify\invoice-nb.png

# 4) 发布窗口
bh build-restart        # 同时采样 /health 看停服长度
bh status --json        # imageCommit 应等于 .build-commit 里的 commit
```

`.tmp-verify/` 是一次性的验证脚本，没有进版本库。

## 10. 改动文件清单

| 文件 | 批次 |
|---|---|
| `services/Baihua.Web/Components/CompanyAccounting/CompanyAccountingPage.razor` | 二、7.2 |
| `services/Baihua.Web/Components/CompanyAccounting/CompanyInvoicesTab.razor` | 一B、7.1 |
| `services/Baihua.Web/Components/Layout/ReconnectModal.razor.js` | 一A |
| `services/Baihua.Web/Components/App.razor` | 7.1 |
| `services/Baihua.Web/wwwroot/js/image-resize.js` | 7.1（新增） |
| `services/Baihua.Web/Program.cs` | 7.1（SignalR 上限） |
| `services/Baihua.Web/Localization/SharedResources.resx` | 一B、7.5 |
| `services/Baihua.Modules.Family/Services/CompanyAccounting/CompanyInvoiceOcrService.cs` | 三 |
| `tools/bh/linux/native/bh.sh` | 五 |
| `tools/bh/win/native/bh.ps1` | 五、7.3、7.4 |
| `docs/ux/shots/mac12-win/s12w.4-01-ocr-big-image-ok.png` | 三（证据截图） |
