# ---------- Apple Silicon 本地推理（MLX）----------
# 仅供 macOS 使用（mlx 是 Apple 框架，Linux/Windows 无此能力）。
# 与 open-webui/openobserve 一样是「可选组件」：默认不装，按需 bh mlx install。
#
# 设计：
#   - Python venv 隔离在 $DATA_HOME/mlx/venv，不污染系统 Python；
#   - mlx_lm.server 提供 OpenAI 兼容 API（/v1/models + /v1/chat/completions），
#     百花网关和现有 AiProviderModelHealthService 探测可直接复用；
#   - 用 launchd 按需托管（与 server/webui 同机制），不随登录自启，需手动 bh mlx start；
#   - 默认模型 Qwen3-4B-4bit：M 系列 16G 统一内存可跑，量化后约 2.5GB；
#   - HuggingFace 主站在国内常不可达，默认走 hf-mirror，可用 BAIHUA_MLX_HF_ENDPOINT 覆盖。
#
# 宿主脚本须先定义：DATA_HOME, LOGS_DIR, info/warn/die/tag，以及 AGENT_DIR（LaunchAgents 目录）。
# 还需 resolve_dotnet 无关的 Python：用 BAIHUA_MLX_PYTHON 或 PATH 里的 python3。

MLX_COMPONENT="bh-mlx"
MLX_HOME="${BAIHUA_HOME:-$HOME/.baihua}/mlx"
MLX_VENV="$MLX_HOME/venv"
MLX_PORT="${BAIHUA_MLX_PORT:-8010}"
MLX_HOST="${BAIHUA_MLX_HOST:-0.0.0.0}"
MLX_DEFAULT_MODEL="${BAIHUA_MLX_MODEL:-mlx-community/Qwen3-4B-4bit}"
MLX_MODEL_FILE="$MLX_HOME/model"
MLX_LABEL="com.baihua.mlx"
MLX_PLIST="$AGENT_DIR/$MLX_LABEL.plist"
MLX_LOG="$LOGS_DIR/mlx.log"
MLX_HF_ENDPOINT="${BAIHUA_MLX_HF_ENDPOINT:-https://hf-mirror.com}"

# Qwen3 是混合思考模型：不关思考时正文会进 reasoning 字段、标准 content 为空，
# Open WebUI / 百花网关这类 OpenAI 客户端会显示空白回复。默认全局关掉思考。
# 换非 Qwen3 模型时若报 apply_chat_template 不认识 enable_thinking，用空值关闭：
#   BAIHUA_MLX_TEMPLATE_ARGS= bh mlx restart
if [ -n "${BAIHUA_MLX_TEMPLATE_ARGS+x}" ]; then
    MLX_TEMPLATE_ARGS="$BAIHUA_MLX_TEMPLATE_ARGS"
else
    MLX_TEMPLATE_ARGS='{"enable_thinking":false}'
fi

mlx_running_python() {
    # 优先显式指定的解释器，其次 PATH 上的 python3（需 >=3.11，mlx-lm 要求）。
    if [ -n "${BAIHUA_MLX_PYTHON:-}" ] && [ -x "$BAIHUA_MLX_PYTHON" ]; then
        printf '%s\n' "$BAIHUA_MLX_PYTHON"
        return 0
    fi
    command -v python3 2>/dev/null || command -v python 2>/dev/null || true
}

mlx_plist_running() {
    launchctl list "$MLX_LABEL" 2>/dev/null | grep -q '"PID"' || return 1
    return 0
}

mlx_port_open() {
    lsof -nP -iTCP:"$MLX_PORT" -sTCP:LISTEN -t 2>/dev/null | grep -q . || return 1
    return 0
}

mlx_current_model() {
    if [ -f "$MLX_MODEL_FILE" ]; then
        tr -d '\r\n' < "$MLX_MODEL_FILE"
    else
        printf '%s\n' "$MLX_DEFAULT_MODEL"
    fi
}

mlx_write_plist() {
    local py="$MLX_VENV/bin/python" model="$1" temp tmpl_block
    if [ -n "$MLX_TEMPLATE_ARGS" ]; then
        tmpl_block="        <string>--chat-template-args</string><string>$MLX_TEMPLATE_ARGS</string>"
    else
        tmpl_block=""
    fi
    mkdir -p "$AGENT_DIR" "$LOGS_DIR"
    temp="$(mktemp)"
    cat > "$temp" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key><string>$MLX_LABEL</string>
    <key>ProgramArguments</key>
    <array>
        <string>$py</string>
        <string>-m</string>
        <string>mlx_lm</string>
        <string>server</string>
        <string>--model</string><string>$model</string>
        <string>--host</string><string>$MLX_HOST</string>
        <string>--port</string><string>$MLX_PORT</string>
$tmpl_block
    </array>
    <key>EnvironmentVariables</key>
    <dict>
        <key>HF_ENDPOINT</key><string>$MLX_HF_ENDPOINT</string>
        <key>PYTHONUNBUFFERED</key><string>1</string>
    </dict>
    <key>RunAtLoad</key><false/>
    <key>KeepAlive</key><false/>
    <key>StandardOutPath</key><string>$MLX_LOG</string>
    <key>StandardErrorPath</key><string>$MLX_LOG</string>
</dict>
</plist>
EOF
    cp "$temp" "$MLX_PLIST" || { rm -f "$temp"; die "写入 $MLX_PLIST 失败"; }
    chmod 644 "$MLX_PLIST" 2>/dev/null || true  # launchd 需可读；mktemp 默认 600 会导致 bootstrap 失败
    rm -f "$temp"
}

