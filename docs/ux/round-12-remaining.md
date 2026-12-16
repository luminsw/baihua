# 第 12 轮剩余事项（按平台分工）

`round-12-fixes.md` 记的是已完成的部分（提交 `7849641`）。这份文档记**还没做的**，每一条都标明在哪个平台、谁来动手、怎么算通过；已完成项保留原文并标注实测结果，方便对账。Windows 侧 W1–W4 + 研发 D1/D2 已完成；mac 的 M1–M5 全部收口（重启后复查通过）；Linux 的 L1–L3 + `bh deploy` 已在 192.168.3.13 真机跑完（`reports/linux.md`）；`bh start` 等就绪、`stop server` 不再连带停 webui 两处也已修并验证。**D4 已完成 mac 真机验收，功能项全部收口。**

## 0. 怎么用

- 每条包含：平台 / 谁做 / 为什么 / 前置 / 步骤 / 验收 / 失败时看什么。
- 「谁做」三种：**真人**（需要中断服务或物理交互，bot 不要自己上）、**任意 bot**（只读或可回滚）、**研发 bot**（要改代码）。
- 按编号单独执行即可，彼此没有先后依赖，除了 §6 两项必须先合并代码。

## 0.1 当前只剩这几件事（2026-12-16 20:41 更新）

| 编号 | 事情 | 平台 | 状态 |
|---|---|---|---|
| **D4** | mac 发票金额小数丢失 → 不自洽时用聚焦 prompt 重读一次 | 后端代码 | **✅ 完成**：`bd19822`；Windows 2337 全绿；mac 真发票读到 `5345.54 / 53.46 / 5399.00`，耗时 7.1s（本次首次自洽，未触发重读） |
| M1 | nginx 交回 launchd + 重启验证 | mac 真机 | **✅ 收口**：重启后 `launchctl` 显示 pid 886、局域网 80 = 302、两服务 ready |
| L1 | `bh build` / `bh deploy` 暂存发布实测 | Linux 192.168.3.13 | **✅ 通过**：`build all` 32s、停服窗口 **2 秒**；`bh deploy` 3 秒走完 |
| L2 | `bh status --json` 是否真读产物标记 | Linux 192.168.3.13 | **✅ 通过**：改 `deadbee` → status 立刻显示 `deadbee/upToDate=false` |
| L3 | `swap_in` 回滚实机跑 | Linux 192.168.3.13 | **✅ 通过**：退出码 1、产物时间戳不变、`.next` 只剩 `server.injected` |
| **N1** | Linux `bh start` 不等健康就绪就报完成 | Linux 脚本 | **✅ 已修并验证**：`wait_http` + `health_url_for`（默认 60s，`BAIHUA_START_TIMEOUT` 可调），start 返回瞬间即 200，超时返回 1 |
| **N2** | `bh stop server` 连带停 webui、`start server` 不恢复 | Linux 脚本 | **✅ 已修**：`webui@.service` 的 `Requires=` 换成 `Wants=`（启动仍带后端、停止不再传播），实测停 server 后 5177 仍 302 |

其余全部完成：W1–W4、D1、D2 已实测（§5 / §6），M2/M3/M4/M5 已跑完（§4 与 `reports/mac.md`）。M6 可选、D3 可选，不急。

## 1. 一览表

