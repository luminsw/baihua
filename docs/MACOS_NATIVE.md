# macOS 原生部署（launchd + SQLite）

> 2026-12-04 新增。macOS 与 Linux 只有平台层不同：服务管理由 systemd 换成用户级 launchd，
> 日志由 journald 换成文件，其余（构建、数据目录、SQLite 单库、备份/恢复）共用同一套约定。
> 命令名与 `status --json` 输出形状与 Linux 实现保持一致，DSH 插件不需要区分平台。

## 结构

```
tools/bh/
  bh.sh                  # 平台分发：Darwin → mac/native/bh.sh，Linux → linux/native/bh.sh
  locator.sh             # 自包含定位器（被复制到 ~/.local/bin/bh，仓库移动后仍可用）
  mac/native/bh.sh       # macOS 实现：launchd + SQLite
  linux/native/bh.sh     # Linux 实现：systemd + SQLite
scripts/verify-bh-macos.sh  # 只读冒烟自检（对标 Windows 的 verify-bh-native.ps1）
```

服务为两个用户级 LaunchAgent：

| Label | 端口 | 产物 | 日志 |
|---|---|---|---|
| `com.baihua.server` | 8788 | `$BAIHUA_HOME/bin/server/bh-server` | `$BAIHUA_HOME/logs/server.log` |
| `com.baihua.webui` | 5177 | `$BAIHUA_HOME/bin/webui/bh-webui` | `$BAIHUA_HOME/logs/webui.log` |

plist 落在 `~/Library/LaunchAgents/`，`RunAtLoad` 即登录自启，`KeepAlive.SuccessfulExit=false`
让进程异常退出时自动拉起（正常 `bh stop` 走 `launchctl bootout`，不会触发重启）。

## 安装与启动

```bash
# .NET SDK 11（任选其一）
brew install dotnet
# 或无需 sudo：
curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 11.0

./tools/bh/bh.sh install    # 写 LaunchAgent + 定位器 ~/.local/bin/bh（--no-load 只写不加载）
bh build                    # 可单独发布两个服务到 ~/.baihua/bin（自动 -r osx-arm64 / osx-x64）
bh start                    # 启动 server → webui（缺产物时先自动构建），并等到接口真的可用
bh status --json            # DSH 插件消费的状态
bh doctor [--json]          # 体检
```

### 多个 dotnet 安装并存时怎么选

一台开发机常有不止一套 .NET：`~/.dotnet`（`dotnet-install.sh` 装的）、
`/usr/local/share/dotnet`（官方 pkg）、brew 的 `libexec`。**PATH 里第一个不一定带 SDK 11**，
而仓库 TFM 是 `net11.0` —— 只信 `command -v dotnet` 会让 `bh build` 在 publish 阶段翻成
一串 `NETSDK1045: 当前 .NET SDK 不支持面向 .NET 11.0`，并连带 `bh update` 失败。

所以 `bh` 自己解析：按 `BAIHUA_DOTNET_ROOT` → `DOTNET_ROOT` → PATH 上的 `dotnet` →
`/usr/local/share/dotnet` / brew / `~/.dotnet` 的顺序，挑**第一个真有 SDK ≥ 11** 的安装，
把它的 `DOTNET_ROOT`/`PATH` 导出给构建，并写进 `bh install` 生成的 wrapper 与 plist
（启动服务用的是同一个安装，不会出现"构建用 11、运行找 10"）。

`bh doctor` 会同时列出两边：

```
[doctor] ok   dotnet SDK 11.0.101（/usr/local/share/dotnet）
[doctor] info dotnet PATH PATH 上是 10.0.404（/Users/you/.dotnet/dotnet），bh 用上面的安装
```

第二行出现时说明**你 shell 里的 `dotnet` 和 `bh` 用的不是同一个**：`bh build` 没问题，
但手动 `dotnet build` 会走 PATH 那个（可能报 NETSDK1045）。要么把 SDK 11 装进 PATH 那套
（`--install-dir ~/.dotnet`），要么调整 `~/.zprofile` 里的 `DOTNET_ROOT` / `PATH`。
显式指定用：`BAIHUA_DOTNET_ROOT=/usr/local/share/dotnet bh build`。

数据目录 `~/.baihua`（`BAIHUA_HOME` 可覆盖）：

