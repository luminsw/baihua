# ---------- Apple Silicon 视觉理解（MLX-VLM）----------
# 仅供 macOS arm64 使用（mlx 是 Apple 框架，Linux/Windows 用 OVMS）。
# 与 mlx（文本模型）一样是按需组件：bh mlx-vlm install 才安装，默认不装。
#
# 设计：
#   - Python venv 隔离在 $BAIHUA_HOME/mlx-vl/venv；
#   - 模型文件放 $BAIHUA_HOME/mlx-vl/model，优先从 ModelScope 下载（大小 + SHA-256 校验），
#     失败再回退 HuggingFace 镜像（BAIHUA_MLX_VL_HF_ENDPOINT 可覆盖）；
#   - 通过本地离线 HF 缓存（refs/main + snapshot 软链）把模型暴露成稳定 repo id，
#     服务启动时用 repo id 且 HF_HUB_OFFLINE=1，避免联网检查或重复下载；
#   - mlx_vlm.server 提供 OpenAI 兼容 /v1/chat/completions，百花视觉端点默认
#     http://127.0.0.1:8011（见 ComfyStudioOptions.MlxVisionUrl）；
#   - launchd 托管（com.baihua.mlx-vlm），失败回退后台进程。
#
# 宿主脚本须先定义：DATA_HOME, LOGS_DIR, info/warn/die/tag, AGENT_DIR, ROOT。

MLX_VL_COMPONENT="bh-mlx-vlm"
MLX_VL_HOME="${BAIHUA_HOME:-$HOME/.baihua}/mlx-vl"
MLX_VL_VENV="$MLX_VL_HOME/venv"
MLX_VL_PORT="${BAIHUA_MLX_VL_PORT:-8011}"
MLX_VL_HOST="${BAIHUA_MLX_VL_HOST:-0.0.0.0}"
MLX_VL_DEFAULT_MODEL="${BAIHUA_MLX_VL_MODEL:-mlx-community/Qwen3-VL-4B-Instruct-4bit}"
MLX_VL_MODEL_DIR="$MLX_VL_HOME/model"
MLX_VL_MODEL_FILE="$MLX_VL_HOME/model.id"
MLX_VL_HF_CACHE="$MLX_VL_HOME/hf-cache"
MLX_VL_LABEL="com.baihua.mlx-vlm"
MLX_VL_PLIST="$AGENT_DIR/$MLX_VL_LABEL.plist"
MLX_VL_LOG="$LOGS_DIR/mlx-vlm.log"
MLX_VL_HF_ENDPOINT="${BAIHUA_MLX_VL_HF_ENDPOINT:-https://hf-mirror.com}"
MLX_VL_MODEL_TOOL="${ROOT:-}/tools/bh/shared/mlx_vlm_model.py"

mlx_vlm_running_python() {
    if [ -n "${BAIHUA_MLX_VL_PYTHON:-}" ] && [ -x "$BAIHUA_MLX_VL_PYTHON" ]; then
        printf '%s\n' "$BAIHUA_MLX_VL_PYTHON"
        return 0
    fi
    local name path ver
    for name in python3.14 python3.13 python3.12 python3.11 python3.10 python3 python; do
        path="$(command -v "$name" 2>/dev/null || true)"
        [ -n "$path" ] || continue
        ver="$("$path" -c 'import sys; print("%d.%d" % sys.version_info[:2])' 2>/dev/null || true)"
        case "$ver" in
            3.10|3.11|3.12|3.13|3.14)
                printf '%s\n' "$path"
                return 0
                ;;
        esac
    done
    return 1
}

mlx_vlm_plist_running() {
    launchctl list "$MLX_VL_LABEL" 2>/dev/null | grep -q '"PID"' || return 1
    return 0
}

mlx_vlm_port_open() {
    lsof -nP -iTCP:"$MLX_VL_PORT" -sTCP:LISTEN -t 2>/dev/null | grep -q . || return 1
    return 0
}

mlx_vlm_ready() {
    curl -sf --max-time 3 "http://127.0.0.1:${MLX_VL_PORT}/health" 2>/dev/null \
        | grep -Eq '"model_ready"[[:space:]]*:[[:space:]]*true' || return 1
    return 0
}

