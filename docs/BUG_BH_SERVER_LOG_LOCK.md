# BUG：bh build-restart 后 server.log 被占用，:8788 起不来（已修复）

> 状态：**已修复**（2026-11-30）。修复落在 `tools/bh/win/native/bh.ps1`（启动器 v3 + 日志预检/轮换/改道 + 失败可视化）。
> 发现：2026-11-30 17:40–17:47　修复验证：2026-11-30 18:12–18:25（Windows PowerShell 5.1）
> 环境：Windows native 部署，仓库 `C:\Users\lumin\src\baihua`，产物 `out\native\`。

## 1. 现象

执行 `bh build-restart`：

- `[build] done` 正常，server/webui 产物都生成成功；
- `[server] started (silent, scheduled task)` 打印了，但 `[start] waiting for health` 报 `警告: [server] port 8788 not ready in 60s`；
- `bh status` 显示 `server port=8788 stopped`，webui/ovms/open-webui 正常；
- 服务端日志 `out\native\logs\server.log` **不再增长**（最后修改时间停在重启前），`server.log.err` 无新错误。

## 2. 关键证据（现象期采集）

1. **日志文件被独占锁**：`[IO.File]::Open($p,'Open','ReadWrite','None')` 抛
   `The process cannot access the file ... being used by another process`；Git Bash 下
   `: > server.log`、`mv server.log ...` 均 `Device or resource busy`。
2. **文件异常巨大**：194 MB（186 MiB），最后写入停在 17:40。
3. **不是 server 进程自己占用**：查不到 `bh-server.exe`，8788 无 LISTENING，`bh stop` 后锁依旧；
   换备用日志起的 server 被停掉后，原 `server.log` 仍锁着。
4. **二进制与配置正常**：在产物目录前台直接跑 `bh-server.exe --urls http://127.0.0.1:8788` 1 秒即可监听；
   而手工执行 `start-server.cmd` 报 `The process cannot access the file ...` —— 追加重定向那一步失败。
5. 排查期候选曾怀疑 `MsMpEng.exe`（Defender）/`SearchIndexer.exe`/`conhost.exe`；**结论是否定的**（见 §3）。

## 3. 根因（已确认）

**锁的持有者**：`Restart Manager`（`rstrtmgr.dll`）查询 `server.log` 返回 4 个进程：

```
Python(pid 33716), Python(pid 21100), Python(pid 7136), Python(pid 33848)
```

即 17:30:44 由 ComfyUI 启动脚本拉起的 main.py / loopback-relay.py（父进程 31912 已退出，成为孤儿进程）。

**它们为什么会持有 server.log —— 句柄继承链**：

1. `start-server.cmd` 用 cmd 的重定向启动服务：`bh-server.exe >> server.log 2>> server.log.err`。
   cmd 必须以**可继承**句柄打开日志（否则子进程拿不到 stdout），且共享模式是「只允许别的进程读」。
2. 服务进程继承了这份句柄（自己的 stdout/stderr 就是它）。
3. 服务的**子孙进程**继续继承：`ComfyStudioService.SpawnAsync`（`services/Baihua.Core/Services/ComfyStudioService.cs`）
   以 `pwsh -File start-comfy-ov.ps1` 拉起脚本，脚本再 `Start-Process python`；`Process.Start`
   在需要重定向时会 `bInheritHandles=TRUE`，于是 python 也拿到一份 server.log 的拷贝
   —— 即使 python 自己的 stdout 已被重定向到它自己的日志，句柄表里那份拷贝仍在。
4. 服务被强杀（`Stop-Process -Force` / 前台 `timeout` 强杀）后，**python 还活着**，server.log 始终挂着
   一个「写 + 只共享读」的句柄 → 下一次 `>>` 追加失败。

**为什么 bh 只看到 "not ready in 60s"**：追加失败发生在 cmd.exe 内，错误写到 cmd 自己的 stderr
（被 `bh-launch.exe` 连带吞掉），服务进程根本没被创建；健康检查只看到端口没开，于是空等 60 秒。