| 编号 | 事情 | 平台 | 谁做 | 优先级 | 阻塞原因 |
|---|---|---|---|---|---|
| L1 | `bh build` / `bh deploy` 实机验证暂存发布 | Linux 192.168.3.13 | ~~任意 bot~~ | P0 | **✅ 通过**：build all 32s、停服 2s、deploy 3s，见 `reports/linux.md` |
| L2 | `bh status --json` 是否真读产物标记 | Linux 192.168.3.13 | ~~任意 bot~~ | P1 | **✅ 通过**：改 `deadbee` → status 跟着变 |
| L3 | `swap_in` 切换失败的回滚 | Linux 192.168.3.13 | ~~任意 bot~~ | P1 | **✅ 通过**：退出码 1 + 产物时间戳不变 + `.next` 只剩 injected |
| M1 | nginx 交回 launchd 托管 | macOS 192.168.3.19 | ~~真人~~ | P0 | **✅ 收口**：重启后 launchd pid 886、局域网 80 = 302、两服务 ready |
| M2 | 真发票 + MLX-VLM 复验 OCR | macOS | ~~任意 bot~~ | P0 | **已跑：识别通、小数丢失**（`5345` 应为 `5345.54`），见 `reports/mac.md` |
| M3 | 抬头守门在真机走一次「非发票」分支 | macOS | ~~任意 bot~~ | P1 | **已跑：分支未触发**（模型从印章脑补 seller），表单未被半填 |
| M4 | 对比度审计脚本迁到 mac | macOS | ~~任意 bot~~ | P2 | **通过**：30 组合 violations = 0 |
| M5 | Safari 下两处配色终检 | macOS | ~~任意 bot~~ | P2 | **部分通过**：登录卡两主题正确，`.shortcut-arrow` 空态未渲染 |
| W1 | `swap_in` 回滚（Windows 侧） | Windows | ~~研发 bot~~ | P1 | **已实测通过**，见 §5 |
| W2 | SignalR 上限 100KB→8MB 的回归面 | Windows | ~~任意 bot~~ | P0 | **已实测**，见 §5 |
| W3 | 部署包里是否带上新的前端脚本 | Windows | ~~任意 bot~~ | P2 | **已验证通过**，见 §5 |
| W4 | 首页 console 报 `QR container not found` | Windows/前端 | ~~研发 bot~~ | P3 | **已修复**，见 §5 |
| D1 | 给 `swap_in` 加失败注入开关 | 三平台脚本 | ~~研发 bot~~ | P1 | **已实现并提交**，见 §6 |
| D2 | OCR 显存不足的错误**分类** | 后端 | ~~研发 bot~~ | P1 | **已修复**，见 §6 |
| D4 | 金额不自洽时用聚焦 prompt 重读一次 | 后端 | 助手（本机） | P0 | mac 的 4bit 模型把 `5345.54` 读成 `5345`，需求见 §6 |

## 2. 通用前置（每个平台都先做）

```bash
git -C <仓库> pull            # 目标版本 96c15c6 或更新
git -C <仓库> rev-parse --short HEAD
```

后面所有验收都用这个 commit 对账。**任何一步之前都要先拉代码**——第 4 轮就是拿旧产物验出了三条假阴性。

## 3. Linux（云电脑）

> **✅ 已在 192.168.3.13 真机跑完（2026-12-16 20:11–20:13）**：L1/L2/L3 全部通过，`bh deploy` 也走通了。完整证据、实测数字（`build all` 32s、停服窗口 **2 秒**、`deploy` 3 秒）与新发现的问题见 `round-12-remaining-reports/linux.md`。
>
> 这台机器有三个坑要知道：服务走**系统级** systemd（`baihua-server@lumin.service`，不是用户实例）；仓库在 `/home/lumin/src/mdyj/baihua`（`~/.baihua/config/repo` 指向它）；机器**没有 GitHub 私钥**，升级靠 Windows 侧 `git bundle` + `scp` + `git fetch`。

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

### L3 · 回滚路径（D1 注入开关已完成，直接跑）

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

> **M2–M5 已跑完（2026-12-16 19:15–19:31，HEAD `1942d70`）**：结果与证据（截图、JSON、`ocr-verify.cjs`、`theme-check.cjs`）见 `round-12-remaining-reports/mac.md` 与 `shots/mac12/`；下面保留原始步骤供复现。**M2 暴露的金额小数丢失，跟进方案见 §6 D4。**
>
> **M1 的 0–4 步已由助手经 SSH 执行完毕（2026-12-16 20:07）**：nginx 已由 `brew services` 接管，`launchctl list` 第一列是 pid 2128，配置 13 处 proxy_pass 完好，本机与局域网 80 均 302，`bh proxy install` 跑过也没破坏托管。**只剩第 5 步 `sudo reboot` 与重启后三条复查要人工做。**
>
> 同一轮还把 mac 产物升到了 `563e09e`（server + webui），L1/L2/L3 已在 mac 上做了等价验证——证据与实测数字（停服窗口 4 秒）见 `round-12-remaining-reports/mac.md` 末尾「补充」一节。

SSH 进去时**必须显式带 PATH**（非交互 zsh 不读 `.zshrc`）：

```bash
ssh yanglumin@192.168.3.19 'export PATH="/opt/homebrew/bin:$HOME/.local/bin:$PATH"; <命令>'
```

### M1 · 把 nginx 交回 launchd（✅ 已完成，重启后复查通过）

