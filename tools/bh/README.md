# bh — 百花 CLI

> **环境边界（2026-11-22 约定，2026-12-04 增加 macOS）**：支持三种开发环境——**纯 Windows**、**纯 Linux**、**纯 macOS**，**不考虑 WSL 开发环境**。
> Windows 只有一种运行形态（2026-11-25 起）：**native**（dotnet 进程 + SQLite）；
> Linux 只有**原生 systemd + SQLite**一种（`linux/native/bh.sh`，`bh` 即入口，见 `docs/LINUX_NATIVE.md`）；
> macOS 只有**原生 launchd + SQLite**一种（`mac/native/bh.sh`，`bh` 即入口，见 `docs/MACOS_NATIVE.md`）。
> 三者由 `bh.sh` 按 `uname -s` 自动分发，命令名与 `status --json` 输出保持一致。
> 可选容器组件（`open-webui` / `openobserve`）三平台形态：Windows 走 WSL 容器 CLI `wslc.exe`；
> macOS 走 OrbStack 提供的 `docker` CLI；Linux 走 podman rootless。缺失仅对应功能降级，
> 不影响 server/webui 核心功能。容器逻辑共享在 `tools/bh/shared/containers.sh`。

## 首次运行（macOS）

```bash
# .NET SDK 11：brew install dotnet，或用官方脚本装到 ~/.dotnet（无需 sudo）
# 机器上有多套 dotnet 时，bh 自动挑带 SDK 11 的那套（bh doctor 显示选中了哪个）
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0

./tools/bh/bh.sh install   # 写 LaunchAgent + 装定位器到 ~/.local/bin
bh build                   # dotnet publish 到 ~/.baihua/bin/{server,webui}（自动 -r osx-arm64）
bh start                   # server(8788) → webui(5177)（缺产物时先自动构建）
bh status --json           # 供 DSH 插件消费的状态
bh doctor                  # 体检：launchd / dotnet / 产物 / 端口 / SQLite / 磁盘
bh dashboard               # 取 CLI token 并在浏览器打开 WebUI
```

数据目录为 `~/.baihua`（`BAIHUA_HOME` 可覆盖），日志在 `~/.baihua/logs/<svc>.log`
（超过 `BAIHUA_LOG_ROTATE_MB` 默认 64MB 时 `bh start` 轮换，保留 5 份）。
macOS 上**没有** `bh lan` / `bh autostart`：launchd 的 `RunAtLoad` 就是登录自启。
`bh proxy install`（Homebrew nginx `:80` → 5177/8788）只是让浏览器能用不带端口的地址访问，
**手机扫码配对不依赖它**——二维码走 `http://<IP>:8788` 直连，详见下面「手机连接」章节。

## 首次运行

```powershell
winget install --id Microsoft.DotNet.SDK.10   # 部署包形态可跳过（apps\ 为自包含产物）
\tools\bh\bh.ps1 install          # 装定位器到 ~\.local\bin，加入用户 PATH
bh build                          # dotnet publish 到 out\native（部署包形态不可 build）
bh start                          # server(8788) → webui(5177)
bh doctor --fix                   # 体检并自动修可修项（放行防火墙 TCP 8788 —— 手机连服务器必须）
bh dashboard                      # 打开 WebUI（自动登录）
bh lan on                         # 可选：:80 → 8788，方便浏览器用不带端口的地址访问（手机配对不依赖它）
bh autostart on                   # 登录自启（不需要管理员）
```

数据库为 SQLite（`%USERPROFILE%\.baihua\db\baihua.db`），无需本机 PostgreSQL；
旧 PostgreSQL 数据用 `bh db-migrate`（`tools/db-migrate`）迁入。

## 手机连接（花记扫码配对）

配对二维码里的地址是 `http://<服务器局域网IP>:8788`（直连 Kestrel），
**手机与服务器需在同一局域网，服务器放行 TCP 8788 即可**，不依赖 nginx / `:80` 反向代理。
三平台要确保的事：

