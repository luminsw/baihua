# OVMS + podman rootless + Intel 核显：问题定位与解决记录

日期：2026-12-15
状态：**已解决**

## 1. 目标

在本机（Intel UHD 750 核显 / device 0x4c8a / renderD128）用 **podman rootless** 启动 OpenVINO Model Server，加载本地模型 `Qwen3-VL-4B-Instruct-int4-ov`，模型名 `qwen3-vl-4b`，暴露 `http://127.0.0.1:8000/v1`。

最终状态：

- 容器 `ovms-gpu`：podman rootless，由 **Quadlet**（systemd 用户单元）管理并开机自启；
- 镜像：`docker.io/openvino/model_server:latest-gpu`；
- 模型：`/home/lumin/.baihua/models/Qwen3-VL-4B-Instruct-int4-ov` → 容器内 `/models:ro`；
- GPU：挂载整个 `/dev/dri`，`--userns=keep-id --user 1000:1000 --group-add keep-groups`；
- `curl http://127.0.0.1:8000/v1/models` 返回 `qwen3-vl-4b`；
- 实际推理验证（GPU 加载后）：
  `POST /v1/chat/completions`（`model=qwen3-vl-4b`）返回 `1+1等于2。`（约 6s）；
- `k3s` 已 `systemctl disable --now`，旧数据保留在 `/opt/baihua/`。

## 2. 根因（核心矛盾）

**8000 端口的流量在到达 podman 之前，被 k3s 的 CNI hostPort DNAT 改道给了旧的 k3s OVMS。**

旧 k3s 留下了：

- Deployment `baihua/bh-openvino`：`qwen2.5-vl-7b`，`--rest_port=8000`；
- Service `baihua/bh-openvino`（LoadBalancer，port 8000/9000）；
- svclb DaemonSet `kube-system/svclb-bh-openvino-930af01c` 声明了 `hostPort: 8000/9000`。

k3s 的 CNI portmap 因此安装了如下 iptables nat 规则（同时挂在 **PREROUTING 和 OUTPUT**，所以包括 `127.0.0.1` 在内的流量全部命中）：

```text
-A PREROUTING -m addrtype --dst-type LOCAL -j CNI-HOSTPORT-DNAT
-A OUTPUT     -m addrtype --dst-type LOCAL -j CNI-HOSTPORT-DNAT
-A CNI-HOSTPORT-DNAT -p tcp --dport 8000,9000 -j CNI-DN-2673...
CNI-DN-2673... tcp dpt:8000 -> DNAT to 10.42.0.50:8000   # svclb pod
# 再由 svclb 转发到旧 OVMS pod 10.42.0.49:8000（qwen2.5-vl-7b）
```

podman 的 `rootlessport` 确实成功监听了 `0.0.0.0:8000`（`ss` 能看到），但 NAT 在 OUTPUT 链上先命中，流量根本没走到本地 socket。这就是此前“容器日志正常、nsenter 能看到新模型，但宿主 curl 始终返回 qwen2.5-vl-7b”的原因。

### 直接证据

```bash
# 1) 进入容器网络命名空间（不受宿主 iptables 影响）
sudo nsenter -t $(podman inspect -f '{{.State.Pid}}' ovms-gpu) -n \
  curl -s http://127.0.0.1:8000/v1/models
# => {"data":[{"id":"qwen3-vl-4b", ...}]}

# 2) 宿主机
curl -s http://127.0.0.1:8000/v1/models
# => {"data":[{"id":"qwen2.5-vl-7b", ...}]}   # 被 DNAT 到旧 k3s OVMS

# 3) 规则与计数
sudo iptables -t nat -L CNI-HOSTPORT-DNAT -n -v
sudo iptables -t nat -L CNI-DN-2673ef559d78cabd1815b -n -v
# CNI-DN-...  tcp dpt:8000 -> DNAT 10.42.0.50:8000（有丢包/命中计数）
```

### 顺带纠正文档里的两个误判

1. **`created` 每次变化不是容器在重启**。OVMS `/v1/models` 的 `created` 是每次请求时的当前 epoch 时间：
   `1797344704` 正好对应查询时刻 `2026-12-15 22:25:04`。
2. **GPU 权限早已修好**。容器日志显示 `Available devices for Open VINO: CPU, GPU`、`qwen3-vl-4b state changed to: AVAILABLE`，且 `restarts=0`。之前只挂 renderD128 / 只加 `--group-add 990` 才会失败；rootless 下必须挂整个 `/dev/dri`，并配合 `--userns=keep-id --user 1000:1000 --group-add keep-groups`（`--group-add 990` 会被映射成 subgid，无效）。

另外，**8080 也存在同样的 k3s svclb 劫持**：`svclb-bh-open-webui` 的 `hostPort: 8080` 把流量 DNAT 到 `10.42.0.48:8080`（旧 k3s Open WebUI 0.13.4），而 podman 的 `bh-open-webui` 当时处于 Exited。迁移 Open WebUI 时一并处理掉了。