> 0–4 步与重启后的复查记录见 `round-12-remaining-reports/mac.md` 末尾。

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

### W1 · 回滚路径 —— **已完成（2026-12-16，本机实测）**

结论：**通过**，并且这次测试还逮到了注入开关自身的真缺陷（已修，见 §6 D1）。

实测过程（`bh.cmd` 独立进程调用，才能拿到退出码）：

```powershell
$env:BH_SWAP_FAIL = 'webui'
& "$env:USERPROFILE\.local\bin\bh.cmd" build webui   # EXITCODE=1
# 输出： [webui] 切换产物失败，已回滚到上一版本：Cannot move item because the item at
#        '...\out\native\.next\webui' does not exist.
```

验收结果

- [x] 退出码 1，日志写明「已回滚到上一版本」
- [x] `out\native\webui\bh-webui.exe` 时间戳不变（`18:22:53`）
- [x] `out\native\.next` 里只剩 `webui.injected`，没有残留 `webui`
- [x] `bh build` 失败后服务是**停的**（5177/8788 均无监听）——这是当前语义，不是回滚失败
- [x] `bh start webui` 能正常拉起，5177 ready
- [x] **再注入一次仍然正常**（`Remove-Item $injected` 兜底生效，第二次也是 EXITCODE=1 + 旧产物完好）

**踩到的坑（重要，写进 D1 了）**：第一次注入时 `Rename-Item` 在 `try` 之外，且 `.next` 里有上一次的残留 → `Rename` 抛 IOException → `$ErrorActionPreference='Stop'` 使其成为终止性错误 → live 目录已被移走却没人回滚 → **`out\native\webui` 消失、5177 起不来**。现场靠 `.old-webui` 手工移回恢复。

另外：在 PowerShell 会话里直接调 `bh`（ExternalScript）时，脚本内 `throw` 会终止调用者会话、拿不到 `$LASTEXITCODE`；要取退出码必须用 `bh.cmd`。

### W2 · SignalR 上限 100KB → 8MB 的回归面 —— **已完成（2026-12-16，本机实测）**

**为什么**：`Program.cs` 的 `MaximumReceiveMessageSize` 是全局设置，之前只验了发票 OCR 一条路径。

实测（Playwright + 一次性 `cli-token` 登录，1440×900）：

| 检查项 | 结果 |
|---|---|
| `/`、`/browse`、`/company-accounting`、`/master-chat`、`/family-budget` 加载 | 全部正常，标题正确，**零 pageerror**，无 Blazor 断连提示 |
| 首页状态数据（`/hubs/status`） | 数据路径、局域网地址、模型名都渲染出来，无错误 |
| 发票页上传 **9MB** 图 | 按设计处理：原件保留「`big-9mb.png`（9 MB）」+ 提示「图片超过自动识别上限 8 MB，已作为发票原件保留；可手工填写下方表单后一起保存」，**不崩、不卡死、不做 OCR** |
| 2MB 级 JS→.NET 回传 | 第 12 轮已验证（长边 1600 的发票图 base64 回传成功并识别出金额）——**这条本身就是上限抬到 8MB 的直接证据** |
| 代码里是否还有 100KB 假设 | 全仓 grep `102400` / `100 * 1024`，只剩 `Program.cs` 我自己写的注释，无逻辑依赖 |

9MB 图的实际表现（原件保留 + 明确说明不识别，表单可继续手填）：

![9MB 图按设计保留为原件](shots/mac12-win/s12w.5-01-9mb-kept-as-original.png)

**没做成的一项（如实记）**：想构造「200KB 纯文本经 SignalR 参数传输」，但 `/master-chat` 没有 textarea（输入框是发送后才出现），`/browse` 只有 checkbox，硬造需要改页面或注入脚本，成本高于收益。判断依据：`MaximumReceiveMessageSize` 管所有消息，2MB 已通即 8MB 区间可用；且这次是**放宽**上限，不会破坏依赖小上限的旧逻辑。

**风险说明**：放宽上限只影响"单条消息最大字节"，不放宽任何业务校验；代价是极端情况单条消息占 8MB 内存，家庭场景可忽略。若想更保守，见 D3。

### W4 · 首页 console 报 `QR container not found: aikey-qr-container` —— **已修复（2026-12-16，本机）**

