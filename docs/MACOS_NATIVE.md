# macOS 原生部署（launchd + SQLite）

> 2026-12-04 新增。macOS 与 Linux 只有平台层不同：服务管理由 systemd 换成用户级 launchd，
> 日志由 journald 换成文件，其余（构建、数据目录、SQLite 单库、备份/恢复）共用同一套约定。

## 结构

```
tools/bh/
  bh.sh                  # 平台分发：Darwin → mac/native/bh.sh，Linux → linux/native/bh.sh
  locator.sh             # 自包含定位器（被复制到 ~/.local/bin/bh，仓库移动后仍可用）
  mac/native/bh.sh       # macOS 实现：launchd + SQLite
  linux/native/bh.sh     # Linux 实现：systemd + SQLite
```

服务为两个用户级 LaunchAgent：

| Label | 端口 | 产物 | 日志 |
|---|---|---|---|
| `com.baihua.server` | 8788 | `$BAIHUA_HOME/bin/server/bh-server` | `$BAIHUA_HOME/logs/server.log` |
| `com.baihua.webui` | 5177 | `$BAIHUA_HOME/bin/webui/bh-webui` | `$BAIHUA_HOME/logs/webui.log` |

plist 落在 `~/Library/LaunchAgents/`，`RunAtLoad` 即登录自启，`KeepAlive.SuccessfulExit=false`
让进程异常退出时自动拉起（正常 `bh stop` 不会触发重启）。

## 安装与启动

```bash
# .NET SDK 10（任选其一）
brew install dotnet
# 或无需 sudo：
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0

./tools/bh/bh.sh install    # 写 LaunchAgent + 定位器 ~/.local/bin/bh
bh build                    # 发布两个服务到 ~/.baihua/bin
bh start                    # 启动 server → webui
bh status --json            # DSH 插件消费的状态
bh doctor                   # 体检
```

数据目录 `~/.baihua`（`BAIHUA_HOME` 可覆盖）：

```
db/baihua.db      SQLite 单库（三模块共用）
config/server.env 后端环境变量（BAIHUA_ADMIN_ALLOWED_NETS / Baihua__PublicBaseUrl …）
config/webui.env  WebUI 环境变量
logs/<svc>.log    服务日志
bin/<svc>/        发布产物
```

## 与 Linux 实现的差异

| 能力 | Linux | macOS |
|---|---|---|
| 服务管理 | `systemctl --user` 模板单元 | `launchctl bootstrap/bootout` LaunchAgent |
| 单元文件 | `/etc/systemd/system/baihua-*.service` | `~/Library/LaunchAgents/com.baihua.*.plist` |
| 环境变量文件 | `EnvironmentFile=`（systemd 原生） | 生成 `bin/<svc>.launch.sh` wrapper 后 `source` |
| 日志 | `journalctl -u` | `tail` 日志文件（`bh logs <svc> [n] [-f]`） |
| 端口检查 | `ss -ltn` | `lsof -nP -iTCP:<port> -sTCP:LISTEN` |
| 时间戳/大小 | `stat -c` | `stat -f` |
| 打开浏览器 | `xdg-open` | `open` |
| 登录自启 | `systemctl enable` | plist `RunAtLoad`（`bh autostart` 不需要） |

## 两个 macOS 特有的坑

1. **RID 写死为 linux-x64**：`Baihua.Server.csproj` 在 Release 下把
   `RuntimeIdentifier` 固定成 `linux-x64`（为 Linux 部署包服务）。macOS 上直接
   `dotnet publish` 会产出 Linux 可执行文件，运行时报 `Exec format error`。
   `bh build` 因此显式传 `-r osx-arm64`（Intel 机器为 `osx-x64`）并 `--self-contained false`。
2. **apphost 找不到运行时**：framework-dependent 产物由 launchd 启动时环境里没有 `DOTNET_ROOT`，
   会报 `You must install .NET to run this application`。wrapper 和 plist 都会补
   `DOTNET_ROOT=$HOME/.dotnet`（若该目录存在），也可以用 `config/server.env` 覆盖。

## 故障排查

```bash
bh doctor                       # 先看体检
bh logs server 100              # 服务日志
launchctl print gui/$(id -u)/com.baihua.server   # launchd 视角的状态/退出码
launchctl kickstart -k gui/$(id -u)/com.baihua.server   # 强制重启
plutil -lint ~/Library/LaunchAgents/com.baihua.server.plist
```

日志出现 `You must install .NET` → 确认 `~/.dotnet` 存在，或 `brew install dotnet` 后
`bh install` 重新生成 wrapper/plist。

## 验证记录（2026-12-04，macOS 27.2.1 / arm64）

- `bh build`：server、webui 均发布到 `~/.baihua/bin/{server,webui}`（RID `osx-arm64`）
- `bh start`：两个 LaunchAgent 均 `state = running`，`/health` 200、WebUI `/` 302
- `bh status --json`：`summary.ready = 2/2`，`health = 1`，`imageCommit` 与 `git head` 一致
- `bh doctor`：dotnet SDK 10.0.404、SQLite `integrity_check=ok`、44 张表、`journal=wal`、FTS5 可用
- `bh restart server`：pid 变化且重新 ready；`bh stop`/`bh start` 往返正常
- `bh logs`、`bh dashboard`（CLI token 获取）正常
