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

### 5.1 `bh start` 不等待健康就绪（Linux）——建议修

`tools/bh/linux/native/bh.sh` 的 `service_cmd` 在 `systemctl start` 成功后直接打 `[start] start 完成：...` 返回，**没有轮询**。mac 版会等并打 `[start] server: ready（http://127.0.0.1:8788/health）`，Windows 有 `port not ready in 60s`。

实证：L3 回滚后 `bh start` 退出码 **0**，2 秒后 `curl 8788/health` = **000**（.NET 启动 + 37.5 MB SQLite 初始化尚未完成）；再等几秒才 200。

影响：人看到「start 完成」就去刷新页面，会撞上连接拒绝；脚本里 `bh start && curl` 会误判。

建议：start 分支后加与 mac 同款的等待——对每个启动的服务轮询（server 用 `/health`、webui 用 `/`），最多 60s，全部就绪才报成功，超时给出具体是哪个服务、去哪看日志。

### 5.2 `bh build` 会先停服务（与注释表述不符）

Linux 版同样在切换产物前 `systemctl stop`（日志 `[build] 停止 server（切换产物前释放运行位置）`），失败回滚后也不自动拉起。脚本头部关于「全程不碰正在运行的服务」的说法只适用于 publish 阶段。

### 5.3 环境侧观察（与本次改动无关）

`systemctl --user` 是 degraded：`ovms-gpu.service` failed（OpenVINO Model Server）。baihua 走系统级单元，不受影响。