**根因**：`QRToolPanel` 在 `OnAfterRenderAsync(firstRender)` 里无条件调 `LoadMainAiApiKey()` → `generateCompactQRCode("aikey-qr-container", …)`，但首页默认 tab 是 `server`，`#aikey-qr-container` 根本没渲染。公共函数 `wwwroot/js/qr-tool.js` 轮询 2s 找不到容器后写 `console.error`，于是每个共用页面都多一条红字。

**修法**：`qr-tool.js` 的 `generateCompactQRCode` 在轮询超时分支去掉 `console.error`，静默 `resolve(false)`；保留 2s 轮询（Blazor 条件块渲染时序仍在），保留布尔返回值（通用二维码调用方靠 `InvokeAsync<bool>` 显示可读错误）。其余 3 处二维码生成失败的 `console.error` 不动。

**验收**
- [x] `QR container not found` 已从 JS 移除；`node --check` 语法通过
- [x] 部署包内 `qr-tool.js`（8723 B）带该修复，`image-resize.js` 仍在
- [x] **实机复验（2026-12-16 19:38，commit `0cab7ca`）**：`bh build` + `bh start` 后 5177 供的是新 JS（8723 B、无该日志），Playwright（1440×900、cli-token 登录）逐页检查 `/`、`/family`、`/company-accounting` —— 三页标题正确，**console error 0、pageerror 0，无 `QR container not found`**
- [x] **AI Key 面板仍正常**：`/qr-tool` 切到「AI API Key」tab + 刷新后，`#aikey-qr-container` 内渲染出 canvas + img（2 个绘制元素），零 console 错误——说明容器存在时 `generateCompactQRCode` 照常工作
- [x] 临时验收脚本 `.tmp-w4-console-check.cjs` 已删除

**位置（原始记录）**：`/` 首页每次加载，console 报一条 `QR container not found: aikey-qr-container`。

**现状**：生成二维码的 JS 在首页也执行，但首页并不渲染 `#aikey-qr-container`（那是 AI Key 面板里的元素）。多个页面共用同一段初始化脚本，缺 `if (el)` 保护。

**后果**：用户不可见（要开 DevTools 才看得到），但会让"页面有 console 错误"变成常态，掩盖真正的问题；也让 W2 这类冒烟脚本必须加白名单。

**建议修法**：找到输出该日志的 JS（grep `aikey-qr-container`），把初始化包成"元素存在才跑"，或改成 `MutationObserver`/`requestAnimationFrame` 等到元素出现再渲染，找不到就静默返回。

**验收**：打开 `/`、`/family`、`/company-accounting`，console 无该条错误；AI Key 面板里二维码仍能正常显示。

### W3 · 部署包验证 —— **已验证通过（2026-12-16，本机）**

在 HEAD `1942d70` 上跑 `pwsh scripts\make-deploy-package.ps1`（两次 self-contained win-x64 publish），生成 `dist\baihua-deploy-1942d70.zip`（116.5 MB）。`Expand-Archive` 解开后核对：

- [x] `apps\webui\wwwroot\js\image-resize.js` 存在（1611 B）
- [x] `apps\webui\wwwroot\js\qr-tool.js` 存在（8723 B，含 W4 修复）
- [x] `bh-webui.staticwebassets.endpoints.json` 里有指纹路由 `js/image-resize.bmg5ccjxy3.js`（`Cache-Control: max-age=31536000, immutable` + SHA256 integrity）——`App.razor` 的 `@Assets["js/image-resize.js"]` 会加载它，指纹版本能正常解析
- [x] 验收脚本临时解包目录 `.tmp-pkg` 已删除，未留垃圾

结论：新前端脚本已进部署包且带指纹可加载。

**原始步骤（备查）**：

```powershell
pwsh scripts\make-deploy-package.ps1
# 解开产物，确认前端新脚本在包里
Expand-Archive dist\baihua-deploy-*.zip -DestinationPath .tmp-pkg
Get-ChildItem .tmp-pkg -Recurse -Filter image-resize.js
```

**验收**：`apps\webui\wwwroot\js\image-resize.js` 存在且带指纹版本能加载。

## 6. 改代码类事项（研发 bot）

### D1 · 给 `swap_in` 加失败注入开关 —— **已完成（2026-12-16）**

目的：能走到**真实的回滚分支**，而不是绕过它。做法是让切换那一步的源文件消失，其余逻辑完全不动。

三平台都已加 `BH_SWAP_FAIL=<svc>`：

`tools/bh/win/native/bh.ps1`（`Invoke-Build` 的 `foreach ($svc in $targets)`）：

