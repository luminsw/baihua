# macOS bh 支持 · 后续计划

> 起草于 2026-12-04，基线 commit `781b544`（main）；第二轮推进于 2026-12-04 晚完成。
> 本文件是**交接计划 + 进展记录**；平台细节见 `docs/MACOS_NATIVE.md`（含完整验证记录）。

## 0. 背景

百花原先只有 Windows（`bh.ps1`，native）与 Linux（`systemd`，`linux/native/bh.sh`）两种形态。
2026-12-04 增加了 macOS 形态：`tools/bh/mac/native/bh.sh`（launchd + SQLite），`tools/bh/bh.sh`
按 `uname -s` 自动分发。本机（macOS 27.2.1 / arm64）build/start/status/doctor 主链路已跑通。

## 1. 当前状态（已完成）

- [x] `.NET SDK 10.0.404` 装到 `~/.dotnet`，`~/.zprofile` 已导出 `DOTNET_ROOT` / `PATH`
- [x] `tools/bh/mac/native/bh.sh`：install/build/deploy/start/stop/restart/status(--json)/logs/doctor(--json)/
      backup/restore/dashboard/update/uninstall/db-migrate/proxy
- [x] `tools/bh/bh.sh` 平台分发（顺带去掉 macOS 不支持的 `readlink -f`）
- [x] 两个坑已修：Release 写死 `linux-x64` RID → 显式 `-r osx-arm64`；launchd 无 `DOTNET_ROOT` → wrapper/plist 补齐
- [x] `AGENTS.md` 环境边界改为三种；`tools/bh/README.md` 加 macOS 小节；`docs/MACOS_NATIVE.md` 新增
- [x] 实测：status `ready 2/2`、health=1、doctor 全绿、restart pid 变更、stop/start 往返、dashboard 取到 cli-token

**已提交**：`f650e6e feat(bh): macOS 原生 launchd 支持` + `8f38cfc docs(bh): 更新平台边界与 macOS 部署说明`，
`git status` 干净，提交后 `bh restart` 正常（`dirty=false`）。

## 2. 待办（第二轮结果）

### A. 提交与基线 ✅

- [x] 两笔提交完成，`git status` 干净
- [x] 提交后 `bh restart` 正常；`status --json` 的 `dirty` 为 `false`

### B. 未验证的命令 ✅（除 `bh update` 见下）

- [x] `bh backup` / `bh restore` 真实演练：stop → backup `/tmp/bh-bak` → 注入 `t_drill_damage` 表并删
      `config/server.env` → `restore -y` → 事故表消失、`integrity_check=ok`、43 张用户表（doctor 计 44）、
      `.pre-restore-<时间>` 保留、`shasum -a 256 -c` 通过 → `bh build && bh start` → 2/2 ready。
      **顺手修了一个真 bug**：`bin/<svc>.launch.sh` wrapper 不在备份包里，restore 后必须重建，
      否则 launchd 执行不存在的脚本直接失败 —— 现在 `bh restore` 会自动重新生成。
- [x] `bh install --no-load`：只写 plist，`launchctl print` 报 not found；随后 `bh start` 正常
- [x] `bh uninstall`：删 plist + `~/.local/bin/bh`，数据保留；`bh install && bh start` 后 `integrity_check=ok`
- [ ] `bh update`：需要连远端 `git pull --ff-only`（本机网络到 GitHub 只有 ~10KB/s）。命令链未在真机上跑完整；
      `build` / `install` / `start` 三段已分别验证，且 `update` 现在会在 build 后重写 wrapper/plist
- [x] `bh proxy install`：`brew install nginx`（openssl@4 无 bottle，需源码编译；带 hysteria 代理下载从
      6KB/s 提到 ~600KB/s）→ `bh proxy install` 生成 `$(brew --prefix)/etc/nginx/servers/baihua.conf`，
      nginx `:80` 反代 5177/8788 正常（`/` 302、`/health` 200、`/mg/manifest` 401）。
      **顺带修了两个 macOS 路径 bug**：配置目录要用 `brew --prefix`（不是 `opt/nginx`）、模板里写死的
      `/etc/nginx/server-proxy-headers.conf` 要重写成 brew 路径；并补了与 Linux 一致的
      `Baihua__PublicBaseUrl` 写入 + 重启 server。
      回滚：删 `$(brew --prefix)/etc/nginx/servers/baihua.conf` 后 `brew services restart nginx`

### C. 可靠性 ✅

