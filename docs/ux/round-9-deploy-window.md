# 第 9 轮：macOS `bh deploy` 停服窗口改造

- 日期：2026-12-16
- 代码：`af49fcf`（暂存发布）+ `9df4cbe`（轮询粒度、install_cli 顺序），只改 `tools/bh/mac/native/bh.sh`
- 机器：Mac mini（Mac18,5 / Apple M6 / 16GB），macOS 27.2.1，.NET SDK 11

## 1. 问题

第 8 轮 8.5 实测（`docs/ux/round-8-mac-issues.md`）首次部署停服窗口 23.634s，时间线里约 17s 花在
`dotnet publish` 上，而这 17s 服务是完全停着的。

根因是 `build_services` 的顺序：

1. `unload_service` 停服；
2. `dotnet publish -o "$BIN_DIR/<svc>"` 直接覆盖运行中的可执行文件（所以必须先停）；
3. 由 `bh deploy` 再 `start`。

两个副作用：构建越慢用户越久打不开百花；构建一旦失败，服务已经停了、新版本也没有。

## 2. 改法

`af49fcf`：

- `publish_service` 的输出目录改到暂存区 `$BIN_DIR/.next/<svc>`，运行中的 `$BIN_DIR/<svc>` 不再被覆盖。
- 两个服务都发布成功后，`build_services` 才 `unload`。
- 新增 `swap_in`：`mv live → .old-<svc>`、`mv stage → live`、删 `.old-<svc>`；第二步失败则把 `.old` 移回去再报错，保证磁盘上始终有一套可用产物。
- 启动仍由 `bh deploy` / `bh start` 负责，命令语义没有变化。

`9df4cbe`：

- `unload_service` 原来用 `sleep 1` 轮询端口释放，实测端口 0.1–0.2s 就空了，白等约 0.9s；改为 `sleep 0.1`（上限仍是 15s）。
- `bh deploy` 里 `install_cli` 只刷新 `~/.local/bin/bh` 定位器，不需要服务停着，提前到构建之前（省约 0.4s）。

## 3. 实测

mac 上用 `python3` 每 50ms 探 `http://127.0.0.1:8788/health`，同期执行 `{ time bh deploy ; }`，
每次 `touch` 一个 razor 触发 webui 重编。

`9df4cbe` 的一次完整 `bh deploy`：

| 阶段 | 距停服 |
|---|---|
| 发布 server → `.next/server` | 服务在线 |
| 发布 webui → `.next/webui` | 服务在线 |
| `install_cli` | 服务在线 |
| 停止 server / webui | 0 |
| 服务已停止、切换完成 | +0.36s |
| server ready | +4.88s |
| webui ready | +7.15s |

三个版本同场景对比：

| 版本 | `/health` 中断 | 首页（5177）可用 |
|---|---|---|
| 原实现（停服→publish→start） | 8.4s | 10.7s |
| `af49fcf`（暂存发布） | 5.44s | 7.99s |
| `9df4cbe`（+轮询粒度、install_cli 外移） | **4.84s** | **7.15s** |

关键变化：**构建耗时不再计入停服窗口**。本轮构建全程服务在线，构建多久就省多久；
第 8 轮那种 17s 构建场景，窗口不会跟着变长（本轮没能复现 17s 量级——全量 `touch` 后构建也只有
4.1s，所以 23.634s → 4.84s 不能直接相减当收益，只能确认机制上已解耦）。

## 4. 剩余窗口构成

| 段 | 耗时 | 能否再压 |
|---|---|---|
| 停服 + 切换 | 0.36s | 两个 `bootout` 并行可再省约 0.2s，收益小 |
| 切换后 server 冷启到 ready | 4.5s | 见下 |
| server ready → webui ready | 2.3s | 不是串行等待，是 webui 本身启动更久 |

更正上一版文档的一处错判：这里原来写「`service_action start` 串行等待，并行 kickstart 可省 2.2s」。
实际 `service_action` 是先把所有 `load_service` 跑完，再逐个 `wait_http`，**两个服务本来就同时启动**；
webui 那 2.3s 是它自己冷启更慢，改成并行也省不掉。

冷启的 4.5s / 2.3s 分布：launchd exec + dotnet 运行时初始化约占 3s，应用自身
`Starting` → `Now listening` 在日志里同一秒（<1s）。要再往下压只能动发布形态，例如
`PublishReadyToRun=true`（代价：产物明显变大、构建变慢），本轮未试。

用户实际访问 5177（nginx → webui），看到「服务未启动」说明页的时长是到 webui ready 的 7.15s。

## 5. 未做

- Windows（`tools/bh/win/native/bh.ps1`）、Linux（`tools/bh/linux/native/bh.sh`）的同构改造未做、未实测。
- `PublishReadyToRun` 未试；两个 `bootout` 未并行化。
- `swap_in` 的回滚路径（第二步 mv 失败）只有代码保证，没有构造失败场景实测。