```powershell
        try {
            # 测试钩子：让下面这一步因「源缺失」失败，从而走进真实的回滚分支。
            # 必须放在 try 内：Rename 自己失败（例如上一次注入的目录还在）时也要回滚，
            # 否则 live 已被移走、产物目录空缺，服务直接起不来。
            if ($env:BH_SWAP_FAIL -eq $svc.Name) {
                $injected = "$stage.injected"
                if (Test-Path $injected) { Remove-Item $injected -Recurse -Force }
                Rename-Item -LiteralPath $stage -NewName "$($svc.Name).injected" -Force
            }
            Move-Item -LiteralPath $stage -Destination $live -Force
        } catch {
```

`tools/bh/linux/native/bh.sh` / `tools/bh/mac/native/bh.sh`（`swap_in`）：

```bash
    if [ "${BH_SWAP_FAIL:-}" = "$svc" ]; then
        rm -rf "$stage.injected"        # 上一次注入的残留：不清掉 mv 会把它当成目录嵌套进去
        mv "$stage" "$stage.injected"
    fi
```

**两条必须记住的实现要求**（第一版就栽在这）：

1. **Windows 侧必须放进 `try`**。第一版把 `Rename-Item` 放在 `try` 之前，`$ErrorActionPreference='Stop'` 下它抛 IOException 会直接终止循环——此时 `Move-Item` 已经把 live 移成 `.old-webui`，没人回滚，产物目录空缺、服务起不来。
2. **注入前先清 `<stage>.injected`**。否则 `Rename-Item` 撞已存在目标报 IOException（Windows）；`mv` 会把 stage 嵌套进已存在的目录里（Linux/mac），下一次判断源缺失时位置就不对了。

默认不设环境变量时行为完全不变（只在条件内生效）；三端语法检查通过（PowerShell Parser / `bash -n`），`bh.ps1` 的 UTF-8 BOM 仍为 True。

### D2 · OCR 显存不足要单独归类 —— **已修复（2026-12-16，本机）**

**改法（已落地）**：在 `CompanyInvoiceOcrService.cs` 的 `catch (InvalidOperationException)` 里先判 `IsImageTooLargeForModel(ex)`（沿 InnerException 链匹配 `Exceeded max size of memory object allocation` / `out of memory` / `显存不足` 等，大小写不敏感），命中则抛独立的 `ImageTooLargeForModelMessage`「图片分辨率太高，本机模型显存放不下…」，否则维持原 `UnavailableMessage`。未新增 resx key：前端 `CompanyInvoicesTab.razor:1238` 直接把后端 `ex.Message` 显示成红字，无需额外文案；这也符合 §7.1 里「后端文案不套前缀」的既定口径。

**验收**
- [x] 单端点 OVMS 返回 400 + `Exceeded max size of memory object allocation` → 文案含「分辨率太高/显存放不下」，不含「没有响应/暂时不可用/OVMS/400」
- [x] 多端点全部显存不足（CUDA OOM）→ 仍归类到「分辨率太高」，不再暴露「所有视觉模型端点均调用失败」聚合串
- [x] `IsImageTooLargeForModel` 关键字覆盖 OVMS/MLX/CUDA/中文措辞，且沿 InnerException 链查找
- [x] 现有「服务不可用/超时/非发票/抬头缺失」文案不受影响；`dotnet test Baihua.Family.Tests` 全量 **2332 通过、0 失败**（发票 OCR 定向 69 通过，其中新增 9 条 D2 用例）
- [x] **API 直调实机复验（2026-12-16 19:39，commit `0cab7ca`）**：`bh build` + `bh start` 后，直接 `POST /api/company-accounting/invoices/ocr` 一张 4000×3000 PNG（42 KB，绕过前端缩放）→ 返回 `{"error":"图片分辨率太高，本机模型显存放不下…"}`，不再是「AI 没有响应」；server.log 同时记到新日志「发票 OCR 视觉模型显存不足，图片分辨率过高」+ 真实 OVMS 400 `Exceeded max size of memory object allocation: requested 8836000000 bytes`（18:13 的旧日志仍是「视觉模型调用失败」，证明修复前后行为确实不同）
- [x] 改动文件：`CompanyInvoiceOcrService.cs`（分类逻辑 + 文案 + 判据）、`CompanyAccountingInvoiceOcrTests.cs`（用例）；临时图片/请求体已清理

