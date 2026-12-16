# 第 12 轮剩余事项（按平台分工）

`round-12-fixes.md` 记的是已完成的部分（提交 `7849641`）。这份文档只写**还没做的**，每一条都标明在哪个平台、谁来动手、怎么算通过。

## 0. 怎么用

- 每条包含：平台 / 谁做 / 为什么 / 前置 / 步骤 / 验收 / 失败时看什么。
- 「谁做」三种：**真人**（需要中断服务或物理交互，bot 不要自己上）、**任意 bot**（只读或可回滚）、**研发 bot**（要改代码）。
- 按编号单独执行即可，彼此没有先后依赖，除了 §6 两项必须先合并代码。

## 1. 一览表

| 编号 | 事情 | 平台 | 谁做 | 优先级 | 阻塞原因 |
|---|---|---|---|---|---|
| L1 | `bh build` / `bh deploy` 实机验证暂存发布 | Linux（云电脑） | 任意 bot | P0 | 只在 Windows 实机跑过，Linux 只过了 `bash -n` |
| L2 | `bh status --json` 是否真读产物标记 | Linux | 任意 bot | P1 | 同上 |
| L3 | `swap_in` 切换失败的回滚 | Linux | 研发 bot → 任意 bot | P1 | 代码里没有失败注入开关 |
| M1 | nginx 交回 launchd 托管 | macOS 192.168.3.19 | **真人** | P0 | 要停 nginx、要重启机器 |
| M2 | 真发票 + MLX-VLM 复验 OCR | macOS | 任意 bot | P0 | Windows 上验的是 OVMS 的 `qwen3-vl-4b`，mac 用的是另一套模型 |
| M3 | 抬头守门在真机走一次「非发票」分支 | macOS | 任意 bot | P1 | 两轮真机测试都走的是 `kind=other`，守门逻辑从未真正触发过 |
| M4 | 对比度审计脚本迁到 mac | macOS | 任意 bot | P2 | 脚本要 Playwright，mac 上没装 |
| M5 | Safari 下两处配色终检 | macOS | 任意 bot | P2 | Windows 只用 Chromium 验过 |
| W1 | `swap_in` 回滚（Windows 侧） | Windows | 研发 bot → 任意 bot | P1 | 同 L3 |
| W2 | SignalR 上限 100KB→8MB 的回归面 | Windows | 任意 bot | P0 | 这是全局配置，我只验了发票 OCR 一条路径 |
| W3 | 部署包里是否带上新的前端脚本 | Windows | 任意 bot | P2 | 未打包验证 |
| D1 | 给 `swap_in` 加失败注入开关 | 三平台脚本 | 研发 bot | P1 | L3 / W1 的前置 |
| D2 | OCR 显存不足的错误**分类** | 后端 | 研发 bot | P1 | 现在仍会把「图太大」说成「AI 没响应」 |

## 2. 通用前置（每个平台都先做）

```bash
git -C <仓库> pull            # 目标版本 7849641 或更新
git -C <仓库> rev-parse --short HEAD
```

后面所有验收都用这个 commit 对账。**任何一步之前都要先拉代码**——第 4 轮就是拿旧产物验出了三条假阴性。

## 3. Linux（云电脑）

### L1 · 实机验证 `bh build` 的暂存发布

**为什么**：`tools/bh/linux/native/bh.sh` 的 `publish_service → swap_in → build_services` 是按 mac 版重写的，只在 Windows 上实机跑过；Linux 侧目前只有一个 `bash -n` 通过。

**前置**：云电脑上已 `bh install`（`~/.baihua/bin/{server,webui}` 存在），systemd 用户实例可用。

**步骤**

```bash
cd <仓库>
bh status                       # 记下当前是否 running、pid 多少

# 终端 A：采样（每 0.2s 打一次两个端口的健康码）
while :; do
  printf '%s 8788 %s\n' "$(date +%H:%M:%S.%N | cut -c1-12)" \
    "$(curl -s -o /dev/null -w '%{http_code}' --max-time 2 http://127.0.0.1:8788/health)"
  printf '%s 5177 %s\n' "$(date +%H:%M:%S.%N | cut -c1-12)" \
    "$(curl -s -o /dev/null -w '%{http_code}' --max-time 2 http://127.0.0.1:5177/health)"
  sleep 0.2
done > /tmp/bh-probe.log &

# 终端 B：只看发布，不重启
time bh build all
```

> 若 5177 的 `/health` 返回 404，把那一行换成 `http://127.0.0.1:5177/`。

**验收**

