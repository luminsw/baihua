# 第 12 轮 · Linux 真机验证（192.168.3.13）

执行时间：2026-12-16 20:11–20:13。执行方：Windows 本机助手经 SSH（`lumin@192.168.3.13`，密钥免密）。

机器：Ubuntu 26.04.1 LTS，kernel 7.0.0-44-generic，16 核 / 37 GiB，.NET SDK 11.0.101 已装。

## 0. 环境与准备

| 项 | 状态 |
|---|---|
| 仓库 | `/home/lumin/src/mdyj/baihua` —— `~/.baihua/config/repo` 里写的就是它，`bh` 定位器靠这个标记找仓库 |
| 升级前 | HEAD `bbd205e`，**落后远端 62 个提交**，工作区干净 |
| 网络约束 | 机器 `~/.ssh` 只有 `authorized_keys`、没有私钥，`git@github.com` 拉不动；https 可达但没有凭据 |
| 升级方式 | Windows 上 `git bundle create --all`（31.6 MB）→ `scp` 到 `/tmp/baihua.bundle` → 仓库内 `git fetch /tmp/baihua.bundle main` → 确认 `HEAD` 是 `FETCH_HEAD` 的祖先 → `git reset --hard FETCH_HEAD` |
| 结果 | HEAD = `20b7e2b`，与 Windows 一致；987 MB 仓库（含 bin/obj 缓存）原样保留，编译是增量的 |
| 服务形态 | **系统级** systemd（`/etc/systemd/system/baihua-server@.service`，实例 `@lumin`），不是用户实例；`sudo` 免密 |

## 1. L1 · 暂存发布（通过）

做法：后台每 0.3s 采一次 `8788/health` 与 `5177/`，同时 `bh build all`。

| 验收项 | 结果 |
|---|---|
| `bh build all` 退出码 | **0**，墙钟 **32 秒**（代码落后 62 个提交，增量编译） |
| build 期间 8788 是否一直 200 | 只有切换那一下断，**非 200 共 7 次采样，时间跨度 2 秒** |
| 5177 | 非 302 共 2 次（同一秒内） |
| build 结束后服务是否停着 | **是**，日志 `[build] 服务已停止；发布完成后执行 bh start 恢复` |
| `~/.baihua/bin/.next` | 无残留 |
| `.build-commit` | `commit=20b7e2b` = `git rev-parse --short HEAD` |
| `bh start` 后 | 两服务 running，`bh status --json` 两个 `imageCommit=20b7e2b`、`upToDate=true` |

**停服窗口 = 2 秒**（Windows 是 9.6s，mac 是 4s）。

## 2. L2 · `bh status --json` 读产物（通过）

仓库 HEAD 是 `20b7e2b`，把产物标记改成 `deadbee`：

```
"imageCommit":"deadbee"    "upToDate":false
"imageCommit":"20b7e2b"    "upToDate":true     ← webui 未动
```

改回 `20b7e2b` 后两个服务都恢复 `upToDate:true`。标记与 HEAD 不同仍跟着标记走，说明读的是产物。

## 3. L3 · `swap_in` 回滚（通过）

```
BH_SWAP_FAIL=server bh build server     → 退出码 1
[build] 停止 server（切换产物前释放运行位置）
mv: 对 '/home/lumin/.baihua/bin/.next/server' 调用 stat 失败: 没有那个文件或目录
[build] server 切换产物失败，已回滚到上一版本
```

| 验收项 | 结果 |
|---|---|
| 退出码非 0 + 日志写明已回滚 | ✅ |
| 产物 `bh-server` mtime | before = after = `1797423079`，**没被替换** |
| `.next` 内容 | 只剩 `server.injected` |
| 回滚后服务 | 停着（与 mac 一致），需手动 `bh start` |
| 清掉 `.next` 后再正常 build | 退出码 0，start 后 8788=200 |

## 4. L1 第二部分 · `bh deploy`（通过）

`bh deploy` 退出码 0，**墙钟 3 秒**（产物已是最新，publish 增量近乎零；冷构建参考上面的 32s）。