```
db/baihua.db      SQLite 单库（三模块共用）
config/server.env 后端环境变量（BAIHUA_ADMIN_ALLOWED_NETS / Baihua__PublicBaseUrl …）
config/webui.env  WebUI 环境变量
config/repo       仓库根标记（bh install 写入，供 GUI/DSH 下的定位器使用）
logs/<svc>.log    服务日志
bin/<svc>/        发布产物；bin/<svc>.launch.sh 是 launchd 调的 wrapper（bh install 生成）
```

## 启动顺序与就绪判定

launchd 在登录时**同时**拉起两个单元，先后顺序没有保证，所以三层各自兜底：

1. **wrapper 层**：`webui.launch.sh` 会先轮询 `http://127.0.0.1:8788/health`（≤30s）再 `exec`；
   超时也照常启动（页面自身会重试），只在 `webui.log` 留一行 `等待 server:8788 超时`。
2. **CLI 层**：`bh start` / `bh restart` 拉起后轮询 `/health`（server）与 `/`（webui），
   默认 60s（`BAIHUA_START_TIMEOUT`），未就绪时**退出码 1** —— 脚本与 DSH 可以据此判断"真的可用"。
3. **stop 层**：`bh stop` 会等端口释放（≤15s）再返回。bootout 只是"停止请求已下发"，
   进程还在优雅退出时立刻 start，新进程会 bind 失败并交给 launchd 按 `ThrottleInterval=5` 重试，
   表现为"启动卡很久才 ready"。

## 备份与恢复

```bash
bh stop
bh backup /tmp/bh-bak          # tar.gz + .sha256（排除 bin/，产物可重建）
( cd /tmp/bh-bak && shasum -a 256 -c *.sha256 )
bh restore /tmp/bh-bak/*.tar.gz -y   # 旧目录改名 ~/.baihua.pre-restore-<时间> 保留，可回滚
bh build && bh start           # 产物要重新发布
```

恢复时 `bh restore` 会**自动重新生成 `bin/<svc>.launch.sh` wrapper**：wrapper 放在 `bin/` 下、
不在备份包里，不重建的话 launchd 执行一个不存在的脚本会直接失败。产物本身仍需 `bh build`。

实测（2026-12-04，arm64）：`bh stop` → `bh backup /tmp/bh-bak` → `shasum -c` 通过 →
注入一张 `t_drill_damage` 表并删掉 `config/server.env` → `bh restore -y` → 事故表消失、
`config/server.env` 回来、43 张用户表（doctor 计 44 张，含 sqlite 内部表）、`integrity_check=ok`、
`.pre-restore-<时间>` 保留 → `bh build && bh start` 后 `ready 2/2`。

## 日志与轮换

日志由 launchd 的 `StandardOutPath` 追加写同一文件。`bh start` / `bh restart` 前会检查大小：
超过 `BAIHUA_LOG_ROTATE_MB`（默认 64）就改名成 `<svc>.<时间戳>.log`，**只保留最近 5 份**。
轮换只在启动时做（launchd 的 fd 指向旧 inode，重启后才会写新文件）。

## 局域网 :80 入口（Homebrew nginx）

手机/其它设备默认走 `http://<宿主>/`（80 端口），macOS 上用 Homebrew nginx 做反代：

```bash
brew install nginx        # 首次装会比想象中久，见下面第 1 条
bh proxy install          # 写 servers/baihua.conf（:80 → WebUI 5177 / API 8788）
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1/    # 302（WebUI）
```

装的到底是什么：

| 项 | 值 |
|---|---|
| 配置目录 | `$(brew --prefix)/etc/nginx`（**不是** `brew --prefix nginx` 的 opt 路径） |
| 站点文件 | `$(brew --prefix)/etc/nginx/servers/baihua.conf`（由 `docker/nginx/default.conf.template` 渲染） |
| 公共头文件 | 模板里写死的是 `/etc/nginx/server-proxy-headers.conf`，macOS 上由 `bh proxy install` 重写到 brew 前缀 |
| 自启 | `brew services` 注册 `sh.brew.nginx.plist`（登录自启） |
| 入口地址 | `bh proxy install` 写入 `config/server.env`：`Baihua__PublicBaseUrl=http://<局域网IP>`（配对二维码/移动端用），并重启 server 生效 |

四个坑（都已在 `bh proxy install` 里处理，重装/换机时注意别退回去）：

