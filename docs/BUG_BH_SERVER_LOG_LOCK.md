# BUG：bh build-restart 后 server.log 被未知句柄占用，导致 :8788 无法启动

> 状态：未解决（已绕过，服务可运行）  
> 发现时间：2026-11-30 17:40–17:47  
> 影响：`bh build-restart` / `bh start server` 编译成功但后端起不来，`bh status` 显示 server stopped，健康检查报 `port 8788 not ready in 60s`。  
> 环境：Windows native 部署，仓库 `C:\Users\lumin\src\baihua`，产物 `out\native\`。

## 1. 现象

执行 `bh build-restart`：

- `[build] done` 正常，server/webui 产物都生成成功；
- `[server] started (silent, scheduled task)` 打印了，但 `[start] waiting for health` 报 `警告: [server] port 8788 not ready in 60s`；
- `bh status` 显示 `server port=8788 stopped`，webui/ovms/open-webui 正常；
- 服务端日志文件 `out\native\logs\server.log` **不再增长**（最后修改时间停在重启前），`server.log.err` 无新错误。

## 2. 关键证据

1. **日志文件被独占锁**：
   ```powershell
   $p = "out\native\logs\server.log"
   [System.IO.File]::Open($p,'Open','ReadWrite','None')
   # 抛 IOException: The process cannot access the file ... because it is being used by another process.
   ```
   - Git Bash 下 `: > server.log`、`mv server.log server.log.locked-bak` 均报 `Device or resource busy`；
   - 连续重试 5 次（间隔 500 ms）仍锁定，非瞬时占用。

2. **文件异常巨大**：锁住时 `server.log` 约 **194 MB / 186 MiB**（最后写入停在 17:40）。对比备用日志 `server-alt.log` 几分钟才 448 KB。推测与长时间累积 + 某些扫描/索引型进程持有句柄有关。

3. **不是 server 进程自己占用**：
   - `tasklist` / `Get-CimInstance Win32_Process` 查不到任何 `bh-server.exe`；
   - 8788 端口无 LISTENING；
   - `bh stop server` 后锁依然存在；
   - 用备用日志启动的新 server 进程（PID 2104）被停止后，原 `server.log` 仍锁定 → 锁与当前 server 无关。

4. **句柄持有者定位失败**（这是本 bug 的核心难点）：
   - `Get-Process | ForEach-Object { $_.Modules ... }` 未找到；
   - 按命令行过滤 `bh-server|start-server|server.log` 只匹配到诊断用的 pwsh 自身；
   - 排查时系统中可见的相关候选：`MsMpEng.exe`（Defender）、`SearchIndexer.exe`、`bh-launch.exe`（仅 webui 的）、若干 `conhost.exe`；
   - `openfiles /query` 无输出（子系统未启用或需管理员）。

5. **二进制与配置本身正常**：
   - 在产物目录直接前台运行：
     ```bash
     cd out/native/server && ./bh-server.exe --urls "http://127.0.0.1:8788"
     # [17:43:24 INF] Now listening on: http://0.0.0.0:8788
     ```
     1 秒即监听成功。说明问题在「计划任务 + 日志文件」这一层，不在应用代码。
   - 手工执行 `out\native\logs\start-server.cmd` 报 `The process cannot access the file because it is being used by another process.` —— 直接证实 append 重定向失败。

## 3. 复现步骤（供研究验证）

1. 在 Windows native 百花环境运行 `bh build-restart`；
2. 观察是否出现 `port 8788 not ready in 60s`；
3. 检查日志锁：
   ```powershell
   $p="C:\Users\lumin\src\baihua\out\native\logs\server.log"
   try { $f=[System.IO.File]::Open($p,'Open','ReadWrite','None'); 'unlocked'; $f.Close() } catch { 'locked' }
   ```
4. 对比：换成 `server-alt.log` 的启动脚本是否立刻成功。

注意：本次并非每次重启都复现——最初的 `bh build-restart` 成功过，锁是在一次「前台启动 + timeout 强杀」以及后续重启交替操作中出现的。疑似与进程被强杀后遗留的内核句柄有关。

## 4. 已确认的绕过方案（当前在用）

复制 `out\native\logs\start-server.cmd`，把其中两处 `server.log` 改为 `server-alt.log`，生成 `start-server-alt.cmd`，然后用 bh 的静默启动器拉起：

```powershell
$launcher = "C:\Users\lumin\.baihua\bin\bh-launch.exe"
$cmd      = "C:\Users\lumin\src\baihua\out\native\logs\start-server-alt.cmd"
$dir      = "C:\Users\lumin\src\baihua\out\native\logs"
& $launcher $cmd $dir
```

结果：server 1 秒内起来，`bh status` 显示 `server RUNNING (release, 外部启动)`。副作用是 bh 不再托管该进程（`stop`/`restart` 走端口 PID 仍能停）。

**截至 2026-11-30 17:57**：`server.log` 仍为 LOCKED，四个服务（server/webui/ovms/open-webui）均 RUNNING，server 走备用日志。

## 5. 待研究的问题

请帮忙判断根因并给出**可写进 bh CLI 的稳健修复**（不要只给手工绕过）：

1. **谁持有句柄？** 如何在 Windows 上可靠定位占用 `server.log` 的进程/内核句柄？`handle.exe`/`openfiles`/ETW/Process Explorer 命令行方案哪个可行？是否可能是 `bh-launch.exe` 的子进程继承句柄、`cmd.exe /c` 重定向未关闭，或 Defender/SearchIndexer 的扫描句柄？
2. **为什么强杀后会残留？** 进程被 `Stop-Process -Force` / `timeout` 强杀后，重定向句柄应由内核回收；何种情况下会遗留？是否与计划任务瞬时实例（`schtasks /run` 后 800ms 即 `/delete`）有关？见 `bh.ps1` 的 `Start-One`（约 552–680 行）。
3. **如何根治？**
   - 启动时是否应改用「先轮换日志再启动」（如 `server.log` → 时间戳备份）而不是直接 `>>` append？
   - 是否需要给 server 加日志滚动（Serilog rolling file）替代 cmd 的 `>>` 重定向？194 MB 的单文件是否本身就是诱因？
   - `Start-One` 是否应检测日志可写性并在失败时自动换文件，而不是让健康检查空等 60 秒？
4. **如何避免误判？** 健康检查目前只报 `not ready in 60s`，未把「日志文件不可写」作为明确失败原因。应如何把这类错误暴露到 `bh status` / `bh doctor`？

## 6. 相关文件

| 路径 | 作用 |
|---|---|
| `tools/bh/win/native/bh.ps1` | `Start-One`（约 552–680 行）：生成 `start-<svc>.cmd`、schtasks 静默启动；`Get-BhLauncherExe`（约 483 行） |
| `out/native/logs/start-server.cmd` | bh 生成的启动脚本，用 `>> server.log 2>> server.log.err` 重定向 |
| `out/native/logs/server.log` | 被锁文件（186 MiB） |
| `out/native/logs/server-alt.log` | 绕过方案使用的备用日志 |
| `services/Baihua.Server/appsettings.json` | `Logging` / `OpenObserve` 配置（OpenObserve 由 bh 启动时注入启用） |
| `docs/COMFY_MULTIMODAL.md` | 无关，仅记录同期 ComfyUI 测试背景 |