- [ ] `bh build` 期间（`publish` 那十几秒）8788 一直返回 200——这是暂存发布的意义
- [ ] build 结束后服务是**停的**（`bh build` 不自动拉起，与 Windows 一致）
- [ ] `~/.baihua/bin/.next` 不存在（切换完已删）
- [ ] `~/.baihua/bin/server/.build-commit` 里 `commit=` 等于 `git rev-parse --short HEAD`
- [ ] `bh start` 后 `bh status --json` 里两个服务的 `imageCommit` 等于该 commit、`upToDate` 为 `true`
- [ ] `/tmp/bh-probe.log` 里能算出停服窗口（应为个位数秒，Windows 是 9.6s）

**失败时看什么**

- 直接看终端输出里的 `发布 server → ...`；服务日志用 `bh logs server 100`
- 出现 `Text file busy`：有进程没停干净，`bh stop` 后再 `bh status` 看端口归属
- 出现 `暂存产物缺失`：`publish_service` 没跑完就进了 `swap_in`

**再做一次 `bh deploy`**（`build all` + `install_cli` + `install_services` + `start` 的合成命令），确认一条命令走完能直接恢复服务，并记录墙钟时间。

### L2 · 确认 `bh status --json` 读的是产物不是仓库 HEAD

**为什么**：Windows 侧刚修过这个坑（`imageCommit` 原来直接打 `$gitHead`）。Linux 的 `show_status` 早就读 `.build-commit`，但没验证过它确实不会退回仓库 HEAD。

**步骤**

```bash
cp ~/.baihua/bin/server/.build-commit /tmp/bc.bak
printf 'commit=deadbee\nbranch=main\nbuiltAt=2026-01-01T00:00:00Z\n' > ~/.baihua/bin/server/.build-commit
bh status --json | grep -A2 '"name":"server"'      # 期望 imageCommit 是 deadbee、upToDate=false
cp /tmp/bc.bak ~/.baihua/bin/server/.build-commit
bh status --json | grep imageCommit                 # 恢复后应回到真实 commit、upToDate=true
```

**验收**：改标记 → status 跟着变；改回来 → status 跟着回。说明它真读产物。

**注意**：`bh status --json` 在 Linux 上要求该机 systemd 可用（`systemd_available`），否则会退回人类可读输出。

### L3 · 回滚路径（先让研发做 D1）

**前置**：D1 合并后。

```bash
BH_SWAP_FAIL=server bh build server       # 期望：非 0 退出，输出「切换产物失败，已回滚」
ls -l ~/.baihua/bin/server/bh-server*     # 期望：仍然是**旧**产物（时间戳没变）
BH_SWAP_FAIL= bh start                    # 期望：服务起得来
rm -rf ~/.baihua/bin/.next                # 注入会留下暂存区，手动清掉
```

**验收**

- [ ] `build` 退出码非 0，且日志里写明「已回滚到上一版本」
- [ ] `~/.baihua/bin/server` 存在，exe 时间戳是旧的那次
- [ ] `bh start` 后 8788 健康 200
- [ ] `.next` 清掉后，再跑一次正常 `bh build` 能成功

## 4. macOS（192.168.3.19）

SSH 进去时**必须显式带 PATH**（非交互 zsh 不读 `.zshrc`）：

```bash
ssh yanglumin@192.168.3.19 'export PATH="/opt/homebrew/bin:$HOME/.local/bin:$PATH"; <命令>'
```

### M1 · 把 nginx 交回 launchd（真人操作）

**为什么**：现在 :80 上的 nginx 是 2026-12-13 19:49 手工以 daemon 方式起的游离进程（master pid 13585，PPID=1），launchd 那份 `state = not running`、上次退出码 1。**下次重启后 :80 会先没有**，然后 launchd 试着起——这一步从没验证过。

**前置**：确认此刻没人在用 `http://192.168.3.19/`。

**步骤**

```bash
export PATH="/opt/homebrew/bin:$HOME/.local/bin:$PATH"

# 0. 先备份站点配置（第 7 轮踩过：重装/重启会把新配置弄丢）
cp /opt/homebrew/etc/nginx/servers/baihua.conf ~/baihua.conf.bak

# 1. 停掉游离进程：先卸 launchd 单元，再让 nginx 自己退出
launchctl bootout gui/$(id -u)/sh.brew.nginx 2>/dev/null
nginx -s quit                                  # 若没反应：kill $(lsof -nP -iTCP:80 -sTCP:LISTEN -t)
sleep 2; lsof -nP -iTCP:80 -sTCP:LISTEN        # 期望：空

# 2. 让 brew 托管（注意：不要用 restart）
brew services start nginx
sleep 2
brew services list | grep nginx                # 期望 started
launchctl list | grep sh.brew.nginx            # 期望第一列是 pid，不是 "-"
curl -sI http://127.0.0.1/ | head -1           # 期望 200/302

# 3. 确认配置还在（第 7 轮的坑就是这一步丢的）
grep -c proxy_pass /opt/homebrew/etc/nginx/servers/baihua.conf

# 4. 再跑一次项目自己的入口，确认它不会把托管弄坏
bh proxy install

# 5. 重启机器后再验一遍
sudo reboot    # 重启后重连，重复第 2 步的三条检查
```