一条命令覆盖了：`build all` → 安装 `~/.local/bin/bh`（自包含定位器）+ `/usr/local/bin/bh` → 追加 `~/.bashrc`、识别 `~/.profile` → 保留已有 `~/.baihua/config/server.env` → 装 systemd 单元（`daemon-reload` + `enable`）→ 建桌面入口 `~/.local/share/applications/baihua.desktop` → `start`。

3 秒后复查：server pid 19299、webui pid 19302、health 双 OK、`server=200` / `webui=302`。

## 5. 发现的问题

### 5.1 `bh start` 不等待健康就绪（**已修**，2026-12-16 20:16）

原问题：`tools/bh/linux/native/bh.sh` 的 `service_action` 在 `systemctl start` 成功后直接打 `[start] start 完成：...` 返回，**没有轮询**。mac 版会等并打 `[start] server: ready（http://127.0.0.1:8788/health）`，Windows 有 `port not ready in 60s`。

实证（修前）：L3 回滚后 `bh start` 退出码 **0**，2 秒后 `curl 8788/health` = **000**（.NET 启动 + 37.5 MB SQLite 初始化尚未完成）；再等几秒才 200。

**修复**：`service_action` 的 start/restart 分支之后加等待，与 mac 版同构——

- 新增 `wait_http()`（每秒探测，最多 `BAIHUA_START_TIMEOUT` 秒，默认 60）与 `health_url_for()`（server → `http://127.0.0.1:8788/health`，webui → `http://127.0.0.1:5177/`）
- 逐个服务轮询，就绪打 `${svc}: ready（${url}）`；超时打 warn 并返回非 0，不谎报成功

**验证（Linux 192.168.3.13 真机）**

| 场景 | 结果 |
|---|---|
| `bash -n` | 通过 |
| `bh start server` | 退出码 0、墙钟 **2s**、`[start] server: ready（http://127.0.0.1:8788/health）`；**返回瞬间立刻 curl = 200**（修前是 000） |
| `BAIHUA_START_TIMEOUT=1 bh restart server` | 退出码 **1**、`server: 1s 内未就绪（…/health）；bh logs server 100 查看`；服务随后仍起来（200） |
| `bh start webui` | `[start] webui: ready（http://127.0.0.1:5177/）` |

### 5.4 `bh stop server` 会连带停掉 webui（**已修**：`Requires` → `Wants`）

原问题：模板 `tools/bh/linux/native/systemd/baihua-webui@.service` 里写了 `Requires=baihua-server@%i.service`。`Requires` 是**双向传播**——停 server 会带走 webui，而 `bh start server` 又带不回来（启动传播是单向的）。实测：`bh stop server` → `bh start server` → 8788 = 200 但 5177 无响应，必须再 `bh start webui`。这与 mac/Windows 不一致（那两端从来就是两个独立进程/plist）。

最初想过「加一句提示」，但那是绕路打补丁——正确做法是让 Linux 的语义也对齐。

**修复**：把 `Requires=` 换成 `Wants=`（`After=` 保留）：

- 启动方向不变：`bh start webui` 仍会把 server 一起拉起来（webui 的 API 就是它）
- 停止方向不再传播：`bh stop server` 只停 server
- 附带的差异：server 启动失败时 webui 仍会尝试启动——与 mac/Windows 相同，它们本来也不管对方死活

**验证（Linux 真机，`bh stop` → `bh install` → `bh start` 之后跑）**

| 场景 | 结果 |
|---|---|
| `bh stop server` | server=000、**webui=302 仍在**（pid 28341），`bh status` 显示 server `inactive/dead`、webui `active/running` |
| `bh start server` | `[start] server: ready（…/health）` |
| `bh stop` 后只 `bh start webui` | webui ready，**server 被 Wants 带起来**，`health: server OK (8788)` |
| `bh start`（全起） | 两个都 `ready` |

三端行为现已一致：`bh stop server` 只停 server。

### 5.2 `bh build` 会先停服务（与注释表述不符）

Linux 版同样在切换产物前 `systemctl stop`（日志 `[build] 停止 server（切换产物前释放运行位置）`），失败回滚后也不自动拉起。脚本头部关于「全程不碰正在运行的服务」的说法只适用于 publish 阶段。

### 5.3 环境侧观察（与本次改动无关）

`systemctl --user` 是 degraded：`ovms-gpu.service` failed（OpenVINO Model Server）。baihua 走系统级单元，不受影响。