mlx_vlm_wait_ready() {
    local timeout="${1:-120}" i=0
    while [ "$i" -lt "$timeout" ]; do
        mlx_vlm_ready && return 0
        if [ "$i" -ge 6 ] && ! mlx_vlm_plist_running && ! mlx_vlm_bg_running; then
            return 2
        fi
        i=$((i + 2))
        sleep 2
    done
    return 1
}

mlx_vlm_current_model() {
    if [ -f "$MLX_VL_MODEL_FILE" ]; then
        tr -d '\r\n' < "$MLX_VL_MODEL_FILE"
    else
        printf '%s\n' "$MLX_VL_DEFAULT_MODEL"
    fi
}

mlx_vlm_model_present() {
    [ -f "$MLX_VL_MODEL_DIR/config.json" ] || return 1
    ls "$MLX_VL_MODEL_DIR"/*.safetensors >/dev/null 2>&1 || return 1
    return 0
}

mlx_vlm_prepare_cache() {
    local model="$1"
    [ -f "$MLX_VL_MODEL_TOOL" ] || die "缺少模型工具脚本: $MLX_VL_MODEL_TOOL"
    "$MLX_VL_VENV/bin/python" "$MLX_VL_MODEL_TOOL" prepare-cache \
        --repo "$model" --model-dir "$MLX_VL_MODEL_DIR" --cache-dir "$MLX_VL_HF_CACHE"
}

mlx_vlm_write_plist() {
    local py="$MLX_VL_VENV/bin/python" model="$1" temp
    mkdir -p "$AGENT_DIR" "$LOGS_DIR"
    temp="$(mktemp)"
    cat > "$temp" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key><string>$MLX_VL_LABEL</string>
    <key>ProgramArguments</key>
    <array>
        <string>$py</string>
        <string>-m</string>
        <string>mlx_vlm.server</string>
        <string>--model</string><string>$model</string>
        <string>--host</string><string>$MLX_VL_HOST</string>
        <string>--port</string><string>$MLX_VL_PORT</string>
    </array>
    <key>EnvironmentVariables</key>
    <dict>
        <key>HF_HUB_CACHE</key><string>$MLX_VL_HF_CACHE</string>
        <key>HF_HUB_OFFLINE</key><string>1</string>
        <key>HF_ENDPOINT</key><string>$MLX_VL_HF_ENDPOINT</string>
        <key>PYTHONUNBUFFERED</key><string>1</string>
    </dict>
    <key>WorkingDirectory</key><string>$MLX_VL_HOME</string>
    <key>RunAtLoad</key><false/>
    <key>KeepAlive</key><false/>
    <key>StandardOutPath</key><string>$MLX_VL_LOG</string>
    <key>StandardErrorPath</key><string>$MLX_VL_LOG</string>
</dict>
</plist>
EOF
    cp "$temp" "$MLX_VL_PLIST" || { rm -f "$temp"; die "写入 $MLX_VL_PLIST 失败"; }
    chmod 644 "$MLX_VL_PLIST" 2>/dev/null || true
    rm -f "$temp"
}

mlx_vlm_pid_file() { printf '%s/mlx-vlm.pid\n' "$MLX_VL_HOME"; }

mlx_vlm_bg_running() {
    local pidfile; pidfile="$(mlx_vlm_pid_file)"
    [ -f "$pidfile" ] || return 1
    local pid; pid="$(tr -d '\r\n' < "$pidfile")"
    [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null || return 1
    return 0
}

mlx_vlm_start_bg() {
    local model="$1" py="$MLX_VL_VENV/bin/python" pidfile; pidfile="$(mlx_vlm_pid_file)"
    if mlx_vlm_bg_running; then return 0; fi
    mkdir -p "$LOGS_DIR" "$MLX_VL_HOME"
    HF_HUB_CACHE="$MLX_VL_HF_CACHE" HF_HUB_OFFLINE=1 HF_ENDPOINT="$MLX_VL_HF_ENDPOINT" PYTHONUNBUFFERED=1 \
        nohup "$py" -m mlx_vlm.server --model "$model" --host "$MLX_VL_HOST" --port "$MLX_VL_PORT" \
        >> "$MLX_VL_LOG" 2>&1 &
    printf '%s\n' "$!" > "$pidfile"
    info "launchd 不可用，已用后台进程托管 mlx_vlm.server（pid $(cat "$pidfile")）"
}

mlx_vlm_install() {
    if [ "$(uname -s)" != "Darwin" ] || [ "$(uname -m)" != "arm64" ]; then
        die "MLX-VLM 仅支持 Apple Silicon（macOS arm64）；Intel Mac / Linux / Windows 请用 OVMS 等方案"
    fi
    mkdir -p "$MLX_VL_HOME"
    if [ ! -x "$MLX_VL_VENV/bin/python" ]; then
        local py
        py="$(mlx_vlm_running_python || true)"
        if [ -z "$py" ]; then
            local found found_ver
            found="$(command -v python3 2>/dev/null || command -v python 2>/dev/null || true)"
            found_ver=""
            if [ -n "$found" ]; then
                found_ver="$("$found" -c 'import sys; print("%d.%d" % sys.version_info[:2])' 2>/dev/null || true)"
            fi
            die "未找到 Python >=3.10（当前 ${found_ver:-未安装}）。可安装 python@3.12+ 后用 BAIHUA_MLX_VL_PYTHON 指定路径"
        fi
        info "创建 Python 虚拟环境 $MLX_VL_VENV ..."
        "$py" -m venv "$MLX_VL_VENV" || die "创建 venv 失败（可能缺 python3-venv）"
    fi
    if "$MLX_VL_VENV/bin/python" -c 'import mlx_vlm' >/dev/null 2>&1 \
        && [ "${BAIHUA_MLX_VL_UPGRADE:-0}" != "1" ]; then
        local ver
        ver="$("$MLX_VL_VENV/bin/python" -c 'import importlib.metadata as m; print(m.version("mlx-vlm"))' 2>/dev/null || true)"
        info "mlx-vlm 已安装（${ver:-未知版本}），跳过 pip（BAIHUA_MLX_VL_UPGRADE=1 可强制升级）"
    else
        info "安装/升级 mlx-vlm ..."
        PIP_DISABLE_PIP_VERSION_CHECK=1 "$MLX_VL_VENV/bin/python" -m pip install -q --upgrade mlx-vlm \
            || die "安装 mlx-vlm 失败（检查网络后重试）"
    fi

    local model
    model="$(mlx_vlm_current_model)"
    printf '%s\n' "$model" > "$MLX_VL_MODEL_FILE"
    if mlx_vlm_model_present; then
        info "模型文件已存在，跳过下载：$MLX_VL_MODEL_DIR（模型 ${model}）"
    else
        info "下载模型 ${model}（ModelScope 优先，失败回退 HF 镜像）..."
        HF_ENDPOINT="$MLX_VL_HF_ENDPOINT" "$MLX_VL_VENV/bin/python" "$MLX_VL_MODEL_TOOL" download \
            --repo "$model" --dest "$MLX_VL_MODEL_DIR" --hf-endpoint "$MLX_VL_HF_ENDPOINT" \
            || die "模型下载失败（可检查网络后重跑 bh mlx-vlm install）"
        mlx_vlm_model_present || die "模型下载不完整：缺少 config.json 或 *.safetensors（$MLX_VL_MODEL_DIR）"
    fi
    mlx_vlm_prepare_cache "$model" >/dev/null || die "准备离线 HF 缓存失败"
    mlx_vlm_write_plist "$model"

    launchctl unload "$MLX_VL_PLIST" >/dev/null 2>&1 || true
    local loaded=0
    if launchctl load "$MLX_VL_PLIST" >/dev/null 2>&1; then
        # 手启模式（RunAtLoad=false）：load 只注册单元，需再 start 才会拉起进程
        launchctl start "$MLX_VL_LABEL" 2>/dev/null || true
        sleep 2
        mlx_vlm_plist_running && loaded=1
    fi
    if [ "$loaded" -eq 0 ]; then
        warn "launchd 未真正拉起 ${MLX_VL_LABEL}，回退后台进程托管"
        mlx_vlm_start_bg "$model"
    fi

    local wait_rc=0
    mlx_vlm_wait_ready 180 || wait_rc=$?
    if [ "$wait_rc" -eq 0 ]; then
        info "就绪 http://${MLX_VL_HOST}:${MLX_VL_PORT}/v1（视觉理解，模型 ${model}）"
        info "百花默认配置已把 macOS 的视觉端点指向 http://127.0.0.1:${MLX_VL_PORT}/v1"
    elif [ "$wait_rc" -eq 2 ]; then
        warn "mlx-vlm 进程启动后退出；用 bh mlx-vlm logs 50 查看原因"
    else
        warn "180s 内模型未就绪（首次加载较慢）。用 bh mlx-vlm logs 50 查看进度"
    fi
}

mlx_vlm_start() {
    if [ ! -x "$MLX_VL_VENV/bin/python" ]; then
        warn "尚未安装（bh mlx-vlm install）"; return
    fi
    if ! mlx_vlm_model_present; then
        warn "尚未下载模型文件（bh mlx-vlm install）"; return
    fi
    if mlx_vlm_plist_running || mlx_vlm_bg_running; then
        if mlx_vlm_ready; then
            info "已在运行 http://${MLX_VL_HOST}:${MLX_VL_PORT}/v1"
            return
        fi
        info "进程已在运行，等待模型就绪 ..."
        if mlx_vlm_wait_ready 60; then
            info "就绪 http://${MLX_VL_HOST}:${MLX_VL_PORT}/v1"
        else
            warn "60s 内模型未就绪（bh mlx-vlm logs 查看）"
        fi
        return
    fi
    local model
    model="$(mlx_vlm_current_model)"
    mlx_vlm_prepare_cache "$model" >/dev/null || die "准备离线 HF 缓存失败"
    mlx_vlm_write_plist "$model"
    launchctl unload "$MLX_VL_PLIST" >/dev/null 2>&1 || true
    local loaded=0
    if launchctl load "$MLX_VL_PLIST" >/dev/null 2>&1; then
        # 手启模式（RunAtLoad=false）：load 只注册单元，需再 start 才会拉起进程
        launchctl start "$MLX_VL_LABEL" 2>/dev/null || true
        sleep 2
        mlx_vlm_plist_running && loaded=1
    fi
    if [ "$loaded" -eq 0 ]; then
        mlx_vlm_start_bg "$model"
    fi
    if mlx_vlm_wait_ready 120; then
        info "就绪 http://${MLX_VL_HOST}:${MLX_VL_PORT}/v1（模型 ${model}）"
    else
        warn "120s 内模型未就绪（bh mlx-vlm logs 查看）"
    fi
}

mlx_vlm_stop() {
    launchctl unload "$MLX_VL_PLIST" >/dev/null 2>&1 || true
    launchctl stop "$MLX_VL_LABEL" >/dev/null 2>&1 || true
    local pidfile; pidfile="$(mlx_vlm_pid_file)"
    if [ -f "$pidfile" ]; then
        kill "$(tr -d '\r\n' < "$pidfile")" 2>/dev/null || true
        rm -f "$pidfile"
    fi
    info "已停止 ${MLX_VL_COMPONENT}（venv 与模型缓存保留，重启不丢）"
}

mlx_vlm_restart() { mlx_vlm_stop; mlx_vlm_start; }

mlx_vlm_status() {
    if [ ! -x "$MLX_VL_VENV/bin/python" ]; then
        info "未安装（bh mlx-vlm install）；Apple Silicon 视觉理解不可用"; return
    fi
    local model
    model="$(mlx_vlm_current_model)"
    if ! mlx_vlm_model_present; then
        info "依赖已装但缺少模型文件（bh mlx-vlm install）；模型 $model"; return
    fi
    if (mlx_vlm_plist_running || mlx_vlm_bg_running) && mlx_vlm_ready; then
        info "RUNNING http://${MLX_VL_HOST}:${MLX_VL_PORT}/v1（视觉理解，模型 ${model}）"
    elif mlx_vlm_plist_running || mlx_vlm_bg_running; then
        info "进程在跑，:${MLX_VL_PORT} 模型尚未就绪（加载中？bh mlx-vlm logs 查看）"
    else
        info "已安装但未运行（bh mlx-vlm start）；模型 $model"
    fi
}

mlx_vlm_logs() {
    local n="${1:-50}"
    [ -f "$MLX_VL_LOG" ] || { warn "无日志：$MLX_VL_LOG"; return; }
    tail -n "$n" "$MLX_VL_LOG"
}

mlx_vlm_invoke() {
    local action="${1:-status}"
    case "$action" in
        install)         mlx_vlm_install ;;
        start)           mlx_vlm_start ;;
        stop)            mlx_vlm_stop ;;
        restart)         mlx_vlm_restart ;;
        status)          mlx_vlm_status ;;
        logs)            mlx_vlm_logs "${2:-50}" ;;
        *) warn "用法: bh mlx-vlm [install|start|stop|restart|status|logs [n]]" ;;
    esac
}