mlx_pid_file() { printf '%s/mlx.pid\n' "$MLX_HOME"; }

mlx_bg_running() {
    local pidfile; pidfile="$(mlx_pid_file)"
    [ -f "$pidfile" ] || return 1
    local pid; pid="$(tr -d '\r\n' < "$pidfile")"
    [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null || return 1
    return 0
}

# launchd 在部分 mac 上对新建单元报 I/O error（本机实测），此时回退到后台进程托管。
# 与 webui.launch.sh 的处理一致：服务照常跑，只是不自启（重启后手动 bh mlx start）。
mlx_start_bg() {
    local model="$1" py="$MLX_VENV/bin/python" pidfile; pidfile="$(mlx_pid_file)"
    if mlx_bg_running; then return 0; fi
    mkdir -p "$LOGS_DIR"
    if [ -n "$MLX_TEMPLATE_ARGS" ]; then
        HF_ENDPOINT="$MLX_HF_ENDPOINT" PYTHONUNBUFFERED=1 \
            nohup "$py" -m mlx_lm server --model "$model" --host "$MLX_HOST" --port "$MLX_PORT" \
            --chat-template-args "$MLX_TEMPLATE_ARGS" >> "$MLX_LOG" 2>&1 &
    else
        HF_ENDPOINT="$MLX_HF_ENDPOINT" PYTHONUNBUFFERED=1 \
            nohup "$py" -m mlx_lm server --model "$model" --host "$MLX_HOST" --port "$MLX_PORT" \
            >> "$MLX_LOG" 2>&1 &
    fi
    printf '%s\n' "$!" > "$pidfile"
    info "launchd 不可用，已用后台进程托管 mlx_lm.server（pid $(cat "$pidfile")）"
}

mlx_install() {
    # 平台守卫：mlx 仅 Apple Silicon（arm64）可用
    if [ "$(uname -s)" != "Darwin" ] || [ "$(uname -m)" != "arm64" ]; then
        die "MLX 仅支持 Apple Silicon（macOS arm64）；Intel Mac / Linux / Windows 请用 OVMS/Ollama 等方案"
    fi
    local py
    py="$(mlx_running_python)"
    [ -n "$py" ] || die "未找到 Python 3（需 >=3.11）。可安装 python@3.11+ 后用 BAIHUA_MLX_PYTHON 指定路径"
    local pyver
    pyver="$("$py" -c 'import sys; print("%d.%d" % sys.version_info[:2])' 2>/dev/null)"
    case "$pyver" in
        3.11|3.12|3.13|3.14) ;;
        *) die "Python 版本 $pyver 不符合要求，mlx-lm 需 >=3.11（推荐 3.12/3.13）" ;;
    esac

    mkdir -p "$MLX_HOME"
    if [ ! -x "$MLX_VENV/bin/python" ]; then
        info "创建 Python 虚拟环境 $MLX_VENV ..."
        "$py" -m venv "$MLX_VENV" || die "创建 venv 失败（可能缺 python3-venv）"
    fi
    info "安装/升级 mlx-lm（镜像 HF_ENDPOINT=${MLX_HF_ENDPOINT}）..."
    HF_ENDPOINT="$MLX_HF_ENDPOINT" "$MLX_VENV/bin/python" -m pip install -q --upgrade mlx-lm \
        || die "安装 mlx-lm 失败（可检查网络或改用 BAIHUA_MLX_HF_ENDPOINT）"

    local model
    model="$(mlx_current_model)"
    printf '%s\n' "$model" > "$MLX_MODEL_FILE"
    mlx_write_plist "$model"

    # 加载 launchd 单元（已加载则先卸载以应用新配置）；失败或加载后进程没出现则回退后台进程。
    # 注意：部分 mac 的 launchctl load 会返回 0 却不真正拉起进程（本机实测），故要再查 list。
    launchctl unload "$MLX_PLIST" >/dev/null 2>&1 || true
    local loaded=0
    if launchctl load "$MLX_PLIST" >/dev/null 2>&1; then
        # 手启模式（RunAtLoad=false）：load 只注册单元，需再 start 才会拉起进程
        launchctl start "$MLX_LABEL" 2>/dev/null || true
        sleep 2
        mlx_plist_running && loaded=1
    fi
    if [ "$loaded" -eq 0 ]; then
        warn "launchd 未真正拉起 ${MLX_LABEL}（本机 launchctl 对新建单元报 I/O error），回退后台进程托管"
        mlx_start_bg "$model"
    fi

    if mlx_wait_port 180; then
        info "就绪 http://${MLX_HOST}:${MLX_PORT}/v1（模型 ${model}）"
        info "下一步：在百花 WebUI「AI 配置」新增 OpenAI 兼容提供方，Base URL 填 http://127.0.0.1:${MLX_PORT}/v1"
    else
        warn "180s 内 :${MLX_PORT} 未就绪（首次下载模型较慢）。用 bh mlx logs 50 查看进度；后台托管模式下载完需手动 bh mlx start。"
    fi
}