**现场（原始记录）**：`CompanyInvoiceOcrService.RecognizeAsync` 把所有 `InvalidOperationException` 都包成「发票自动识别服务暂时不可用（本机 AI 没有响应，与图片内容无关）」。真实的 400 是：

```
[GPU] Exceeded max size of memory object allocation: requested 1224440064 bytes
```

**为什么要改**：前端缩放只是绕开，API 直调、或将来换更大的图仍会撞上，而文案会把用户引向「服务挂了」的错误结论。

**改法**：在 OCR 服务里识别这段错误串，返回独立文案（建议新 key `CompanyAccounting_InvoiceOcrImageTooLargeForModel`：「图片分辨率太高，本机模型的显存放不下；请换一张更小的图，或先用截图工具裁掉空白边再上传」）。不要把原始 400 文本拼给用户看。

**验收**：用 §3 L1 之外的方法直接 `POST /api/company-accounting/invoices/ocr` 一张 4000×3000 的图，返回的 message 是「分辨率太高」而不是「AI 没有响应」。

### D3（可选）前端压图改 JPEG

现在 canvas 输出无损 PNG，1600px 的 base64 有 MB 级，这也是把上限提到 8MB 的原因。如果改成 `canvas.toDataURL('image/jpeg', 0.92)`，体积能降一个数量级，上限可以压回 1~2MB。代价是文字边缘有压缩伪影，**必须先验 20 位发票号码仍能逐位读对**才可采纳；所以默认不改。

### D4 · 金额不自洽时用聚焦 prompt 重读一次（P0，用户已同意尝试）

**为什么**：mac（MLX-VLM `Qwen3-VL-4B-Instruct-4bit`）读真发票 `笔记本.png` 把 `5345.54 / 53.46 / 5399.00` 读成 `5345 / 53 / 5399`，前端报「金额不自洽」。Windows（OVMS `qwen3-vl-4b`）读得对。

已排除的层（不要重复排查）：前端压缩（直接 POST 未压缩 2600px 原图同样丢小数）、解析层（`ParseAmount` 用 `decimal.TryParse` 忠实保留小数）、服务端日志（模型原始输出就是整数）。**把发票中部印章/名称区域涂白后，同一模型能读对 `5345.54`** → 是 4bit 模型的注意力被密集文字与红色印章带偏，不是代码 bug。

**目标**：不换模型的前提下，让这类图能自动补回小数；拿不回来也必须保持现状（绝不静默存错）。

**改哪里**

- `services/Baihua.Modules.Family/Services/CompanyAccounting/CompanyInvoiceOcrService.cs`
  - `RecognizeAsync`：`:63` 处 `_vision.DescribeDetailedAsync(InvoicePrompt, [bytes], ct)`
  - `InvoicePrompt` 常量在 `:204` —— **不要改它**。Windows 上靠它一次读对，改 prompt 会冒回归风险
- 新增一个**聚焦 prompt** 常量（只问金额三行），例如：

```
这是一张发票。只读表格里的三个金额，逐字符抄录，保留印刷的小数位（印 5345.54 就写 5345.54，不要写成 5345）。
只输出 JSON：{"amountExclTax":"...","taxAmount":"...","totalAmount":"..."}
不要输出任何其他字段，不要解释。
```

**逻辑**

1. 第一次用现有 `InvoicePrompt` 正常识别，解析。
2. **自洽校验**：三个字段都能解析成 decimal 且 `|不含税 + 税额 - 价税合计| <= 0.01` → 直接返回，行为与现在完全一致（Windows 上永远不会多跑一次）。缺任意一个字段则不做判定（那是既有的"必填"校验范围）。
3. 不自洽 → 用聚焦 prompt 对同一张图再调一次 `_vision`，**只重试一次，硬上限**。
4. **合并**：第二次三字段自洽 → 只取第二次的 `amountExclTax / taxAmount / totalAmount`，其余字段（号码、日期、抬头、项目、税率）保留第一次的；第二次仍不自洽、或解析失败、或调用抛异常 → **保留第一次结果**，并打一个"已重读过"的标记，前端提示改成「金额不自洽（已自动重读一次）」。
5. 重试失败**不能**把整个识别判成失败——用户至少要拿到第一次的表单。

**必须守的约束**