1. **装 nginx 可能很慢**：macOS 27 上 `openssl@4` 没有 bottle，brew 要下源码再编译；GitHub
   release-assets 直连只有 ~6KB/s。先 `proxy_start`，再带着
   `HTTPS_PROXY=http://127.0.0.1:7890` 跑 `brew install nginx`（实测 ~600KB/s，30 秒下完）。
2. **配置写错目录**：必须用 `brew --prefix`（全局前缀），写成 `brew --prefix nginx` 会把配置丢进
   `opt/nginx/etc/nginx/`，而 nginx 实际加载的是 `$(brew --prefix)/etc/nginx/nginx.conf`（内含
   `include servers/*;`）—— 症状是 `nginx -t` 通过、进程在跑，但 `:80` 根本没监听。
3. **模板里的绝对路径**：`default.conf.template` 是给容器写的，include 的是
   `/etc/nginx/server-proxy-headers.conf`；macOS 渲染时必须替换成 brew 前缀下的路径，否则
   `nginx -t` 直接报 `open() "/etc/nginx/server-proxy-headers.conf" failed`。
4. **:80 是否需要 root**：本机（macOS 27.2.1）普通用户可以直接 bind 80，`brew services`（用户级
   LaunchAgent）即可；brew 默认把 nginx 配成 8080 是历史习惯。若某天系统拒绝绑定，改用
   `sudo brew services start nginx` 或 pf 端口转发（都需要一次 sudo）。

验证（本机实测）：

```bash
lsof -nP -iTCP:80 -sTCP:LISTEN                 # nginx *:80
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1/            # 302
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1/health      # 200
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1/mg/manifest # 401（未签名的移动端请求，符合预期）
BAIHUA_DASHBOARD_PRINT_ONLY=1 bh dashboard     # URL 变成 http://<局域网IP>/?cli-token=…，打开返回 200
```

## 可选容器组件（open-webui / openobserve）

2026-12-13 起 macOS 也支持这两个可选组件，运行时用 **OrbStack 提供的 docker CLI**：

```bash
brew install orbstack        # 装好即提供 docker 命令（Apple Silicon 原生）
# 装完首次启动 OrbStack 后，不用重开终端：bh 会主动探测 ~/.orbstack/bin/docker
bh openobserve install       # 指标/日志后端，容器 :5082 → 只绑 127.0.0.1
bh restart server            # 让 server 读到注入的 OpenObserve__Password
bh open-webui install        # AI 对话页，容器 :8080 → 绑 0.0.0.0（局域网可访问）
bh open-webui status         # RUNNING / 启动中 / 未创建
bh open-webui logs 100       # 容器日志
```

> **AI 对话页地址**：WebUI「AI 对话页」给出的地址（默认 `http://<局域网IP>:8080`）
> 现在对局域网设备也有效——open-webui 容器绑 `0.0.0.0:8080`，手机等同一 WiFi 设备可直接打开。
> 代价是 `$WEBUI_AUTH=false`，内网任何人可访问，家庭内网可接受；公网部署请自行加认证/防火墙。
> `bh proxy install` 会把 Homebrew nginx.conf 自带的 `:8080` 欢迎页 server 挪到 `:8090`
> 避让容器（改动前备份为 `nginx.conf.bak-baihua`）；若不通过 bh 配 nginx，请手动避让 8080。

- 共享实现在 `tools/bh/shared/containers.sh`，命令、镜像版本、卷名、端口与 Windows wslc 版一致；
  OrbStack 缺失时仅降级提示，不影响 server/webui。
- `bh openobserve install` 生成 32 位 root 口令写入 `$BAIHUA_HOME/openobserve-password.txt`，
  并同步注入 `$BAIHUA_HOME/config/server.env` 的 `OpenObserve__Password`（launch.sh 的 `set -a; . server.env`
  会加载）。**必须 `bh restart server` 后指标推送才不 401**。
- `ZO_ROOT_USER_*` 只在空卷首启生效，之后改口令需进 UI 或删卷（`bh openobserve stop` 保留卷，数据不丢）。
- 镜像拉取**优先走镜像站**（open-webui 用 `ghcr.nju.edu.cn`，openobserve 用 `docker.m.daocloud.io`），
  失败再回退官方源，成功后 retag 回官方名。国内网络下 ghcr.io/docker.io 直连常被代理拖慢甚至卡死
  （实测 ghcr.io 2.8s/次、镜像站亚秒响应），优先镜像站可靠得多。open-webui 镜像约 5.8GB，首次拉取较慢属正常。