mlx_wait_port() {
    local timeout="${1:-120}" i=0
    while [ "$i" -lt "$timeout" ]; do
        mlx_port_open && return 0
        i=$((i + 2))
        sleep 2
    done
    return 1
}

mlx_start() {
    if [ ! -x "$MLX_VENV/bin/python" ]; then
        warn "尚未安装（bh mlx install）"; return
    fi
    if mlx_plist_running || mlx_bg_running; then info "已在运行 http://${MLX_HOST}:${MLX_PORT}/v1"; return; fi
    local model; model="$(mlx_current_model)"
    # 每次启动都重写 plist，避免升级/改参数后残留旧 ProgramArguments
    mlx_write_plist "$model"
    local loaded=0
    if launchctl load "$MLX_PLIST" 2>/dev/null; then
        # 手启模式（RunAtLoad=false）：load 只注册单元，需再 start 才会拉起进程
        launchctl start "$MLX_LABEL" 2>/dev/null || true
        sleep 2
        mlx_plist_running && loaded=1
    fi
    if [ "$loaded" -eq 0 ]; then
        mlx_start_bg "$model"
    fi
    if mlx_wait_port 60; then info "就绪 http://${MLX_HOST}:${MLX_PORT}/v1"; else warn "60s 内未就绪（bh mlx logs 查看）"; fi
}

mlx_stop() {
    launchctl unload "$MLX_PLIST" >/dev/null 2>&1 || true
    launchctl stop "$MLX_LABEL" >/dev/null 2>&1 || true
    local pidfile; pidfile="$(mlx_pid_file)"
    if [ -f "$pidfile" ]; then
        kill "$(tr -d '\r\n' < "$pidfile")" 2>/dev/null || true
        rm -f "$pidfile"
    fi
    info "已停止 ${MLX_COMPONENT}（venv 与模型缓存保留，重启不丢）"
}

mlx_restart() { mlx_stop; mlx_start; }

mlx_status() {
    if [ ! -x "$MLX_VENV/bin/python" ]; then
        info "未安装（bh mlx install）；Apple Silicon 本地推理不可用"; return
    fi
    local model
    model="$(mlx_current_model)"
    if (mlx_plist_running || mlx_bg_running) && mlx_port_open; then
        info "RUNNING http://${MLX_HOST}:${MLX_PORT}/v1（模型 ${model}）"
    elif mlx_plist_running || mlx_bg_running; then
        info "进程在跑，:${MLX_PORT} 尚未就绪（模型下载/加载中？bh mlx logs 查看）"
    else
        info "已安装但未运行（bh mlx start）；模型 $model"
    fi
}

mlx_logs() {
    local n="${1:-50}"
    [ -f "$MLX_LOG" ] || { warn "无日志：$MLX_LOG"; return; }
    tail -n "$n" "$MLX_LOG"
}

mlx_set_model() {
    local model="$1"
    [ -n "$model" ] || die "用法: bh mlx model <HF仓库或本地路径>（如 mlx-community/Qwen3-4B-4bit）"
    printf '%s\n' "$model" > "$MLX_MODEL_FILE"
    mlx_write_plist "$model"
    mlx_stop >/dev/null 2>&1 || true
    mlx_start
    info "模型已设为 ${model}，已按新配置重启；首次下载可能较慢（bh mlx logs 查看）"
}

# $1=action $2=可选参数
mlx_invoke() {
    local action="${1:-status}"
    case "$action" in
        install)         mlx_install ;;
        start)           mlx_start ;;
        stop)            mlx_stop ;;
        restart)         mlx_restart ;;
        status)          mlx_status ;;
        logs)            mlx_logs "${2:-50}" ;;
        model)           mlx_set_model "${2:-}" ;;
        *) warn "用法: bh mlx [install|start|stop|restart|status|logs [n]|model <name>]" ;;
    esac
}