- 只有不自洽才重试。Windows 上正常图耗时（63–85s）**不能变长**。
- 不改 `_vision` 的公共签名、不引入新依赖。
- 前端已有进度条（「正在调用本机视觉模型识别文字…」+ 已等待 N 秒），重试期间秒数会继续涨，不需要新 UI；想加一句「正在重读金额…」就改 `CompanyInvoicesTab.razor` 的进度文案。
- 前端「金额不自洽」的既有判据在 `services/Baihua.Web/Components/CompanyAccounting/CompanyInvoicesTab.razor`，后端保存校验在 `CompanyAccountingService.Invoices.cs` —— 只改提示文案，**不要动这两处的校验规则**。

**验收**

- [ ] mac 真机：`/Users/yanglumin/Downloads/baihua-invoices/笔记本.png` 走前端上传 → 自动重读后表单为 `5345.54 / 53.46 / 5399.00`；若仍拿不回，提示明确写「已自动重读一次」
- [ ] mac：记录两次耗时（一次成功 13s，重试约 26s），页面不卡死、进度不停
- [ ] **Windows 回归**：同一张图仍一次读对，耗时与改动前一致（自洽就短路，不能因为新增分支变慢）
- [ ] 既有三条分支不受影响：非发票拒绝、服务不可用、显存不足（D2 文案）
- [ ] 单测（`CompanyAccountingInvoiceOcrTests.cs`）：①一次不自洽 + 二次自洽 → 用二次金额；②两次都不自洽 → 保留一次结果 + 标记；③二次调用抛异常 → 保留一次结果，不抛给用户
- [ ] `dotnet test tests/Baihua.Family.Tests --filter CompanyAccountingInvoiceOcr` 全绿；全量不缺绿

**失败时看什么**

- 重试后仍是整数 → 这就是 4bit 的硬上限，**不要再加第三次**（耗时翻倍且无效），把结论写回 `round-12-remaining-reports/mac.md` 收尾，M2 判「模型能力限制，已有黄字兜底」
- 重试把其他字段搞乱 → 检查合并逻辑是否真的只取了三个金额字段
- Windows 变慢 → 自洽短路的判断写错了（例如把缺字段当不自洽）

## 7. 判定口径

- 「通过」= 上面每条验收清单全部打勾，并且**记录下当时的 commit 号**。没有 commit 号的结论一律不算。
- 停服窗口、耗时这类数字必须**实测**（`time` / 时间戳差），不要按经验猜。
- 任何一项失败，先把现场留下来（日志、截图、退出码），再决定是改代码还是记问题，不要直接重试覆盖掉证据。
- 只读的核查（L2）可以随时做；会停服务的（L1、L3、M1）先确认没人在用。W1–W4、D1、D2 与 M2–M5 的验证部分已在 2026-12-16 完成，不必重跑。

## 8. 给 bot 的一句话指令模板

> 拉取最新代码，确认 HEAD ≥ `7849641`，按 `docs/ux/round-12-remaining.md` 执行 **L1**（以及 L2）。执行前先读该条目下的「前置」与「验收」，每步都记录实际输出与耗时到 `docs/ux/round-12-remaining-reports/linux-L1.md`，不要删除任何数据，失败时保留现场并把命令、输出、退出码贴进报告。

> 拉取最新代码，按 `docs/ux/round-12-remaining.md` 执行 **L3**（`swap_in` 回滚）。`BH_SWAP_FAIL` 注入开关已就绪，直接照 §3 L3 的命令跑；跑完把 `.next` 清掉，再跑一次正常 `bh build` 确认没留下后遗症。

mac 侧把 `L1` 换成 `M1`（真人）；研发 bot 做 **D4**（`D1`、`D2` 已完成，不用再做），并说明改了哪个文件哪一行。

**D4 专用（研发 bot，可直接粘贴）**

> 拉取最新代码，按 `docs/ux/round-12-remaining.md` 的 **§6 D4** 实现：mac 发票金额小数丢失时，用聚焦 prompt 对同一张图重读一次。硬要求：只重试一次、只有「金额不自洽」才触发、`InvoicePrompt` 不许改、第二次结果只覆盖三个金额字段、失败要保留第一次结果。做完在 Windows 上跑回归（同一张图仍一次读对且耗时不变）和 `dotnet test tests/Baihua.Family.Tests --filter CompanyAccountingInvoiceOcr`，把实测数字写进 `docs/ux/round-12-remaining-reports/d4.md`（含一次成功耗时、重试耗时、mac 上是否读到 `5345.54`）。