- 容器创建偶发失败（首次拉镜像刚结束时引擎未就绪）会自动重试一次并打印真实报错，不再静默吞掉。
- 国内加速还可在 `~/.orbstack/config/docker.json` 配 `registry-mirrors`（如 daocloud/1ms），
  配完 `orbctl restart -a` 生效。
- **模型来源自动接好**：`bh open-webui install` 会给容器注入
  `OPENAI_API_BASE_URL=http://host.docker.internal:8788/mg/ai/v1`（Podman 下自动换成
  `host.containers.internal`），Open WebUI 的模型下拉直接列出本机 MLX、局域网算力池、云端模型，
  不必手工在「连接」里配。要改连别的 OpenAI 服务用 `BAIHUA_OW_OPENAI_BASE=<含/v1的地址>` 重建。
  **坑**：Open WebUI 0.13 把连接配置持久化在 `webui.db` 的 `config` 表（key/value），
  老卷里存过 `["https://api.openai.com/v1"]` 时，界面会一直显示「暂无可用模型 / 连接 AI 服务后即可开始对话」，
  请求打到 api.openai.com、`dummy` key 401，列表自然为空。
  `ENABLE_PERSISTENT_CONFIG=false` 只能挡住「写回」，挡不住这些**已经存在**的行（且
  `get_openai_runtime_config()` 走 `Config` 层，是否读 DB 取决于该开关的实现细节，跨版本不可依赖）。
  所以 `bh open-webui start` 现在每次都会核对并改写这 4 个键——`openai.api_base_urls`、
  `openai.api_keys`、`rag.openai.api_base_url`、`rag.openai.api_key`——对齐到当前网关，
  值有变化时自动重启容器让内存配置重载；对齐后重复执行不会再重启（幂等）。
  要改连别的 OpenAI 服务用 `BAIHUA_OW_OPENAI_BASE=<含/v1的地址>`、换 key 用
  `BAIHUA_OW_OPENAI_KEY=...`（默认 `dummy`，网关不校验），执行 `bh open-webui start` 即生效。
  只想手工清一次老值：
  ```bash
  docker exec bh-open-webui python -c "import sqlite3;c=sqlite3.connect('/app/backend/data/webui.db');c.execute(\"delete from config where key like 'openai.api_base_urls' or key like 'openai.api_keys'\");c.commit()"
  docker restart bh-open-webui
  ```
  清完别忘 `bh open-webui start`（会按 env 把正确的值补回去）。
- **不进 `bh status --json`**：JSON 契约由 DSH 插件消费，容器组件用独立 `bh open-webui status` 查看。

## Apple Silicon 本地推理（MLX）

Windows 的本地推理走 OVMS（Intel OpenVINO），**Apple Silicon（M 系列）用不了**。
macOS 用 **MLX**（Apple 官方框架，Metal 加速）提供本地模型，通过 `mlx_lm.server`
暴露 OpenAI 兼容接口（`/v1/models` + `/v1/chat/completions`），百花现有 AI provider
体系和模型健康探测可直接复用，无需改动后端。

```bash
bh mlx install               # 装 mlx-lm（venv 隔离）+ 下载模型 + launchd 托管
bh mlx status                # RUNNING / 未安装 / 已安装未运行
bh mlx logs 100              # 看启动与模型下载进度
bh mlx model mlx-community/Qwen3-4B-4bit   # 切换模型（重启生效）
bh mlx stop                  # 停止（venv 与模型缓存保留）
```

- **要求**：macOS arm64 + Python ≥3.11（推荐 3.12：`brew install python@3.12`）。
  用内置/其它 Python 可通过 `BAIHUA_MLX_PYTHON=/path/to/python3` 指定。
  脚本默认取 PATH 里的 `python3`；系统 `/usr/bin/python3` 是 3.9，不满足，需另装。
- **端口**：默认 `:8010`，绑 `0.0.0.0`（局域网可用）。用 `BAIHUA_MLX_PORT` 覆盖。
- **模型**：默认 `mlx-community/Qwen3-4B-4bit`（4bit 量化约 2.5GB，M 系列 16G 统一内存可跑）。
  用 `BAIHUA_MLX_MODEL` 或 `bh mlx model` 改。更大的模型按内存选（32G 可上 8B/14B 4bit）。
