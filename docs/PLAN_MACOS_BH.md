# macOS bh 支持 · 后续计划

> 起草于 2026-12-04，基线 commit `781b544`（main）。本文件是**交接计划**，不是已完成记录；
> 已完成部分见 `docs/MACOS_NATIVE.md` 的「验证记录」。

## 0. 背景

百花原先只有 Windows（`bh.ps1`，native）与 Linux（`systemd`，`linux/native/bh.sh`）两种形态。
2026-12-04 增加了 macOS 形态：`tools/bh/mac/native/bh.sh`（launchd + SQLite），`tools/bh/bh.sh`
按 `uname -s` 自动分发。本机（macOS 27.2.1 / arm64）已跑通 build/start/status/doctor 主链路。

## 1. 当前状态（已完成）

- [x] `.NET SDK 10.0.404` 装到 `~/.dotnet`，`~/.zprofile` 已导出 `DOTNET_ROOT` / `PATH`
- [x] `tools/bh/mac/native/bh.sh`：install/build/deploy/start/stop/restart/status(--json)/logs/doctor/
      backup/restore/dashboard/update/uninstall/db-migrate/proxy
- [x] `tools/bh/bh.sh` 平台分发（顺带去掉 macOS 不支持的 `readlink -f`）
- [x] 两个坑已修：Release 写死 `linux-x64` RID → 显式 `-r osx-arm64`；launchd 无 `DOTNET_ROOT` → wrapper/plist 补齐
- [x] `AGENTS.md` 环境边界改为三种；`tools/bh/README.md` 加 macOS 小节；`docs/MACOS_NATIVE.md` 新增
- [x] 实测：status `ready 2/2`、health=1、doctor 全绿、restart pid 变更、stop/start 往返、dashboard 取到 cli-token

**未提交**（新工作区第一件事就是提交）：

```
 M AGENTS.md
 M tools/bh/README.md
 M tools/bh/bh.sh
?? docs/MACOS_NATIVE.md
?? tools/bh/mac/
```

建议两笔：`feat(bh): macOS 原生 launchd 支持` + `docs(bh): 更新平台边界与 macOS 部署说明`。

## 2. 待办

### A. 提交与基线

- [ ] 按上面两笔提交，确认 `git status` 干净
- [ ] 确认 `bh` 服务在这两笔提交后仍能 `bh restart` 正常（重启时 git dirty 会影响 `status --json` 的 `dirty` 字段，属正常）

### B. 未验证的命令（按风险排序）

- [ ] `bh backup` / `bh restore` 真实演练：`bh stop` → `bh backup /tmp/bh-bak` → 改坏一个文件 →
      `bh restore /tmp/bh-bak/*.tar.gz -y` → `bh start` → 验证 DB 行数与 `integrity_check=ok`
      验收：`*.sha256` 校验通过；旧目录以 `.pre-restore-<时间>` 保留
- [ ] `bh update`：在干净工作区执行，确认 `git pull --ff-only` + build + start 全链
- [ ] `bh install --no-load`：确认只写 plist 不启动（`launchctl print` 应报 not found）
- [ ] `bh uninstall`：确认 `launchctl bootout` + 删 plist + 删 `~/.local/bin/bh`，数据保留；
      `--purge` 只在一次性测试数据上试（会 `rm -rf ~/.baihua`）
- [ ] `bh proxy install`：先 `brew install nginx`，确认 `$(brew --prefix)/etc/nginx/servers/baihua.conf`
      生成、`nginx -t` 通过、`:80` 反代 5177/8788 正常；失败时确认回滚路径（删该 conf 即可）

### C. 可靠性

- [ ] **启动竞态**：`bh start` 目前 server/webui 同时 bootstrap，webui 可能先就绪却连不上 server。
      计划：webui 的 wrapper 里轮询 `127.0.0.1:8788/health`（超时 ≤30s）再 exec；或给 webui 加
      `KeepAlive` 重试并接受首次失败。验收：连续 5 次 `bh stop && bh start`，webui 首轮即 200/302
- [ ] **崩溃自愈**：`kill -9` 两个进程，确认 launchd（`KeepAlive.SuccessfulExit=false`）在
      `ThrottleInterval=5` 后拉起；`bh status --json` 的 `restarts` 应递增
- [ ] **日志轮换**：`BAIHUA_LOG_ROTATE_MB=1 bh start` 后灌日志，确认生成 `<svc>.<时间戳>.log` 且只留 5 份
- [ ] **登录自启**：注销再登录（或重启），确认两个 LaunchAgent 自动 running，health 正常

### D. 兼容性

- [ ] **bash 3.2**：本机 `/bin/bash` 是 3.2.57，当前脚本已按 3.2 语法写（无关联数组/无 `${x,,}`），
      但只跑过 help/status/doctor；补跑 build/install/logs/dashboard 各一次
- [ ] **Intel Mac**：`osx-x64` 分支未验证。至少在 CI 或一台 Intel 机器上 `bh build` + `bh start`
- [ ] **macOS 版本**：本机 27.2.1；`launchctl bootstrap` 需要 10.10+，实际最低建议 14（与 `docs/MACOS_NATIVE.md` 一致），
      在 14/15 上各验一次 `bh install && bh start`