**验收**

- [ ] 重启后 `launchctl list | grep sh.brew.nginx` 第一列是 pid（不是 `-`）
- [ ] `curl -sI http://192.168.3.19/` 返回 200/302
- [ ] `bh proxy install` 之后再重启一次，仍然成立（说明项目入口不会破坏托管）
- [ ] `bh status` 里 server/webui 仍 ready

**失败时看什么**：`tail -n 40 /opt/homebrew/var/log/nginx/error.log`；80 端口被别的进程占着的话先 `lsof -nP -iTCP:80` 查清楚是谁。

### M2 · 真发票 + MLX-VLM 复验 OCR

**为什么**：Windows 上验的是 OVMS 的 `qwen3-vl-4b`；mac 用的是 MLX-VLM（:8011）另一套权重。prompt 收紧和前端缩放两件事都只在一个模型上验过。

**前置**：`bh status` 里 `mlx-vlm` 正常；素材 `/Users/yanglumin/Downloads/baihua-invoices/笔记本.png`（2600×1733）。

**步骤**（浏览器打开 `http://192.168.3.19/company-accounting?tab=invoices`）

1. 上传 `笔记本.png` **原图**（不要先自己压缩）
2. 等提示变绿，读表单
3. 再传一张**明显不是发票**的图（比如随便一张桌面截图），看红字拒绝文案

**验收**

- [ ] 原图能识别（前端已把长边压到 1600，mac 上不应该再出现显存类报错）
- [ ] 不含税金额 `5345.54`、税额 `53.46`、价税合计 `5399.00`（不是 `5345`）
- [ ] 记下耗时；mac 应明显快于 Windows 的 63–85s
- [ ] 非发票图被拒绝，且红字说的是「不是发票」而不是「服务不可用」
- [ ] 若失败：`bh logs server 200 | grep -i 'exceed\|memory\|400'`，确认是不是显存

### M3 · 抬头守门走一次「非发票」分支

**为什么**：`NoInvoiceHeadMessage`（抬头守门）两轮真机测试都落在 `kind=other` 分支上，真正的「有号码但没抬头」判定从未触发。

**步骤**：用一张**有发票号码、但没有「购买方名称」抬头的截图**（可以自己裁掉发票顶部）上传。

**验收**

- [ ] 红字提示的是抬头缺失的那句话，而不是「看起来不是发票」
- [ ] 表单不被半填（或明确只填了可确认的字段）
- [ ] 把同一张图补上抬头再传，能正常识别

### M4 · 对比度审计脚本在 mac 上跑通

```bash
cd <仓库>
npm i -D playwright && npx playwright install chromium
node docs/ux/tools/contrast-audit.cjs http://127.0.0.1:5177 /tmp/audit-mac.json
```

**验收**：`/tmp/audit-mac.json` 里 violations 为 0（与 Windows 侧结论一致：15 个页次 × 2 主题）。脚本靠 `POST /api/auth/cli-token` 登录，需要 5177 在跑。

### M5 · Safari 下终检两处配色（低优先）

Safari 打开 `/login` 和 `/family`，浅色/暗色各截一张。

**验收**：`.shortcut-arrow`、`.section-link` 在两套主题下都清晰可辨；登录页在暗色下是深色卡而不是白卡。

### M6（可选）确认 `bh deploy` 停服窗口没退化

第 9 轮改完实测是 **4.84s / 7.15s**。这次 `swap_in` 的语义没动，理论上不变；想留个基线就用 §3 L1 的采样方法再跑一次。

## 5. Windows（本机）

### W1 · 回滚路径（先让研发做 D1）

```powershell
$env:BH_SWAP_FAIL = 'webui'
bh build webui            # 期望：退出码非 0，报「切换产物失败，已回滚」
Get-Item out\native\webui\bh-webui.exe | Select-Object LastWriteTime   # 仍是旧的
Remove-Item Env:\BH_SWAP_FAIL
bh start                  # 服务能起来
Remove-Item out\native\.next -Recurse -Force
```

**验收**：与 L3 相同，另外确认 `bh build` 失败后**服务是停的**（这是当前语义），不要误判成"回滚失败"。

### W2 · SignalR 上限 100KB → 8MB 的回归面

**为什么**：`Program.cs` 的 `MaximumReceiveMessageSize` 是全局设置，我只验了发票 OCR 一条路径。

**怎么过一遍**

- [ ] 发票页上传 9MB 图片 → 前端应报「图片过大（最多 8 MB）」，页面不崩、不卡死
- [ ] 发票页上传 20MB 以内的 PDF → 提示「原件已保留、不自动识别」
- [ ] 知识库：新建一篇 200KB 纯文本笔记 → 能保存、能打开
- [ ] AI 对话页：发一条长消息（几千字）→ 正常返回
- [ ] 首页状态卡片（走 `/hubs/status`）→ 数字会刷新