- **手启**：launchd 单元 `RunAtLoad=false`、`KeepAlive=false`，登录不会自动拉起本地模型（避免开机即占内存）；
  `bh mlx install` 结束时会启动一次，之后重启/登录后需 `bh mlx start` 手动拉起，`bh mlx stop` 手动停止。
  WebUI「本地模型」页（`/local-models`）的「本地推理服务」卡片也提供启动 / 停止按钮（调 `POST /api/local-models/runtime/{id}/start|stop`）。
  该页的「模型被请求时自动启动本地服务」开关默认**关闭**；显式打开后，算力池/AI 请求命中未运行的 MLX 或 MLX-VLM 才会自动调用运行时启动并等待就绪。
  开启会占用数 GB 统一内存、可能造成卡顿/换页，页面会先提示风险；设置存 `$BAIHUA_HOME/local-runtime-settings.json`，接口为 `GET|POST /api/local-models/runtime/settings`。
- **下载源**：HuggingFace 主站国内常不可达，默认走 `https://hf-mirror.com`；
  用 `BAIHUA_MLX_HF_ENDPOINT` 覆盖。**首次下载模型较慢**（按网速几分钟到十几分钟），
  `bh mlx logs` 可看进度；若安装时没下完，`bh mlx start` 手动拉起后继续下载。
- **思考模式默认关闭（重要）**：Qwen3 是混合思考模型，默认会把推理过程写进 `reasoning`
  字段、正文 `content` 留空——Open WebUI / 百花网关这类标准 OpenAI 客户端会显示**空白回复**。
  脚本启动时统一带 `--chat-template-args '{"enable_thinking":false}'`，让正文直接进 `content`。
  换非 Qwen3 模型（模板不认 `enable_thinking`）时用空值关掉该参数：
  `BAIHUA_MLX_TEMPLATE_ARGS= bh mlx restart`。
- **接入百花**：装好后到 WebUI「AI 配置」新增一个 OpenAI 兼容提供方：
  Base URL 填 `http://127.0.0.1:8010/v1`，模型名填 HuggingFace 仓库名（如 `mlx-community/Qwen3-4B-4bit`），
  Tier 选"本地"。之后「AI 对话页」的模型检测会把它显示为「本机推理」。
  也可直接调接口（服务端本机免鉴权）：
  ```bash
  curl -X POST http://127.0.0.1:8788/api/ai/config/providers -H 'Content-Type: application/json' \
    -d '{"id":"local-mlx","name":"本机 MLX 推理","baseUrl":"http://127.0.0.1:8010/v1","tier":2,
         "isMain":false,"apiKey":"","models":[{"name":"mlx-community/Qwen3-4B-4bit","isMain":false,"category":"chat"}]}'
  ```
- **验证**：`curl -s http://127.0.0.1:8010/v1/models` 应列出模型；
  发一条对话确认 `content` 非空：
  ```bash
  curl -s http://127.0.0.1:8010/v1/chat/completions -H 'Content-Type: application/json' \
    -d '{"messages":[{"role":"user","content":"你好"}],"max_tokens":32}' | grep -o '"content":"[^"]*"'
  ```
- **与算力池的区别**：「AI 对话页」里 Tier2 提供方按地址区分——本机地址显示「本机推理」，
  局域网其它机器的（如 `192.168.x.x` 算力池）显示「局域网算力池」。后者模型可用
  不代表本机在跑推理，页面会明确标注。
- **launchd 不可用时的回退**：个别 mac 的 `gui/<uid>` 域会卡死——`launchctl bootstrap`
  对**任何**新单元都报 `Bootstrap failed: 5: Input/output error`（连 `/bin/sleep` 的最小 plist 也一样），
  `launchctl load` 甚至返回 0 却不拉起进程。此时 `bh mlx` 会自动回退到**后台进程托管**
  （pid 记在 `$BAIHUA_HOME/mlx/mlx.pid`），`bh mlx status` 照常显示 RUNNING。
  区别只是**不能自启**：启动它的终端/会话结束后进程可能被回收，需要再 `bh mlx start`。
  该域状态只能靠**重新登录或重启**恢复；plist 已在 `~/Library/LaunchAgents`，
  下次登录 launchd 会自动加载单元但不启动（手启模式），需 `bh mlx start` 手动拉起。