- [x] **启动竞态**：webui 的 wrapper 先轮询 `127.0.0.1:8788/health`（≤30s）再 exec；`bh start` 自身也等
      `/health` 与 `/` 就绪（`BAIHUA_START_TIMEOUT`，默认 60s，未就绪退出码 1）。
      验收：连续 5 次 `bh stop && bh start` 全部 `server=200 / webui=302`、两单元 `runs` 每次都是 1
- [x] **崩溃自愈**：`kill -9` 两个进程，约 2s 后自动拉起；`status --json` 的 `restarts`（launchd `runs`）1 → 2
- [x] **日志轮换**：`BAIHUA_LOG_ROTATE_MB=1` 连灌 7 轮（每轮 2MB），7/7 `rc=0`，`logs/server.*.log` 稳定 5 份
- [x] **登录自启**：未真实注销；用"bootout 后**先 webui 再 server** 的最坏顺序 bootstrap"模拟登录，
      7s 内 2/2 ready。plist `RunAtLoad` 已确认，真正注销/重启仍建议亲手验一次
- [x] **stop 的端口释放**：`bh stop` 现在等端口释放（≤15s）再返回。bootout 只表示"停止请求已下发"，
      旧进程还在优雅退出时立刻 start 会让新进程 bind 失败、再交给 launchd 5s 节流重试，
      表现为"启动卡很久"（本轮演练里确实遇到，等待端口释放后消除）

### D. 兼容性（部分）

- [x] **bash 3.2**：全部命令都用系统 `/bin/bash` 3.2.57 跑过（help/status/doctor/build/install/logs/dashboard/
      backup/restore/uninstall/start/stop/restart）
- [x] **shellcheck 0.11**（`-S warning`）：`bh.sh` / `locator.sh` / `mac/native/bh.sh` / `verify-bh-macos.sh` 零告警；
      17 条 info 级（`SC2016` 生成脚本文本、`SC2012` 受控文件名）按原样保留，未全局禁用
- [x] **bash 3.2 多字节陷阱**：发现 `/bin/bash` 3.2 在 UTF-8 locale 下 `$var` 紧跟中文会吞字节
      （轻则乱码、重则 unbound variable）；已修好并写进 `verify-bh-macos.sh` 静态扫描 + 文档
- [ ] **Intel Mac**：新增 CI job `bh-macos`（`macos-14` arm64 + `macos-15-intel` x64，含 `bh build` 与
      只读自检；CI 不跑 `bh start`，因为 GitHub runner 无 GUI 会话时 launchd 用户域不可靠）。首次 CI 运行待观察
- [ ] **macOS 版本**：本机 27.2.1；14/15 未验（需要真机）

### E. DSH 集成 ✅

- [x] 定位器补两条稳定通道：`bh install` 写 `$BAIHUA_HOME/config/repo`（GUI/DSH 不读 `~/.zprofile`），
      候选路径加 `~/Developer/baihua`；已用 `env -i`（无 `BAIHUA_REPO`、最小 PATH）验证 `~/.local/bin/bh status` 可用
- [x] `bh status --json` 与 Linux 字段形状完全一致（`verify-bh-macos.sh` 断言 cell/updatedAt/git/services[]/
      summary/database/home 与 services[] 的 11 个字段）；已知差异：`restarts` 取 launchd `runs`（累计启动次数）
- [x] `baihua-dsh-plugin` 已装进 DSH 桌面版 `desktop` profile（`link:` + bundles + `bhCommand` 绝对路径）：
      `/dsh-bridge/status` ok、`/dsh-bridge/bh/status-ui` 返回 `ready 2/2` / `imageCommit = git head`，
      agent 侧 `bh_status` / `bh_logs` 实测可用（安装步骤见 `docs/DSH_INTEGRATION.md` §6「macOS 的安装要点」）
- [x] 显式配置 bh 绝对路径：`~/.dsh/profiles/desktop/cordis.patch.yml` 里
      `bhCommand: ~/.local/bin/bh` + `gitRepo: ~/Developer/baihua`（GUI 进程 PATH 里没有 `~/.local/bin`）
- [ ] 可选插件未装：`baihua-local-ai-dsh-plugin`（注册 `baihua-local` provider，本机无 OVMS/算力池，装了也只能降级）、
      `@deepseek-ai/dsh-mcp-client`（百花 `/mcp` 数据工具）。需要时再装

### F. 文档补全 ✅