- [ ] **shellcheck**：`brew install shellcheck` 后 `shellcheck -s bash tools/bh/mac/native/bh.sh`，
      处理真实告警（`SC2086` 之类噪声可按需 ignore，但不要全局禁用）

### E. DSH 集成（重要）

- [ ] DSH 的 baihua 插件通过 `bh status --json` / `bh start|stop|restart <svc>` 运维
      （见 `docs/DSH_INTEGRATION.md` §6）。确认 macOS 上这个调用链能定位到 `bh`：
      - DSH 进程的 PATH 是否包含 `~/.local/bin`
      - 定位器依赖 `BAIHUA_REPO`（`bh install` 已写入 `~/.zprofile`，但 GUI 应用不读 zprofile）
      - 计划：在插件侧支持显式配置 `bh` 绝对路径，或让定位器补一条 `~/Developer/baihua` 之外的
        稳定候选路径（例如读 `~/.baihua/config/repo`）
- [ ] 确认 `/dsh-bridge/bh/status-ui` 卡片在 macOS 下显示正常（它就是 `status --json` 的消费者）
- [ ] 比对 macOS 与 Linux 的 `status --json` 字段形状是否完全一致（`cell/updatedAt/git/services[]/summary/database/home`；
      `services[]` 含 `name/ready/replicas/image/age/restarts/phase/imageCommit/upToDate/pid/health`）

### F. 文档补全

- [ ] `AGENTS.md` 的「部署形态」段（第 270 行起）目前只写 Windows/Linux，补一段 macOS（与 Linux 段并列）
- [ ] `docs/DSH_INTEGRATION.md` §6 的「Linux 实现见 …」补上 macOS 实现路径
- [ ] 仓库根 `README.md` 如提到平台支持，同步 `docs/MACOS_NATIVE.md` 链接

### G. 可选增强

- [ ] `bh audit`：macOS 没有 `bh lan`（portproxy）与 `bh autostart`（Startup 快捷方式）；
      可以加两个**明确报错**的占位命令，避免用户误以为不支持
- [ ] `bh doctor --json`：Windows 有 `--json`，mac/linux 都没有；补上更利于 DSH 卡片
- [ ] `scripts/verify-bh-macos.sh`：对标 `scripts/verify-bh-native.ps1`，把 status/doctor/start/stop
      做成可重复的自检脚本
- [ ] 服务依赖：linux 用 `Requires=` 表达 webui→server；macOS 可在 plist 里用
      `KeepAlive` + wrapper 等待实现同等效果（与 C 的第一条合并做）

## 3. 验收标准（DoD）

1. 干净工作区上 `bh install && bh build && bh start && bh status --json && bh doctor` 全绿
2. `bh stop` → `bh start` 连续 5 次，`summary.ready` 每次都是 2/2，`health` 都是 1
3. `bh backup` / `bh restore` 往返后 DB 完整（`integrity_check=ok`，表数 44）
4. `kill -9` 后服务自愈，`bh status --json` 的 `restarts` 递增
5. Intel 与 Apple Silicon 各至少一台跑通 build/start
6. DSH 插件在 macOS 上能调用 `bh status --json` 并显示状态卡片

## 4. 风险与注意

- 项目里 `Baihua.Server.csproj` / `Baihua.Web.csproj` 的 Release RID 是为 Linux 部署包写死的，
  **不要**为了让 macOS 方便就去改它（会破坏 Linux 打包）；继续在 `bh build` 里用 `-r` 覆盖
- launchd 的 `KeepAlive` 与“手动 stop”是冲突的：`bh stop` 必须走 `launchctl bootout`（当前实现如此），
  别改成 `kill`，否则会被立刻拉起
- 数据目录含家庭隐私数据：wrapper/日志/plist 权限保持 0700/0600，备份包不要放进仓库
- 服务日志是追加写，长时间运行注意轮换阈值（默认 64MB）

## 5. 环境事实速查

| 项 | 值 |
|---|---|
| 仓库 | `/Users/yanglumin/Developer/baihua`（origin: `git@github.com:luminsw/baihua.git`） |
| 数据目录 | `~/.baihua`（db/config/logs/bin） |
| 服务标签 | `com.baihua.server` / `com.baihua.webui`（`~/Library/LaunchAgents`） |
| 端口 | 8788（API/health）、5177（WebUI） |
| dotnet | `~/.dotnet` 10.0.404 |
| 常用命令 | `bh status --json`、`bh doctor`、`bh logs server 100`、`bh restart server` |
| 排障 | `launchctl print gui/$(id -u)/com.baihua.server`、`plutil -lint <plist>` |

## 6. 新工作区第一条指令建议

把 workspace 指向 `/Users/yanglumin/Developer/baihua` 后，可以直接说：

> 按 docs/PLAN_MACOS_BH.md 推进：先提交现有改动（两笔），再做 B 组（backup/restore 演练）和 C 组（启动竞态 + 崩溃自愈）。