- **数据与卸载**：venv 在 `$BAIHUA_HOME/mlx/venv`，模型缓存在 `~/.cache/huggingface`（受 HF_ENDPOINT 影响），
  launchd 单元 `~/Library/LaunchAgents/com.baihua.mlx.plist`。`bh mlx stop` 只停服务不删数据。

### MLX-VLM（视觉理解，:8011）

`mlx_lm` 只做文本，不能读图；发票 OCR、生成工作室的「图生文 / 视频生文」需要视觉模型时，
macOS arm64 用 **MLX-VLM**（`mlx-vlm` 包，模型默认 `mlx-community/Qwen3-VL-4B-Instruct-4bit`，
4bit 约 3.1GB）。它与文本 MLX（:8010）是两个独立服务，不必装文本模型才能用视觉理解。

```bash
bh mlx-vlm install              # 装 mlx-vlm + 下载模型 + 离线 HF 缓存 + launchd 托管（:8011）
bh mlx-vlm status               # RUNNING / 未安装 / 已安装未运行
bh mlx-vlm logs 100             # 看启动、模型加载与请求日志
bh mlx-vlm start|stop|restart
```

- **要求**：macOS arm64 + Python ≥3.10；已有 venv 时直接复用，不要求系统 `python3` 达标。
  首次创建 venv 会按 `python3.14 … python3.10 → python3` 找到第一个合规解释器；
  也可用 `BAIHUA_MLX_VL_PYTHON=/path/to/python3` 指定。venv 在 `$BAIHUA_HOME/mlx-vl/venv`。
- **端口与配置**：默认 `:8011`、绑 `0.0.0.0`；`BAIHUA_MLX_VL_PORT` / `BAIHUA_MLX_VL_HOST` /
  `BAIHUA_MLX_VL_MODEL` / `BAIHUA_MLX_VL_HF_ENDPOINT` 可覆盖。`BAIHUA_MLX_VL_UPGRADE=1 bh mlx-vlm install`
  可在已安装时强制升级 `mlx-vlm`。
- **模型下载**：文件放在 `$BAIHUA_HOME/mlx-vl/model`，`install` 优先从 **ModelScope** 拉取
  （逐文件校验大小与 SHA-256），失败再回退 HuggingFace 镜像（默认 `https://hf-mirror.com`）。
  目录已有 `config.json` 与 `*.safetensors` 时跳过下载；中断后重跑会只补缺失/校验不通过的文件。
- **离线 HF 缓存（重要）**：`mlx_vlm.server` 按 `--model` 字符串精确识别模型；若启动参数是本地路径、
  请求却带 repo id，它会尝试重新联网下载。`install`/`start` 会把模型文件软链到
  `$BAIHUA_HOME/mlx-vl/hf-cache/models--<org>--<repo>/{refs/main,snapshots/<commit>}`，
  启动时传 repo id 并设置 `HF_HUB_OFFLINE=1`，因此启动和识别都不依赖网络。
  改 `BAIHUA_MLX_VL_MODEL` 或改 `ComfyStudio:MlxVisionModel` 时，两边必须一致且模型文件已就位。
- **就绪判定**：以 `GET /health` 返回 `"model_ready":true` 为准（不是端口一开就算就绪）；
  首次加载约 2 秒。与文本 MLX 一样是**手启**：plist `RunAtLoad=false`，登录不自启，
  需 `bh mlx-vlm start` 手动拉起（`install` 后会启动一次）。launchd 单元 `~/Library/LaunchAgents/com.baihua.mlx-vlm.plist`，
  加载失败时回退后台进程（pid `$BAIHUA_HOME/mlx-vl/mlx-vlm.pid`），日志在 `$BAIHUA_HOME/logs/mlx-vlm.log`。
- **接入百花**：`services/Baihua.Server/appsettings.json` 的 `ComfyStudio:VisionEndpoints` 默认已包含
  macOS 的 `mlx-vlm`（优先级 10，`:8011`）与全平台的 `ovms`（优先级 20，`:8000`）；
  于是 macOS 上发票 OCR 与视觉理解默认走本机 MLX-VLM，失败自动回退 OVMS。`bh mlx-vlm stop` 只停服务不删 venv/模型。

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
| 启动依赖 | `webui` 单元 `Requires=/After=` | wrapper 轮询 server `/health` |
| 重启计数（`status --json`） | systemd `NRestarts`（重启次数） | launchd `runs`（累计启动次数） |
| 自检脚本 | — | `scripts/verify-bh-macos.sh` |