## 3. 本次执行的修复

1. 移除 k3s 旧 OVMS（保留数据/PVC）：
   ```bash
   sudo k3s kubectl -n baihua scale deploy/bh-openvino --replicas=0
   sudo k3s kubectl -n baihua delete svc/bh-openvino
   ```
   svclb pod 与 8000/9000 的 CNI DNAT 规则随之消失；`curl 127.0.0.1:8000/v1/models` 返回 `qwen3-vl-4b`，GPU 推理正常。

2. Open WebUI 从 k3s 迁到 podman（数据保留）：
   - k3s 侧 `scale deploy/bh-open-webui --replicas=0` 并 `delete svc/bh-open-webui`，释放 8080；
   - 旧 k3s 数据在 `/opt/baihua/open-webui-data`（`user=1, chat=2`），整体复制到 podman 卷
     `bh-openwebui-data`（`/home/lumin/.local/share/containers/storage/volumes/bh-openwebui-data/_data`），
     并 `chown -R lumin:lumin`；
   - `bh open-webui start` 重建容器（镜像固定 `ghcr.io/open-webui/open-webui:v0.13.5`，数据卷挂载不变）；
   - 验证 `curl http://127.0.0.1:8080/health` → `{"status":true}`，`<title>Open WebUI</title>`，迁移后用户/聊天数仍为 1/2。
   - 注意：`bh open-webui` 的标准配置是 `WEBUI_AUTH=false`（k3s 旧实例为 `true`）；用户与聊天数据都在，若要恢复登录鉴权需自行调整容器环境变量。

3. k3s 退役：
   ```bash
   sudo systemctl disable --now k3s
   ```
   所有百花 workload 均已 scale 0；`/opt/baihua/` 下的数据库/模型/OpenWebUI 数据与 PV/PVC 保留，未删除。
   `systemctl is-active k3s` = inactive，`is-enabled` = disabled；宿主 8000/8080 仅由 rootlessport 监听。

4. OVMS 改由 Quadlet 管理：
   - 文件：`~/.config/containers/systemd/ovms-gpu.container`
   - 生成的 systemd 用户单元：`ovms-gpu.service`，`[Install] WantedBy=default.target`
     （Quadlet 生成器自动在 `generator/default.target.wants/` 建链接，适合开机自启）；
   - 已处理一个坑：Quadlet 的设备键是 **`AddDevice=`**，写成 `Device=` 会让生成器直接跳过该文件，
     表现为 `systemctl --user cat ovms-gpu.service` 报 `No files found`。可用
     `podman quadlet --user --dryrun -v`（或 `/usr/libexec/podman/quadlet --user --dryrun -v`）排查；
   - 同时为 bh 管理的 `bh-open-webui` / `bh-openobserve` 启用了用户级
     `systemctl --user enable podman-restart.service`（两者仍是 `--restart always`，由 bh lib 管理）。

   当前 unit 内容：

   ```ini
   [Unit]
   Description=OpenVINO Model Server (Qwen3-VL-4B on Intel iGPU)
   Wants=network-online.target
   After=network-online.target

   [Container]
   ContainerName=ovms-gpu
   Image=docker.io/openvino/model_server:latest-gpu
   Network=bh-net
   PublishPort=8000:8000
   UserNS=keep-id
   User=1000:1000
   GroupAdd=keep-groups
   AddDevice=/dev/dri:/dev/dri
   Volume=/home/lumin/.baihua/models/Qwen3-VL-4B-Instruct-int4-ov:/models:ro,Z
   Exec=--model_path /models --model_name qwen3-vl-4b --task text_generation --pipeline_type VLM_CB --target_device GPU --rest_port 8000

   [Service]
   Restart=always
   TimeoutStartSec=300

   [Install]
   WantedBy=default.target
   ```

   `/home/lumin/bh-ovms-start.sh` 已改为只做 `systemctl --user start ovms-gpu.service` + 等待就绪，
   不再直接 `podman run/rm`，避免与 Quadlet 管理的同名容器和 8000 端口冲突。

## 4. 后续注意

- `loginctl show-user lumin` 的 `Linger=yes` 已开启，rootless 容器开机自启依赖它。
- 不要再把 k3s 的 `bh-openvino` / `bh-open-webui` Service 以 LoadBalancer 形态拉起来：
  它们的 svclb `hostPort` 会重新用 CNI DNAT 劫持 8000/8080，且 `ss` 看不出异常。
- 排障时优先用 `sudo iptables-save -t nat | grep -E '8000|8080'` 或
  `sudo iptables -t nat -L CNI-HOSTPORT-DNAT -n -v` 检查 hostPort DNAT，
  不要只看 `ss` 的监听地址。
- `bh open-webui` 目前通过 host gateway `host.containers.internal:8788/mg/ai/v1` 连百花网关；
  OVMS 在 `bh-net` 内也可用 `http://ovms-gpu:8000/v1` 访问。