- [x] `AGENTS.md` 部署形态补 macOS 段（与 Linux 段并列）
- [x] `docs/DSH_INTEGRATION.md` §6 补 macOS 实现路径与 `config/repo` 定位说明
- [x] 仓库根 `README.md` 加 macOS 启动小节 + `docs/MACOS_NATIVE.md` 链接
- [x] `tools/bh/README.md` 加 macOS 小节与自检命令
- [x] `docs/MACOS_NATIVE.md` 补：启动顺序与就绪判定、备份/恢复、日志轮换、第三个坑（bash 3.2）、
      GUI/DSH 定位、Windows 专有命令、验证记录（两轮）

### G. 可选增强 ✅

- [x] `bh lan` / `bh autostart`：明确报错（退出码 2）+ 替代做法，不再落入"未知命令"
- [x] `bh doctor --json`：输出 `{"cell":"native","ok":bool,"checks":[{"name","status","detail"}]}`
- [x] `scripts/verify-bh-macos.sh`：对标 `verify-bh-native.ps1` 的只读自检，21 项全过
- [x] 服务依赖：wrapper 等 server `/health`（与 C 的第一条合并做了）

## 3. 验收标准（DoD）对照

| # | 标准 | 状态 |
|---|---|---|
| 1 | 干净工作区 `bh install && build && start && status --json && doctor` 全绿 | ✅ |
| 2 | `bh stop` → `bh start` 连续 5 次，`summary.ready` 每次 2/2、health 1 | ✅ |
| 3 | `bh backup`/`restore` 往返后 DB 完整（`integrity_check=ok`，表数 44） | ✅ |
| 4 | `kill -9` 后自愈，`restarts` 递增 | ✅ |
| 5 | Intel 与 Apple Silicon 各至少一台跑通 build/start | ⚠️ arm64 ✅；Intel 由 CI 覆盖（未跑 `start`），真机待验 |
| 6 | DSH 插件在 macOS 上能调 `bh status --json` 并显示状态卡片 | ✅ `baihua-dsh-plugin` 已装并实测 `/dsh-bridge/bh/status-ui` = 2/2、agent 侧 `bh_status`/`bh_logs` 可用 |

## 4. 风险与注意

- 项目里 `Baihua.Server.csproj` / `Baihua.Web.csproj` 的 Release RID 是为 Linux 部署包写死的，
  **不要**为了让 macOS 方便就去改它（会破坏 Linux 打包）；继续在 `bh build` 里用 `-r` 覆盖
- launchd 的 `KeepAlive` 与"手动 stop"是冲突的：`bh stop` 必须走 `launchctl bootout`（当前实现如此），
  别改成 `kill`，否则会被立刻拉起
- **变量后接中文必须写 `${var}`**（bash 3.2 + UTF-8），否则吞字节；`verify-bh-macos.sh` 会扫这条
- 备份包不含 `bin/`：restore 后必须 `bh build`（wrapper 已自动重建，产物没有）
- 数据目录含家庭隐私数据：wrapper/日志/plist 权限保持 0700/0600，备份包不要放进仓库
- 服务日志是追加写，长时间运行注意轮换阈值（默认 64MB，只保留 5 份）

## 5. 环境事实速查

| 项 | 值 |
|---|---|
| 仓库 | `/Users/yanglumin/Developer/baihua`（origin: `git@github.com:luminsw/baihua.git`） |
| 数据目录 | `~/.baihua`（db/config/logs/bin；`config/repo` 是仓库定位标记） |
| 服务标签 | `com.baihua.server` / `com.baihua.webui`（`~/Library/LaunchAgents`） |
| 端口 | 8788（API/health）、5177（WebUI） |
| dotnet | `~/.dotnet` 10.0.404 |
| 局域网入口 | Homebrew nginx：`$(brew --prefix)/etc/nginx/servers/baihua.conf`（`:80` → 5177/8788） |
| 常用命令 | `bh status --json`、`bh doctor [--json]`、`bh logs server 100`、`bh restart server` |
| 自检 | `./scripts/verify-bh-macos.sh`、`shellcheck -s bash -S warning tools/bh/mac/native/bh.sh` |
| 排障 | `launchctl print gui/$(id -u)/com.baihua.server`、`plutil -lint <plist>` |

## 6. 下一轮建议（接手时）

1. 在 Intel 机器（或等 CI `macos-15-intel` 首跑）上 `bh build && bh start`，补 DoD #5
2. 真实注销/重启一次，确认两个 LaunchAgent 自动 running（plist `RunAtLoad` 的最终验收）
3. 需要本机模型/百花数据工具时再装 `baihua-local-ai-dsh-plugin` / `@deepseek-ai/dsh-mcp-client`