## 三个 macOS 特有的坑

1. **RID 写死为 linux-x64**：`Baihua.Server.csproj` 在 Release 下把
   `RuntimeIdentifier` 固定成 `linux-x64`（为 Linux 部署包服务）。macOS 上直接
   `dotnet publish` 会产出 Linux 可执行文件，运行时报 `Exec format error`。
   `bh build` 因此显式传 `-r osx-arm64`（Intel 机器为 `osx-x64`）并 `--self-contained false`。
2. **apphost 找不到运行时**：framework-dependent 产物由 launchd 启动时环境里没有 `DOTNET_ROOT`，
   会报 `You must install .NET to run this application`。wrapper 和 plist 都写入 `bh` 解析出的
   那套安装（见上一节"多个 dotnet 安装并存时怎么选"；解析不到时回退 `~/.dotnet`），
   也可以用 `config/server.env` 覆盖。**构建与运行必须指向同一套 11.x**：只改一边就会出现
   "发布成功但服务起不来"。
3. **bash 3.2 + UTF-8 会吞字节**：macOS 自带 `/bin/bash` 是 3.2，在 UTF-8 locale 下
   `$var` 紧跟中文时，变量名会把中文首字节吞进去（轻则输出乱码，重则
   `unbound variable`）。**变量后接非 ASCII 一律写 `${var}`**：
   ```bash
   info "${svc}: ready（${url}）"   # 对
   info "$svc: ready（$url）"       # 3.2 上会出错
   ```
   `scripts/verify-bh-macos.sh` 会静态扫描这条规则。

## GUI / DSH 下的定位

GUI 应用（DSH、启动器）**不读** `~/.zprofile`，所以 `PATH` 里的 `~/.local/bin/bh` 与
`BAIHUA_REPO` 都不一定生效。定位器因此按顺序尝试：

1. `$BAIHUA_REPO`（显式指定）
2. `$BAIHUA_HOME/config/repo` 与 `~/.baihua/config/repo` 的内容（`bh install` 写入，仓库移动后重跑即可刷新）
3. `$BAIHUA_HOME`（仅当它本身指向仓库时）
4. 常见候选路径（含 `~/Developer/baihua`、`~/src/baihua` 等）
5. 从当前目录向上找 `tools/bh/bh.sh`

DSH 的 baihua 插件只需要能执行 `bh`：`status --json` 字段与 Linux 完全一致
（`cell/updatedAt/git/services[]/summary/database/home`，`services[]` 含
`name/ready/replicas/image/age/restarts/phase/imageCommit/upToDate/pid/health`），
`/dsh-bridge/bh/status-ui` 卡片无需按平台分支。

### DSH 插件（已装）

`baihua-dsh-plugin` 已 link 安装到 DSH 桌面版的 `desktop` profile（2026-12-04 实测）：

- `~/.dsh/profiles/desktop/package.json`：`baihua-dsh-plugin: link:~/Developer/baihua-dsh-plugin`，
  且 `dsh.profile.bundles` 里已追加同名包；
- `~/.dsh/profiles/desktop/cordis.patch.yml`：按 id `dsh-baihua-bridge` 覆盖
  `bhCommand: ~/.local/bin/bh`、`gitRepo: ~/Developer/baihua`（GUI 的 PATH 没有 `~/.local/bin`，必须写绝对路径）；
- 验证：`curl http://127.0.0.1:<DSH端口>/dsh-bridge/bh/status-ui` 返回 `summary.ready = 2/2`、
  `services[].imageCommit` 与 `git head` 一致；agent 侧 `bh_status` / `bh_logs` 可直接用。

安装/排障的完整步骤（含桌面版自带 CLI、`link:` 安装要单独装 `ws` 等运行时依赖、
用临时 profile 离线验证插件加载）见 `docs/DSH_INTEGRATION.md` §6「macOS（DSH 桌面版）的安装要点」。

## 不支持的 Windows 命令

`bh lan` / `bh autostart` 是 Windows native 专有命令，macOS 上**明确报错**（退出码 2）并给替代做法：