**为什么 194 MB 会放大问题**：单文件百兆级让杀软扫描/打开/改名都变慢，也让"轮换/复制"这类补救更痛；
而日志增长快是因为 EF Core 的 SQL 逐条打印（`Microsoft.EntityFrameworkCore` 现已在
`services/Baihua.Server/Program.cs` + `appsettings.json` 过滤到 `Warning`，194 MB 是历史构建累积的）。

> 关于"是不是 Defender / SearchIndexer 持有"：不是。它们打开文件用的是读写共享，不会挡住追加；
> Restart Manager 的结果明确指向 4 个 python。`openfiles /query` 无输出是因为"维护对象列表"默认未启用。

## 4. 为什么强杀后会残留（回答原问题 2）

内核会在进程退出时关闭**它自己的**句柄，所以"死进程的句柄残留"这个直觉不成立。
残留的是**活着但被遗忘的子孙进程**持有的**继承拷贝**：`bh stop` / `Stop-Process -Force` 只杀服务本身，
ComfyUI 的 python 还是独立进程，日志因此一直被占住，直到它们退出。
与 `schtasks /run` 后 800ms 就 `/delete` 无关：删除任务不会杀正在运行的实例（这正是"任务持有服务"的设计），
更不会造成句柄残留。

## 5. 修复（全部落在 bh CLI，可随仓库升级）

1. **日志不再由 cmd 打开**：`bh-launch.exe` 增加 `--log <exe> <log> <errlog> [dir]` 模式（launcher v3）。
   它自己用 `FileShare.ReadWrite | FileShare.Delete` 打开日志，再用 `CreateProcess` +
   `STARTF_USESTDHANDLES` 把句柄交给服务进程当 stdout/stderr。
   - 句柄即使仍被子孙继承，后续**追加 / 改名 / 删除都不再被共享冲突挡住**（这是根治点）；
   - 保留原语义：同步等待子进程退出（任务因此继续持有服务）、`CREATE_NO_WINDOW` 无窗口、退出码原样返回；
   - 带版本号的文件名（`bh-launch-v3.exe`）：服务在跑时旧 exe 被占用无法原地覆盖，换名才不会升级失败；
     尽力再维护一份不带版本号的 `bh-launch.exe` 供旧脚本/快捷方式使用。
2. **启动前预检 + 轮换 + 改道**（`Initialize-ServiceLog`）：
   - **优先复用 active 日志**：预检对象是 `logs\active-<svc>.txt` 指向的文件（没有/失效才是默认 `<svc>.log`）；
     改道后后续启动继续写同一个文件，不再每次重启生成一个新时间戳日志；
   - 日志 ≥ 64 MB（`BAIHUA_LOG_ROTATE_MB` 可调）先轮换为 `<svc>.<yyyyMMdd-HHmmss>.log`，保留最近 5 份；
   - 预检"能不能以宽松共享追加"，能写才启动；
   - 被占用时用 Restart Manager 报出占用者（pid + 进程名），并再试一次改名；
   - 仍然不行就改道 `<svc>-<时间戳>.log`，把生效路径写进 `logs\active-<svc>.txt`（`bh logs` 自动读它）。
     想回到默认文件名：删掉 `active-<svc>.txt` 并确保 `<svc>.log` 可写，下次启动即回默认。
3. **失败不再空等**：`Start-One` 启动后最多 15s 自证；进程**根本没起来**就当场打印诊断
   （日志占用者、`start-<svc>.cmd` 路径、`*.log.err` 末尾）；进程在、只是冷启动则继续走原有 60s 健康检查。
