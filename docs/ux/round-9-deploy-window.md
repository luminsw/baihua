# 第 9 轮：macOS `bh deploy` 停服窗口改造

- 日期：2026-12-16
- 代码：`af49fcf`（只改 `tools/bh/mac/native/bh.sh`）
- 机器：Mac mini（Mac18,5 / Apple M6 / 16GB），macOS 27.2.1，`.NET SDK 11`

## 1. 问题

第 8 轮 8.5 实测（`docs/ux/round-8-mac-issues.md`）首次部署停服窗口 23.634s，时间线里约 17s 花在
`dotnet publish` 上，而这 17s 服务是完全停着的。

根因是 `build_services` 的顺序：

1. `unload_service` 停服；
2. `dotnet publish -o "$BIN_DIR/<svc>"` 直接覆盖运行中的可执行文件（所以必须先停）；
3. 由 `bh deploy` 再 `start`。

两个副作用：构建越慢用户越久打不开百花；构建一旦失败，服务已经停了、新版本也没有。

## 2. 改法

- `publish_service` 的输出目录改到暂存区 `$BIN_DIR/.next/<svc>`，运行中的 `$BIN_DIR/<svc>` 不再被覆盖。
- 两个服务都发布成功后，`build_services` 才 `unload`。
- 新增 `swap_in`：`mv live → .old-<svc>`、`mv stage → live`、删 `.old-<svc>`；第二步失败则把 `.old` 移回去再报错，保证磁盘上始终有一套可用产物。
- 启动仍由 `bh deploy` / `bh start` 负责，命令语义没有变化。

## 3. 实测

mac 上用 `python3` 每 50ms 探 `http://127.0.0.1:8788/health`，同期执行 `{ time bh deploy ; }`。

一次完整 `bh deploy`（`touch` 一个 razor 触发 webui 重编）：

| 阶段 | 距停服 |
|---|---|
| 发布 server → `.next/server` | −4.19s（服务仍在线） |
| 发布 webui → `.next/webui` | −1.43s（服务仍在线） |
| 停止 server / webui | 0 |
| 切换完成、发布完成 | +1.14s |
| server ready | +5.66s |
| webui ready | +7.89s |

改前 / 改后同场景对比（同样的增量构建量）：

| 口径 | 改前 | 改后 |
|---|---|---|
| `/health` 中断时长 | 8.4s | **5.44s** |
| 首页（5177）可用 | 10.7s | **7.99s** |

关键变化：**构建耗时不再计入停服窗口**。本轮构建 4.1s 全程服务在线，构建多久就省多久；
第 8 轮那种 17s 构建场景，窗口不会跟着变长（本轮没能复现 17s 量级——全量 `touch` 后构建也只有 4.1s，
所以 23.634s → 5.44s 不能直接相减当收益，只能确认机制上已解耦）。

## 4. 剩余窗口构成

| 段 | 耗时 | 说明 |
|---|---|---|
| `unload` ×2 | 1.14s | launchd bootout 每服务约 0.5s，可并行 |
| 切换后 server 启动到 ready | 4.5s | dotnet 启动 + SQLite/EF 初始化，硬成本 |
| server → webui ready | 2.2s | `service_action start` 串行等待，并行 kickstart 可省 |

用户实际访问 5177（nginx → webui），看到「服务未启动」说明页的时长是到 webui ready 的 7.99s，
不是 5.44s。若继续压缩，优先做 `start` 的并行化（−2.2s），其次 `unload` 并行（−0.5s）。

## 5. 未做

- Windows（`tools/bh/win/native/bh.ps1`）、Linux（`tools/bh/linux/native/bh.sh`）的同构改造未做、未实测。
- 并行 `unload` / 并行 `start` 未做。
- 回滚路径（`swap_in` 第二步失败）只有代码保证，没有构造失败场景实测。