- `bh lan on` → `brew install nginx && bh proxy install`，或在路由器做端口映射；
- `bh autostart on` → 登录自启已是 plist `RunAtLoad`（`bh install` 开启、`bh uninstall` 关闭）。

## 故障排查

```bash
bh doctor                       # 先看体检（--json 给机器读）
bh logs server 100              # 服务日志
launchctl print gui/$(id -u)/com.baihua.server   # launchd 视角的状态/退出码/runs
launchctl kickstart -k gui/$(id -u)/com.baihua.server   # 强制重启
plutil -lint ~/Library/LaunchAgents/com.baihua.server.plist
./scripts/verify-bh-macos.sh    # 结构/语法/JSON 契约/定位器 冒烟自检
```

日志出现 `You must install .NET` → 确认 `~/.dotnet` 存在，或 `brew install dotnet` 后
`bh install` 重新生成 wrapper/plist。
日志出现 `[bh] webui: 等待 server:8788 超时（30s）` → 后端 30s 内没起来，看 `bh logs server`
（常见：数据库迁移/端口占用），webui 会先启动并由页面重试兜底。
`bh start` 报 `xxs 内未就绪` → `bh logs <svc>`；若 `launchctl print` 显示反复重启，先看端口占用。

## 验证记录（2026-12-04，macOS 27.2.1 / arm64）

首轮（build/start/status/doctor 主链路）：

- `bh build`：server、webui 均发布到 `~/.baihua/bin/{server,webui}`（RID `osx-arm64`）
- `bh start`：两个 LaunchAgent 均 `state = running`，`/health` 200、WebUI `/` 302
- `bh status --json`：`summary.ready = 2/2`，`health = 1`，`imageCommit` 与 `git head` 一致
- `bh doctor`：dotnet SDK 10.0.404、SQLite `integrity_check=ok`、44 张表、`journal=wal`、FTS5 可用
- `bh restart server`：pid 变化且重新 ready；`bh stop`/`bh start` 往返正常
- `bh logs`、`bh dashboard`（CLI token 获取）正常

第二轮（本计划的 B/C/D/E/G 组，2026-12-04 晚）：

- 启动竞态：`bh stop && bh start` 连续 5 次，每次 5–7s 内 `server=200 / webui=302`，
  两个单元 `runs` 每次都是 1（webui 没有靠崩溃重启才就绪）
- 登录顺序：bootout 两个单元后**先** bootstrap webui、**再** server（最坏顺序），7s 内 2/2 ready
- 崩溃自愈：`kill -9` 两个进程，约 2s 后自动拉起，`status --json` 的 `restarts`（launchd `runs`）由 1 → 2
- 日志轮换：`BAIHUA_LOG_ROTATE_MB=1` + 每次灌 2MB，连续 7 轮全部 `rc=0`，
  `logs/server.*.log` 稳定保留 5 份
- 备份/恢复：见上文「备份与恢复」的实测记录；恢复后 `bh build && bh start` 正常
- 卸载/重装：`bh uninstall` 删 plist 与 `~/.local/bin/bh`、保留 `~/.baihua`；
  `bh install && bh start` 后数据库 `integrity_check=ok`
- `bh install --no-load`：只写 plist，`launchctl print` 报 not found
- 自检脚本：`./scripts/verify-bh-macos.sh` **21 项通过 / 0 失败**
- shellcheck 0.11（`-S warning`）：`bh.sh` / `locator.sh` / `mac/native/bh.sh` / `verify-bh-macos.sh` 无告警
- DSH 集成：`baihua-dsh-plugin` 装进桌面版 `desktop` profile 后，`/dsh-bridge/status` ok、
  `/dsh-bridge/bh/status-ui` = `ready 2/2`，agent 工具 `bh_status` / `bh_logs` 返回 launchd 形态状态
- 局域网入口：`brew install nginx`（经 hysteria 代理加速：6KB/s → ~600KB/s）+ `bh proxy install` →
  nginx `:80` 监听，`/` 302、`/health` 200、`/mg/manifest` 401（未签名，预期）、`/api/auth/cli-token` 405（GET，预期）；
  `config/server.env` 写入 `Baihua__PublicBaseUrl=http://192.168.3.19`，`bh dashboard` 走局域网地址返回 200；
  `bh doctor` 报 `ok nginx :80 入口监听中`
- 未验证：Intel（`osx-x64`）与 macOS 14/15 真机；真实注销登录