4. **把这类错误暴露到 `bh status` / `bh doctor`**：
   - `bh status`：服务 stopped 时若日志被占用，直接打印「日志被占用：…（Python(pid …)）」+ 处理建议；
   - `bh doctor`：新增「日志 <svc>」检查 —— 服务没跑且被占用 = fail；被旧句柄占着且长时间没写入 = warn；
     服务在跑且持续写入 = ok；≥ 轮换阈值 = warn；
   - 占用者定位用 Windows Restart Manager（`RmRegisterResources` / `RmGetList`），
     **不需要管理员、不需要 handle.exe / openfiles / ETW**，PS 5.1 可直接跑。

## 6. 验证（2026-11-30，Windows PowerShell 5.1 / native 产物）

- 启动器 `--log`：中文 UTF-8 落盘正确且带 BOM；子进程运行期间外部可 `ReadWrite|Delete` 打开、
  可改名（旧 cmd 句柄做不到）、退出码原样返回；`cmd` 与 `--ps1` 两种旧模式回归通过。
- 被占用的日志：自动改道 `server-<时间戳>.log` 并更新 `active-server.txt`，`Start-One` 返回 true。
- 假服务（TcpListener:18788）跑完整 `Start-One`：新生成的 `start-server.cmd` 调用
  `bh-launch-v3.exe --log …`，日志中文正常；把默认日志用「只读共享」句柄锁住后，
  `Start-One` 打印占用者并改道，服务照常起来；测试后无残留计划任务。
- 真实现场：`bh doctor` 报
  `[WARN] 日志 server — 被旧句柄占用（Python(pid 33716), Python(pid 21100), Python(pid 7136), Python(pid 33848)），已 35 分钟没写入`，
  `bh status` 无回归（server 当前是手工用 `start-server-alt.cmd` 起的）。

## 7. 遗留与后续

- 现场那个 194 MB 的 `server.log` 仍被 4 个 ComfyUI python 占着（它们还在跑）。等它们退出（或 `bh stop`
  里停掉 ComfyUI）后删掉即可；因为预检优先复用 active 日志，日常启动/重启不再碰这个旧文件，也不会被它挡住。
- 2026-11-30 18:29 已用 `bh build-restart` 回到 bh 托管。因当时旧 `server.log` 仍被占，生效日志是改道文件
  （以 `active-server.txt` 为准，当前为 `server-20261130-183026.log`）；改成优先复用 active 后，
  连续两次 `bh restart` 都写同一个文件，没有再生成新改道日志。
- 反向方案（**未采用**）：在服务进程内把 stdout/stderr 句柄设为不可继承，可让子孙拿不到句柄；
  但这样"没有自行重定向 stdout 的子进程"会失去输出，收益不抵风险。CLI 侧用"宽松共享"解耦已经足够。
- 未做：`bh doctor --fix` 自动清理轮换旧文件（当前由 `bh start` 自动轮换）。

## 8. 相关文件

| 路径 | 作用 / 本次变化 |
|---|---|
| `tools/bh/win/native/bh.ps1` | 启动器 v3（`--log`）；`Initialize-ServiceLog` / `Rotate-LogFile` / `Get-LogLockers` / `Test-LogAppendable` / `Get-ActiveLogPath`；`Start-One` 预检 + 快速自证；`Show-Logs` / `Show-Status` / `Invoke-DoctorChecks` 接入 |
| `out/native/logs/start-<svc>.cmd` | 现在调用 `bh-launch-v3.exe --log …`（启动器编译不出来时才退回 `>>`） |
| `out/native/logs/active-<svc>.txt` | 新增：当前生效日志路径，`bh logs`/`status`/`doctor` 都读它 |
| `out/native/logs/<svc>.<时间戳>.log` | 轮换产物（默认保留 5 份） |
| `services/Baihua.Core/Services/ComfyStudioService.cs` | 泄漏链的中间环节（`pwsh` → `Start-Process python`），本次未改 |
| `services/Baihua.Server/Program.cs` | 日志 provider/级别（EF Core 已过滤到 Warning），本次未改 |