| 平台 | 需要做的 | 说明 |
|---|---|---|
| Windows | `bh doctor --fix`（或 `bh update`）放行防火墙 TCP 8788 | 首次安装默认没放行；`bh lan on` 只是额外提供 `:80` 入口，手机配对**不需要**它 |
| macOS | 无需额外操作 | 应用防火墙默认关闭；`bh proxy install` 只影响浏览器访问体验，手机配对不需要 |
| Linux | 若发行版防火墙（ufw/firewalld）默认拒绝入站，放行 8788 | 脚本不自动放行防火墙；常见发行版 ufw 默认 inactive 则无需做 |

> **放行判定按端口算，不认规则名**：`bh update` / `bh doctor` 查的是「端口 8788 有没有
> 已启用的入站 allow 规则」。这条规则的显示名历史上换过几轮（`TaskRunner` → `Baihua Family 8788`
> → `Baihua Server 8788`），按名字查会把「其实已放行」误报成「放行失败（需要管理员权限）」。
> 现在 `bh doctor` 还会区分两种情况：规则存在但被禁用（`warn`，`--fix` 会启用它）、
> 被 block 规则拦住（`fail`，拦优先于放行，需先删拦截规则）。

**旧机器上的规则去重（一次性，管理员终端）**：改名换过几轮，旧规则不会自动消失，同一端口可能被
多条规则重复放行。顺序必须是「先补规范规则、再删旧名」，中间不留无规则窗口：

```powershell
netsh advfirewall firewall add rule name="Baihua Server 8788" dir=in action=allow protocol=TCP localport=8788
netsh advfirewall firewall add rule name="Baihua LAN 80" dir=in action=allow protocol=TCP localport=80
netsh advfirewall firewall delete rule name="TaskRunner"
netsh advfirewall firewall delete rule name="Baihua Family 8788"
netsh advfirewall firewall delete rule name="baihua-k3s-80"
```

删完用 `bh doctor` 复核：`防火墙 TCP 8788` 应显示命中哪条规则，`局域网入口 :80` 应为 ok。
⚠️ 只按**精确规则名**删——机器上可能还有别的软件的 `taskrunner.exe` 规则（如 DevEco Studio 自带），
那不是本项目的，删了会破坏那个软件的网络访问。

操作步骤：浏览器 `bh dashboard` 打开 WebUI → 首页「设备集成 → 扫码配对」刷新二维码 →
手机花记扫该码 → WebUI「待授权设备」出现后点授权 → 手机端若仍停在"等待授权"，
退出重进 App（重连 WS + 重新注册）即可。

连不上时的判断顺序：
1. WebUI 待授权列表**空** → 注册请求没到服务端：查 `bh logs server 200` 有无 `/mg/register-device`；
   没有就是手机没连上 8788（不同网段 / 防火墙 / IP 不对），不是授权逻辑问题。
2. WebUI 授权成功但手机仍"等待授权" → WS 推送没收到，退出重进 App 自愈。
3. 二维码显示的地址不带 `:8788` → 服务端不是最新代码，重新 `bh build` + `bh start`。

## 命令