**风险说明**：放宽上限只影响"单条消息最大字节"，不放宽任何业务校验；真正的代价是极端情况下单条消息占 8MB 内存，家庭场景可忽略。若想更保守，见 D3。

### W3 · 部署包验证（低优先）

```powershell
pwsh scripts\make-deploy-package.ps1
# 解开产物，确认前端新脚本在包里
Expand-Archive dist\baihua-deploy-*.zip -DestinationPath .tmp-pkg
Get-ChildItem .tmp-pkg -Recurse -Filter image-resize.js
```

**验收**：`apps\webui\wwwroot\js\image-resize.js` 存在且带指纹版本能加载。

## 6. 需要先改代码的两项（研发 bot）

### D1 · 给 `swap_in` 加失败注入开关（L3 / W1 的前置）

目的：能走到**真实的回滚分支**，而不是绕过它。做法是让切换那一步的源文件消失，其余逻辑完全不动。

`tools/bh/linux/native/bh.sh` 的 `swap_in()`，在 `if ! mv "$stage" "$live"; then` 之前加：

```bash
    if [ "${BH_SWAP_FAIL:-}" = "$svc" ]; then
        mv "$stage" "$stage.injected"   # 让下面这一步因源缺失而失败，从而走进回滚分支
    fi
```

`tools/bh/win/native/bh.ps1` 的 `Invoke-Build`，在 `if (-not (Test-Path $stage)) { throw ... }` 之后、`try { Move-Item -LiteralPath $stage -Destination $live }` 之前加：

```powershell
        if ($env:BH_SWAP_FAIL -eq $svc.Name) {
            Rename-Item -LiteralPath $stage -NewName "$($svc.Name).injected" -Force
        }
```

mac 的 `bh.sh` 同理（`tools/bh/mac/native/bh.sh` 的 `swap_in`）。

要求：只加开关，**不改回滚逻辑本身**；默认不设环境变量时行为完全不变；加完在三个文件上各跑一次 `bash -n` / 语法解析。

### D2 · OCR 显存不足要单独归类

**现状**：`CompanyInvoiceOcrService.RecognizeAsync` 把所有 `InvalidOperationException` 都包成「发票自动识别服务暂时不可用（本机 AI 没有响应，与图片内容无关）」。真实的 400 是：

```
[GPU] Exceeded max size of memory object allocation: requested 1224440064 bytes
```

**为什么要改**：前端缩放只是绕开，API 直调、或将来换更大的图仍会撞上，而文案会把用户引向「服务挂了」的错误结论。

**改法**：在 OCR 服务里识别这段错误串，返回独立文案（建议新 key `CompanyAccounting_InvoiceOcrImageTooLargeForModel`：「图片分辨率太高，本机模型的显存放不下；请换一张更小的图，或先用截图工具裁掉空白边再上传」）。不要把原始 400 文本拼给用户看。

**验收**：用 §3 L1 之外的方法直接 `POST /api/company-accounting/invoices/ocr` 一张 4000×3000 的图，返回的 message 是「分辨率太高」而不是「AI 没有响应」。

### D3（可选）前端压图改 JPEG

现在 canvas 输出无损 PNG，1600px 的 base64 有 MB 级，这也是把上限提到 8MB 的原因。如果改成 `canvas.toDataURL('image/jpeg', 0.92)`，体积能降一个数量级，上限可以压回 1~2MB。代价是文字边缘有压缩伪影，**必须先验 20 位发票号码仍能逐位读对**才可采纳；所以默认不改。

## 7. 判定口径

- 「通过」= 上面每条验收清单全部打勾，并且**记录下当时的 commit 号**。没有 commit 号的结论一律不算。
- 停服窗口、耗时这类数字必须**实测**（`time` / 时间戳差），不要按经验猜。
- 任何一项失败，先把现场留下来（日志、截图、退出码），再决定是改代码还是记问题，不要直接重试覆盖掉证据。
- 只读的核查（L2、W2、W3）可以随时做；会停服务的（L1、L3、W1、M1、M2）先确认没人在用。

## 8. 给 bot 的一句话指令模板

> 拉取最新代码，确认 HEAD ≥ `7849641`，按 `docs/ux/round-12-remaining.md` 执行 **L1**（以及 L2）。执行前先读该条目下的「前置」与「验收」，每步都记录实际输出与耗时到 `docs/ux/round-12-remaining-reports/linux-L1.md`，不要删除任何数据，失败时保留现场并把命令、输出、退出码贴进报告。

mac 侧把 `L1` 换成 `M2`、`M3`；研发 bot 只做 `D1`、`D2`，并说明改了哪个文件哪一行。