| 命令 | 说明 |
|---|---|
| `bh build [svc...]` / `build-restart` | dotnet publish 到 `out/native/`（部署包布局 `apps\` 不可 build） |
| `bh start [svc...]` / `stop` / `restart` | 服务启停（默认全部，server→webui 顺序） |
| `bh status [--json]` | 状态（`--json` 供 DSH 插件） |
| `bh doctor [--json] [--fix]` | 体检；`--fix` 自动修可修项（UAC 提权，`--no-elevate` 跳过） |
| `bh logs <svc> [n] [-f] [-e]` | 日志；`-f` 跟随，`-e` 看 stderr |
| `bh update` | git pull + build + start + 放行防火墙（仅开发仓库形态） |
| `bh backup [目录]` | 冷备份数据目录（排除 bin/logs/models/venv）→ zip + .sha256；默认输出仓库根 `backup\`；需先 `bh stop` |
| `bh restore <zip> [-y]` | 恢复数据目录（旧目录改名 `.pre-restore-<时间>` 保留，可回滚）；需先 `bh stop` |
| `bh autostart on\|off\|status` | 登录自启（用户级 Startup，写 `baihua-native.lnk`；会顺带清理旧名 `baihua-wslc.*`） |
| `bh dashboard [--no-open] [--no-start]` | 打开管理面板并自动登录（`cli-token`）；WebUI 未运行时会先 `bh start`（`--no-start` 只看不启），`--no-open` 只打印登录链接 |
| `bh shortcut [--desktop\|--startmenu\|--all] [--remove]` | 生成「百花」快捷方式（默认桌面）：双击打开管理面板，**无控制台窗口**，服务没起会自动拉起并自动登录；`--remove` 删除 |
| `bh install` / `uninstall` | 安装 / 移除定位器与用户 PATH |
| `bh help` | 帮助 |

**打开百花（给家里人用的最简路径，2026-12-18）**：`bh shortcut --all` 生成桌面 + 开始菜单快捷方式
（`百花.lnk` → `bh-launch-v3.exe --ps1 <bh.ps1> dashboard`，图标取自 WebUI `favicon.png`）。双击后：
未运行 → 先拉起（冷启动 1~3 分钟，之后热启动约 4 秒）→ 取 `cli-token` → 默认浏览器自动登录进首页。
不再需要开终端敲 `bh dashboard`；`bh dashboard` 本身也补上了同样的「未运行则先启动」行为。

**启停语义（2026-12-09 收紧）**：`bh start` 只在「端口由本服务进程（`bh-*.exe`，或 `dotnet run` 调试实例）监听」时认为已就绪。

- 端口被**外来进程**占用 → 明确报警「未启动 / 服务并未就绪」，不再打印 `ready`；`bh status` 显示 `PORT-OPEN (foreign:<进程名>)`。
- 端口上是本服务但 pid 文件没登记（刚 stop 完尚在退出、或从 VS / 别的终端启动）→ 先等 5 秒看它是否自行退出；仍在则**认领**该 pid 并跳过启动，不误杀健康实例。需要换实例请用 `bh restart`。
- `bh stop` 会等到端口真正释放才报 `done`；端口被外来进程占着时**不会杀它**，而是报「未完全停止」，避免越权杀掉用户别的应用。
- pid 文件只在确认监听者属于本服务时才写入；空 pid 文件会导致 `status` 误判「外部启动」、`stop` 找不到人，已一并修掉。

**可选容器组件（三平台均可；运行时按平台自动探测）**

| 平台 | 运行时 | 安装方式 |
|---|---|---|
| Windows | wslc（WSL ≥ 2.9.3 自带） | `wsl --update`，无需 Docker Desktop |
| macOS | OrbStack 提供的 `docker` CLI | `brew install orbstack`（装好即有 `docker`） |
| Linux | podman rootless | `sudo apt install podman` / `sudo dnf install podman` |

`BAIHUA_CONTAINER_RUNTIME=docker\|podman` 可强制指定（默认按平台探测）。缺失时组件降级，不影响核心功能。

| 命令 | 说明 |
|---|---|
| `bh ovms status\|start\|stop\|restart\|logs [n]` | 本地推理 OVMS(:8000)：**仅 Windows / Intel**（wslc 容器 / Windows 服务 / 外部进程）；Apple Silicon 用不了 |
| `bh mlx install\|start\|stop\|restart\|status\|logs [n]\|model <name>` | **Apple Silicon 本地推理**（:8010，OpenAI 兼容）：mlx-lm + launchd 托管，替代 Windows OVMS；仅 macOS arm64，详见 `docs/MACOS_NATIVE.md` |
| `bh mlx-vlm install\|start\|stop\|restart\|status\|logs [n]` | **Apple Silicon 视觉理解**（:8011，OpenAI 兼容）：mlx-vlm + Qwen3-VL-4B-Instruct-4bit（ModelScope 优先、离线 HF 缓存）+ launchd 托管；供发票 OCR / 图生文，详见 `docs/MACOS_NATIVE.md` |
| `bh open-webui install\|start\|stop\|restart\|status\|logs [n]` | AI 对话页（容器 `bh-open-webui`，:8080 绑 0.0.0.0 供局域网访问；镜像固定 v0.13.5，数据卷 `bh-openwebui-data`） |
| `bh openobserve install\|start\|stop\|restart\|status\|logs [n]` | 指标/日志后端（容器 `bh-openobserve`，:5082；数据卷 `bh-openobserve-data`；root 口令与 `bh-server` 注入共用，mac/Linux 写在 `$BAIHUA_HOME/config/server.env`、Windows 在 `%BAIHUA_HOME%\openobserve-password.txt`） |

口令两边必须一致，否则指标推送全 401：容器用 `ZO_ROOT_USER_PASSWORD` 建 root，`bh-server` 用
`OpenObserve__Password` 推送。mac/Linux 由 `bh openobserve install` 生成口令并写入 `server.env`，
**之后需 `bh restart server` 注入生效**；`ZO_ROOT_USER_*` 只在空库首启生效，换密码要删卷（数据全丢）。

**局域网入口**

| 命令 | 说明 |
|---|---|
| `bh lan on\|off\|status` | 宿主 `:80` → `127.0.0.1:8788` portproxy + 防火墙（方便浏览器免端口访问；手机配对走 8788 直连，不依赖它） |

## 数据与环境

- 数据目录 `%USERPROFILE%\.baihua`（`BAIHUA_DATA_HOME` 可覆盖；服务进程内为 `BAIHUA_HOME`）
- 数据库 `db\baihua.db`（SQLite 单库，三模块共用）；知识库 `vaults\`；日志 `logs\`
- 服务日志：`logs\<svc>.log` 由 `bh-launch-v3.exe --log` 以宽松共享打开后交给服务进程（不再用 cmd `>>`，
  见 `docs/BUG_BH_SERVER_LOG_LOCK.md`）；超过 `BAIHUA_LOG_ROTATE_MB`（默认 64）会在 `bh start` 时轮换成
  `<svc>.<时间戳>.log`（保留 5 份）；日志被别的进程占住时自动改道 `<svc>-<时间戳>.log`，
  当前生效路径见 `logs\active-<svc>.txt`（`bh logs` / `bh status` / `bh doctor` 都读它）
- 可选组件数据：ovms 模型 `models\`、open-webui 聊天记录在 wslc 卷 `bh-openwebui-data`、
  OpenObserve 指标与日志在 wslc 卷 `bh-openobserve-data`（**删卷 = 历史指标全丢**）

## 部署包（最终用户）

`scripts/make-deploy-package.ps1` 生成 `dist\baihua-deploy-<version>.zip`：

- bh CLI + `apps\{server,webui}\`（self-contained win-x64 publish，无需 .NET）
- 镜像仓库结构：包根下 `tools\bh\` + `apps\`，native cell 自动识别（`$OutDir = apps\`）
- `.ps1` 一律 UTF-8 with BOM（bh.cmd 走 Windows PowerShell 5.1，无 BOM 按 GBK 读会解析崩）
- 安装：解压 → `bh.cmd install`（设 `BAIHUA_PKG_HOME` 定位包目录）→ `bh.cmd start`

## 注意

- **登录自启无窗口**：Startup 里只放 `.lnk` → `bh-launch.exe`（GUI 子系统）。不要往 Startup 放 `.cmd`，Explorer 跑 `.cmd` 必有控制台窗口
- **脚本编码**：`.ps1` 必须 UTF-8 with BOM（5.1 按 GBK 读无 BOM 文件会把中文注释的换行吞掉）；`.cmd` 必须纯 ASCII
- **管理 API 来源**：容器访问宿主要放行 `BAIHUA_ADMIN_ALLOWED_NETS`（wslc 容器网段 `169.254.0.0/16`）
- **OVMS 模型目录**：不能是 NTFS junction（容器内断链），需真实目录

## 自检

```powershell
pwsh -File scripts/verify-bh-native.ps1     # 入口 / 依赖 / status / doctor / autostart
```

只读脚本，改了 `tools/bh/*.ps1` 后跑一遍（`dotnet test` 覆盖不到 PowerShell 入口）。

macOS：

```bash
./scripts/verify-bh-macos.sh            # 结构 / bash 3.2 语法 / JSON 契约 / 定位器（21 项）
./scripts/verify-bh-macos.sh -q         # 只输出失败与汇总
shellcheck -s bash -S warning tools/bh/mac/native/bh.sh tools/bh/locator.sh
```

## Linux（原生 systemd + SQLite）

```bash
bash tools/bh/bh.sh install --no-enable   # 装 CLI + systemd 单元（不 enable 便于先迁移数据）
bh build                                  # 发布到 ~/.baihua/bin（会先停对应服务）
bh start                                  # 启动 baihua-server@<user> / baihua-webui@<user>
bh status [--json]                        # 状态 + HTTP 健康 + 数据库大小（--json 供 DSH 插件）
bh logs server 100 [-f]                   # journald 日志
bh doctor                                 # systemd/dotnet/单元/端口/磁盘/数据库/FTS5/nginx
bh backup ~/backup                        # 冷备份数据目录（要求服务已停止）
bh restore <archive> [-y]                 # 恢复（旧目录改名保留；恢复后需 bh build）
bh proxy install                          # 系统 nginx :80（/api/auth/ 转发到 5177）
bh db-migrate --rewrite-prefix /app/data/vaults=$HOME/.baihua/vaults   # PostgreSQL → SQLite
```

- 数据目录 `~/.baihua`（`BAIHUA_HOME` 覆盖）；`bh install` 会把单元里的 `%h/.baihua` 渲染成实际路径；
- 端口默认由启动器注入的 `ASPNETCORE_URLS` 指定（server 8788 / webui 5177）；改端口在 `config/server.env`
  写 `ASPNETCORE_URLS=http://0.0.0.0:<port>`（或 `Kestrel__Endpoints__Http__Url`，优先级最高）；
- 手机连接：脚本不自动配防火墙，若发行版 ufw/firewalld 默认拒绝入站需手动放行 TCP 8788；
  改过端口的要把二维码地址里的 8788 换成实际端口。详见上面「手机连接」章节。
- 更完整的迁移/备份/排障：`docs/LINUX_NATIVE.md`。

## macOS（原生 launchd + SQLite）

命令名与 Linux 完全一致（`tools/bh/bh.sh` 按 `uname -s` 分发到 `mac/native/bh.sh`），
平台差异只在服务管理（launchd ≠ systemd）与日志（文件 ≠ journald）：

```bash
./tools/bh/bh.sh install [--no-load]   # 写 ~/Library/LaunchAgents/com.baihua.{server,webui}.plist
bh build                              # 自动 -r osx-arm64（Intel 为 osx-x64），否则会产出 Linux 可执行文件
bh start                              # 拉起后等 /health 与 / 真正可用（BAIHUA_START_TIMEOUT，默认 60s）
bh stop                               # bootout + 等端口释放（≤15s）再返回
bh status [--json] / bh doctor [--json]
bh logs server 100 [-f]               # ~/.baihua/logs/server.log
bh backup ~/backup && bh restore <tar.gz> -y   # 备份排除 bin/；恢复会自动重建 wrapper，产物需 bh build
```

- 没有 `bh lan` / `bh autostart`：这两个是 Windows 专有，macOS 上明确报错（退出码 2）并给替代做法
  （登录自启 = plist `RunAtLoad`；:80 入口 = `bh proxy install` 或路由器端口映射）
- GUI/DSH 不读 shell profile：`bh install` 会写 `~/.baihua/config/repo`，定位器优先读它
- **变量后接中文必须写 `${var}`**：macOS 自带 bash 3.2 在 UTF-8 locale 下会吞字节
  （`scripts/verify-bh-macos.sh` 会扫这条）
- 细节：`docs/MACOS_NATIVE.md`
