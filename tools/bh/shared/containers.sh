#!/usr/bin/env bash
# bh — 可选容器组件共享实现（open-webui / openobserve）
#
# 由 macOS / Linux 的 native/bh.sh source，不单独执行。
# 宿主脚本须先定义：DATA_HOME, CONFIG_DIR, info/warn/die/tag。
#
# 运行时（按平台探测，可用 BAIHUA_CONTAINER_RUNTIME 覆盖）：
#   - macOS：OrbStack 提供的 docker CLI（brew install orbstack，装完即有 docker）
#   - Linux：podman rootless（无 daemon；也可用 docker 兼容）
# wslc（Windows）那套命令语法与 docker 基本一致，参数（镜像/卷/端口/环境变量）
# 全部沿用 Windows 实现，保证三平台行为一致。
#
# 口令一致性：openobserve 容器用 ZO_ROOT_USER_PASSWORD 建 root，bh-server 用
# OpenObserve__Password 推指标，两边必须同一口令。这里把口令写进 CONFIG_DIR/server.env，
# macOS launch.sh 的 `set -a; . server.env` 与 Linux systemd 的 EnvironmentFile 都会加载。

# ---------- 运行时探测 ----------
CT_RUNTIME=""
CT_BIN=""

ct_detect_runtime() {
    [ -n "$CT_BIN" ] && return 0
    local want="${BAIHUA_CONTAINER_RUNTIME:-}" c
    if [ -n "$want" ]; then
        case "$want" in
            docker|podman)
                c="$(command -v "$want" 2>/dev/null || true)"
                [ -n "$c" ] && { CT_RUNTIME="$want"; CT_BIN="$c"; return 0; }
                warn "BAIHUA_CONTAINER_RUNTIME=$want 未在 PATH 中找到，回退自动探测"
                ;;
            *) warn "未知运行时 ${want}（可用: docker / podman），回退自动探测" ;;
        esac
    fi
    # macOS 优先 OrbStack 的 docker；Linux 优先 podman rootless
    if [ "$(uname -s)" = "Darwin" ]; then
        for c in docker podman; do
            command -v "$c" >/dev/null 2>&1 && { CT_RUNTIME="$c"; CT_BIN="$(command -v "$c")"; return 0; }
        done
        # OrbStack 把 docker 软链放在 ~/.orbstack/bin，靠 shell init 注入 PATH。
        # 已开的终端会话没 source 过 init.zsh，PATH 里就没有 —— 主动探测，装完即可用
        [ -x "$HOME/.orbstack/bin/docker" ] && { CT_RUNTIME="docker"; CT_BIN="$HOME/.orbstack/bin/docker"; return 0; }
    else
        for c in podman docker; do
            command -v "$c" >/dev/null 2>&1 && { CT_RUNTIME="$c"; CT_BIN="$(command -v "$c")"; return 0; }
        done
    fi
    return 1
}

ct_available() { ct_detect_runtime 2>/dev/null; }

# 统一命令包装：所有容器操作都经这里，CT_BIN 只在首次调用时探测
ctr() {
    ct_detect_runtime || return 127
    "$CT_BIN" "$@"
}

ct_install_hint() {
    if [ "$(uname -s)" = "Darwin" ]; then
        warn "  未找到容器运行时。macOS 请装 OrbStack：brew install orbstack"
        warn "  （OrbStack 装好即有 docker 命令；Docker Desktop 亦可）"
    else
        warn "  未找到容器运行时。Linux 请装 podman rootless：sudo apt install podman"
        warn "  （或 sudo dnf install podman；不必 sudo 运行容器）"
    fi
}

# ---------- 通用工具 ----------
ct_port_open() {
    # $1=port；macOS 用 lsof、Linux 用 ss
    if [ "$(uname -s)" = "Darwin" ]; then
        lsof -nP -iTCP:"$1" -sTCP:LISTEN 2>/dev/null | grep -q LISTEN
    else
        ss -ltn "sport = :$1" 2>/dev/null | grep -q LISTEN
    fi
}

ct_wait_port() {
    local port="$1" secs="$2" i=0
    while [ "$i" -lt "$secs" ]; do
        ct_port_open "$port" && return 0
        i=$((i + 1)); sleep 1
    done
    return 1
}

ct_state() {
    # 容器状态：running / exited / created / ''（不存在）
    local name="$1" out
    out="$(ctr container inspect --format '{{.State.Status}}' "$name" 2>/dev/null)" || return 0
    printf '%s' "$out"
}

ct_image_has() { ctr image inspect "$1" >/dev/null 2>&1; }

ct_ensure_image() {
    # $1=官方镜像名 $2=镜像站名（可空）
    local image="$1" mirror="${2:-}"
    ct_image_has "$image" && { printf '%s' "$image"; return 0; }
    # 镜像站拉过的旧 tag 直接 retag，避免每次等回源超时
    if [ -n "$mirror" ] && ct_image_has "$mirror"; then
        ctr tag "$mirror" "$image" >/dev/null 2>&1 && { printf '%s' "$image"; return 0; }
    fi
    # 国内环境优先镜像站：ghcr.io 直连常被代理拖慢/拦截（实测 2.8s 且易卡），
    # 镜像站（ghcr.nju.edu.cn / daocloud）通常亚秒响应。官方源作为回退。
    if [ -n "$mirror" ]; then
        info "拉取镜像 ${image}（镜像站 ${mirror}）..."
        # pull 输出保留（几百 MB 时用户能看到进度，不会以为卡死）
        if ctr pull "$mirror"; then
            ctr tag "$mirror" "$image" >/dev/null 2>&1
            printf '%s' "$image"; return 0
        fi
        warn "镜像站失败，尝试直连 ${image} ..."
    else
        info "拉取镜像 $image ..."
    fi
    if ctr pull "$image"; then printf '%s' "$image"; return 0; fi
    warn "镜像拉取失败：${image}（网络/代理问题）；稍后重试 bh $3 install"
    return 1
}

ct_ensure_network() {
    ctr network inspect bh-net >/dev/null 2>&1 || {
        info "创建网络 bh-net"
        ctr network create bh-net >/dev/null 2>&1 || warn "创建网络 bh-net 失败（容器仍可独立运行）"
    }
}

ct_ensure_volume() {
    ctr volume inspect "$1" >/dev/null 2>&1 || {
        info "创建数据卷 $1"
        ctr volume create "$1" >/dev/null 2>&1 || { warn "创建数据卷 $1 失败"; return 1; }
    }
}

# ---------- OpenObserve 口令（与 bh-server 注入共用） ----------
OO_CONTAINER="bh-openobserve"
OO_PORT=5082
OO_CPORT=5080
OO_VOLUME="bh-openobserve-data"
OO_IMAGE="openobserve/openobserve:latest"
OO_MIRROR="docker.m.daocloud.io/openobserve/openobserve:latest"
OO_USER="root@localhost.com"
OO_PASS_FILE="$DATA_HOME/openobserve-password.txt"

# 口令规则：8-128 位，含小写/大写/数字/特殊字符。只用 ASCII 安全字符集。
oo_gen_password() {
    # 字符集避开 shell/dotenv 特殊字符：$ 会被 sh source 时展开（连 $$ 变 PID）、
    # # 在行首/空格后是注释、反引号与 \ 会转义、引号会截断。只留字母数字 + @%+=，
    # 这些在 `set -a; . server.env` 和 systemd EnvironmentFile 下都是字面值。
    local chars='ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789@%+=_-' pw="" i c
    while :; do
        pw=""
        i=0
        while [ "$i" -lt 32 ]; do
            c="${chars:$(( $(od -An -N1 -tu1 /dev/urandom 2>/dev/null | tr -d ' ') % ${#chars} )):1}"
            pw="$pw$c"; i=$((i + 1))
        done
        case "$pw" in
            *[a-z]*)
                case "$pw" in
                    *[A-Z]*)
                        case "$pw" in
                            *[0-9]*)
                                case "$pw" in
                                    *[!a-zA-Z0-9]*) printf '%s' "$pw"; return 0 ;;
                                esac ;;
                        esac ;;
                esac ;;
        esac
    done
}

oo_strong_password() {
    local p="$1"
    [ "${#p}" -ge 8 ] && [ "${#p}" -le 128 ] || return 1
    case "$p" in
        *[a-z]*)
            case "$p" in
                *[A-Z]*)
                    case "$p" in
                        *[0-9]*)
                            case "$p" in
                                *[!a-zA-Z0-9]*) return 0 ;;
                            esac ;;
                    esac ;;
            esac ;;
    esac
    return 1
}

# 把口令写进一个 env 文件（存在则替换该行，不存在则追加）；macOS/GNU sed -i 行为不同，用临时文件规避。
# 口令字符集只含字母数字 + @%+=_-（见 oo_gen_password），这些字符在
# `set -a; . env文件`（macOS launch.sh）和 systemd EnvironmentFile（Linux）下都是字面值，
# 裸写即可；绝不能含 $ 或 # —— 老版本口令含 $$ 被 shell 展开成 PID，导致推送 401。
oo_inject_env() {
    local env_file="$1" pw="$2" tmp
    mkdir -p "$(dirname "$env_file")" 2>/dev/null
    touch "$env_file"; chmod 0600 "$env_file" 2>/dev/null
    if grep -q '^OpenObserve__Password=' "$env_file" 2>/dev/null; then
        tmp="${env_file}.oo.tmp"
        grep -v '^OpenObserve__Password=' "$env_file" > "$tmp" 2>/dev/null
        printf 'OpenObserve__Password=%s\n' "$pw" >> "$tmp"
        mv "$tmp" "$env_file"
    else
        printf '\n# OpenObserve 推指标/日志用（与容器 root 口令一致，由 bh openobserve install 生成）\nOpenObserve__Password=%s\n' "$pw" >> "$env_file"
    fi
}

oo_get_password() {
    local p=""
    if [ -f "$OO_PASS_FILE" ]; then
        p="$(tr -d '\r\n' < "$OO_PASS_FILE" 2>/dev/null)"
        if [ -n "$p" ] && oo_strong_password "$p"; then
            # 口令已存在：仍要确保两个 env 文件都注入（老版本只注入了 server.env，
            # webui.env 漏掉会导致 WebUI 推日志/指标 401）
            oo_inject_env "$CONFIG_DIR/server.env" "$p"
            oo_inject_env "$CONFIG_DIR/webui.env" "$p"
            printf '%s' "$p"; return 0
        fi
        [ -n "$p" ] && warn "现有口令强度不足（需大小写+数字+特殊字符），重新生成"
    fi
    p="$(oo_gen_password)"
    mkdir -p "$DATA_HOME" 2>/dev/null
    printf '%s' "$p" > "$OO_PASS_FILE" && chmod 0600 "$OO_PASS_FILE" 2>/dev/null
    # 注入 server.env 和 webui.env：两边的 launch.sh（mac）/ EnvironmentFile（linux）都会加载。
    # 两个服务都向 :5082 推日志/指标（Baihua.Web/Program.cs 读 OpenObserve:Password），漏一个就 401。
    oo_inject_env "$CONFIG_DIR/server.env" "$p"
    oo_inject_env "$CONFIG_DIR/webui.env" "$p"
    info "已生成 root 口令 -> ${OO_PASS_FILE}（并注入 server.env + webui.env，重启 server/webui 生效）"
    printf '%s' "$p"
}

# ---------- Open WebUI 常量 ----------
OW_CONTAINER="bh-open-webui"
OW_PORT=8080
OW_NETWORK="bh-net"
OW_VOLUME="bh-openwebui-data"
OW_IMAGE="ghcr.io/open-webui/open-webui:v0.13.5"
OW_MIRROR="ghcr.nju.edu.cn/open-webui/open-webui:v0.13.5"
# 百花后端端口：Open WebUI 默认经它拉模型列表（/mg/ai/v1）
OW_API_PORT="${BAIHUA_API_PORT:-8788}"

# 容器内访问宿主的别名：Podman 提供 host.containers.internal，Docker/OrbStack 用
# host.docker.internal。用错名字会导致容器里 DNS 解析失败、界面显示「暂无可用模型」。
ct_host_alias() {
    ct_detect_runtime 2>/dev/null || true
    case "${CT_RUNTIME:-}" in
        podman) printf 'host.containers.internal' ;;
        *)      printf 'host.docker.internal' ;;
    esac
}

# Open WebUI 的模型来源地址：默认百花网关（OpenAI 兼容 /mg/ai/v1）。
# 需要直连其它 OpenAI 服务时用 BAIHUA_OW_OPENAI_BASE 覆盖（须含 /v1）。
ow_api_base() {
    if [ -n "${BAIHUA_OW_OPENAI_BASE:-}" ]; then
        printf '%s' "$BAIHUA_OW_OPENAI_BASE"
        return 0
    fi
    printf 'http://%s:%s/mg/ai/v1' "$(ct_host_alias)" "$OW_API_PORT"
}

# Open WebUI 0.13 起把「连接」配置整体搬进了 webui.db 的 config 表（key/value），
# 且取连接走 Config 层；ENABLE_PERSISTENT_CONFIG=false 只挡住「写回」，挡不住老数据卷里
# 已经存在的那几行。老卷残留的 https://api.openai.com/v1 + dummy key 会让界面永远显示
# 「暂无可用模型」（请求打到 OpenAI、401 后列表为空），改 env 也不生效。
# 这里在每次启动时把这几行对齐到当前网关；返回 0=有改动（需重启容器让内存配置重载）。
ow_align_db_config() {
    local base key out
    [ "$(ct_state "$OW_CONTAINER" 2>/dev/null)" = running ] || return 1
    base="$(ow_api_base)"
    key="${BAIHUA_OW_OPENAI_KEY:-dummy}"
    out="$(ctr exec -i "$OW_CONTAINER" python - "$base" "$key" <<'PY' 2>/dev/null
import json, sqlite3, sys, time

db = '/app/backend/data/webui.db'
base, key = sys.argv[1], sys.argv[2]
pairs = [
    ('openai.api_base_urls', [base]),
    ('openai.api_keys', [key]),
    ('rag.openai.api_base_url', base),
    ('rag.openai.api_key', key),
]
try:
    con = sqlite3.connect(db, timeout=20)
    con.execute('PRAGMA busy_timeout=20000')
    if not con.execute("select 1 from sqlite_master where type='table' and name='config'").fetchone():
        print('skip')
        raise SystemExit(0)
except Exception:
    print('skip')
    raise SystemExit(0)

changed = 0
for k, v in pairs:
    row = con.execute('select value from config where key=?', (k,)).fetchone()
    cur = json.loads(row[0]) if row and row[0] else None
    if cur == v:
        continue
    nv = json.dumps(v, ensure_ascii=False)
    if row:
        con.execute('update config set value=?, updated_at=? where key=?', (nv, int(time.time()), k))
    else:
        con.execute('insert into config(key,value,updated_at) values(?,?,?)', (k, nv, int(time.time())))
    changed += 1
con.commit()
print('changed:%d' % changed)
PY
)"
    case "$out" in
        changed:0) return 1 ;;
        changed:*) return 0 ;;
        *)         return 1 ;;
    esac
}

# 对齐配置并在确有改动时重启容器（Config 在启动时读入内存，改库必须重启才生效）。
ow_sync_db_config() {
    ow_align_db_config || return 0
    info "同步模型连接配置（webui.db -> $(ow_api_base)），重启容器 ..."
    ctr container restart "$OW_CONTAINER" >/dev/null 2>&1 || return 0
    ct_wait_port "$OW_PORT" 120 || warn "重启后 120s 内 :$OW_PORT 未就绪（bh open-webui logs 看日志）"
}

# ---------- 容器创建 ----------
ow_new_container() {
    local image="$1" ov_env="" err attempt base
    ct_ensure_network
    ct_ensure_volume "$OW_VOLUME" || return 1
    # 模型来源：
    #  - 有本机 OVMS 容器（Windows 方案）→ 直连 ovms-gpu:8000/v1，经容器名互访；
    #  - 其它平台（mac/linux 原生）→ 连百花网关 /mg/ai/v1，网关再路由到本机 MLX / 算力池 / 云端。
    # 不设这个变量时 Open WebUI 界面上是「暂无可用模型 / 连接 AI 服务后即可开始对话」。
    if [ -n "$(ct_state ovms-gpu 2>/dev/null)" ]; then
        ov_env=" -e ENABLE_OPENAI_API=true -e OPENAI_API_BASE_URL=http://ovms-gpu:8000/v1 -e RAG_OPENAI_API_BASE_URL=http://ovms-gpu:8000/v1"
        ctr network connect bh-net ovms-gpu >/dev/null 2>&1 || true
    else
        base="$(ow_api_base)"
        ov_env=" -e ENABLE_OPENAI_API=true -e OPENAI_API_BASE_URL=$base -e RAG_OPENAI_API_BASE_URL=$base"
        info "模型来源：百花网关 $base"
    fi
    info "创建容器 $OW_CONTAINER ..."
    # 与 openobserve 同样：保留真实报错 + 失败重试一次（首次拉镜像后偶发 run 失败）
    for attempt in 1 2; do
        # shellcheck disable=SC2086
        # 绑 0.0.0.0 让局域网设备（手机等）也能打开 AI 对话页；只绑 loopback 时
        # 局域网访问会落到 nginx 默认站点 :8080，看到的是 nginx 欢迎页而非对话页。
        # 代价：WEBUI_AUTH=false 下内网任何人可访问，家庭内网可接受；公网部署请自行加认证/防火墙。
        # ENABLE_PERSISTENT_CONFIG=false：否则 Open WebUI 把连接配置持久化进 webui.db，
        # 数据库里的旧值（如 api.openai.com/v1）会盖过 OPENAI_API_BASE_URL，导致界面
        # 一直显示「暂无可用模型」。关掉后每次启动都按环境变量取连接，改 env 即生效。
        # 代价：在 UI 里改「连接」不会跨重启保留（本机就该以 bh 配置为准）。
        err="$(ctr run -d --name "$OW_CONTAINER" --network "$OW_NETWORK" --restart always \
            -p "$OW_PORT:8080" -v "$OW_VOLUME:/app/backend/data" \
            -e ENABLE_OLLAMA_API=false -e OLLAMA_BASE_URL=http://localhost:1 \
            -e OPENAI_API_KEY="${BAIHUA_OW_OPENAI_KEY:-dummy}" \
            -e RAG_OPENAI_API_KEY="${BAIHUA_OW_OPENAI_KEY:-dummy}" \
            -e RAG_EMBEDDING_ENGINE=openai -e RAG_EMBEDDING_MODEL=qwen3-embedding-0.6b \
            -e VIDEO_GENERATION_TIMEOUT=3600 -e HF_HUB_OFFLINE=1 -e TRANSFORMERS_OFFLINE=1 \
            -e ENABLE_PERSISTENT_CONFIG=false \
            -e WEBUI_AUTH=false $ov_env "$image" 2>&1)"
        [ -n "$(ct_state "$OW_CONTAINER" 2>/dev/null)" ] && return 0
        if [ "$attempt" = 1 ]; then
            warn "创建容器失败，2 秒后重试：${err}"
            sleep 2
        else
            warn "创建容器失败：${err}"
            return 1
        fi
    done
}

oo_new_container() {
    local image="$1" pw="$2" err attempt
    ct_ensure_volume "$OO_VOLUME" || return 1
    info "创建容器 $OO_CONTAINER ..."
    # 首次拉镜像刚结束时 docker engine 偶发 run 失败（镜像层尚未完全就绪），
    # 保留真实报错并自动重试一次；两次都失败才放弃
    for attempt in 1 2; do
        err="$(ctr run -d --name "$OO_CONTAINER" --restart always \
            -p "127.0.0.1:$OO_PORT:$OO_CPORT" -v "$OO_VOLUME:/data" \
            -e "ZO_ROOT_USER_EMAIL=$OO_USER" -e "ZO_ROOT_USER_PASSWORD=$pw" \
            -e ZO_DATA_DIR=/data -e ZO_TELEMETRY=false -e TZ=Asia/Shanghai \
            "$image" 2>&1)"
        # 以容器是否真实存在为准（docker run 的 stdout/stderr 归属各运行时不同）
        if [ -n "$(ct_state "$OO_CONTAINER" 2>/dev/null)" ]; then return 0; fi
        if [ "$attempt" = 1 ]; then
            warn "创建容器失败，2 秒后重试：${err}"
            sleep 2
        else
            warn "创建容器失败：${err}"
            return 1
        fi
    done
}

# ---------- 生命周期 ----------
ct_start() {
    local kind="$1" name port state img mirror pw hint
    if [ "$kind" = open-webui ]; then
        name="$OW_CONTAINER"; port="$OW_PORT"; img="$OW_IMAGE"; mirror="$OW_MIRROR"; hint="AI 对话页"
    else
        name="$OO_CONTAINER"; port="$OO_PORT"; img="$OO_IMAGE"; mirror="$OO_MIRROR"; hint="观测栈"
    fi
    if ! ct_available; then ct_install_hint; warn "$hint 可选，不影响核心功能"; return; fi

    # openobserve 每次都同步口令到 server.env + webui.env（幂等）：
    # 老版本只注入了 server.env，WebUI 推日志/指标会 401；重新 install 即可补齐
    [ "$kind" = openobserve ] && oo_get_password >/dev/null 2>&1

    state="$(ct_state "$name")"
    if [ "$state" = running ] && ct_port_open "$port"; then
        # 已运行不等于配置对：老数据卷里可能还留着 api.openai.com 的连接（见 ow_align_db_config）
        [ "$kind" = open-webui ] && ow_sync_db_config
        info "已在运行 http://127.0.0.1:$port"; return
    fi
    if [ "$state" = running ] && ! ct_port_open "$port"; then
        warn "容器在跑但 :$port 未监听（启动中？bh $kind status 确认）"; return
    fi
    if [ -z "$state" ]; then
        info "容器未创建，首次安装（拉镜像 + 建容器）..."
        img="$(ct_ensure_image "$img" "$mirror" "$kind")" || return
        if [ "$kind" = open-webui ]; then
            ow_new_container "$img" || return
        else
            pw="$(oo_get_password)" || { warn "拿不到 root 口令，取消创建"; return; }
            oo_new_container "$img" "$pw" || return
        fi
    else
        info "启动容器 $name ..."
        ctr container start "$name" >/dev/null 2>&1 || {
            warn "启动失败（bh $kind logs 看日志）"; return
        }
    fi
    if ct_wait_port "$port" 120; then
        if [ "$kind" = openobserve ]; then
            info "就绪 http://127.0.0.1:${port}（账号 ${OO_USER}，口令见 ${OO_PASS_FILE}；需 bh restart server 注入）"
        else
            # 首次启动时 config 表刚建出来，这里再对齐一次（新卷是空表，值等于 env，不会重启）
            ow_sync_db_config
            info "就绪 http://127.0.0.1:$port"
        fi
    else
        warn "120s 内 :$port 未就绪（bh $kind logs 看日志）"
    fi
}

ct_stop() {
    local kind="$1" name
    if ! ct_available; then warn "未找到容器运行时"; return; fi
    if [ "$kind" = open-webui ]; then name="$OW_CONTAINER"; else name="$OO_CONTAINER"; fi
    [ -n "$(ct_state "$name")" ] || { info "容器不存在"; return; }
    ctr container stop "$name" >/dev/null 2>&1 || true
    ctr container rm -f "$name" >/dev/null 2>&1 || true
    local vol; if [ "$kind" = open-webui ]; then vol="$OW_VOLUME"; else vol="$OO_VOLUME"; fi
    info "已停止并移除容器（数据卷 $vol 保留，重装不丢数据）"
}

ct_logs() {
    local kind="$1" n="${2:-50}" name
    if ! ct_available; then warn "未找到容器运行时"; return; fi
    if [ "$kind" = open-webui ]; then name="$OW_CONTAINER"; else name="$OO_CONTAINER"; fi
    [ -n "$(ct_state "$name")" ] || { warn "容器不存在"; return; }
    ctr logs --tail "$n" "$name" 2>&1
}

ct_status() {
    local kind="$1" name port vol state
    if [ "$kind" = open-webui ]; then name="$OW_CONTAINER"; port="$OW_PORT"; vol="$OW_VOLUME"; else name="$OO_CONTAINER"; port="$OO_PORT"; vol="$OO_VOLUME"; fi
    if ! ct_available; then
        if [ "$(uname -s)" = "Darwin" ]; then
            info "未找到 docker（建议 brew install orbstack）：观测/对话页不可用"
        else
            info "未找到 podman（建议安装 podman rootless）：观测/对话页不可用"
        fi
        return
    fi
    state="$(ct_state "$name")"
    if [ "$state" = running ] && ct_port_open "$port"; then
        info "RUNNING http://127.0.0.1:${port}（容器 ${name}，数据卷 ${vol}，运行时 $(basename "$CT_BIN" 2>/dev/null || printf '%s' "$CT_BIN")）"
    elif [ "$state" = running ]; then
        info "容器 $name 运行中，:$port 尚未就绪（启动中）"
    elif [ -n "$state" ]; then
        info "容器 ${name} 状态 ${state}（bh ${kind} start 启动）"
    elif ct_port_open "$port"; then
        info ":$port 被容器外进程占用（另一个实例？）"
    else
        info "容器未创建（bh $kind install 安装）"
    fi
}

# $1=kind(open-webui|openobserve) $2=action $3=可选参数
ct_invoke() {
    local kind="$1" action="${2:-status}" arg3="${3:-}"
    case "$action" in
        install)
            if ct_available && [ -n "$(ct_state "$([ "$kind" = open-webui ] && printf '%s' "$OW_CONTAINER" || printf '%s' "$OO_CONTAINER")")" ]; then
                info "容器已存在，直接 start"; ct_start "$kind"; return
            fi
            ct_start "$kind"
            ;;
        start)   ct_start "$kind" ;;
        stop)    ct_stop "$kind" ;;
        restart) ct_stop "$kind"; ct_start "$kind" ;;
        logs)    ct_logs "$kind" "$arg3" ;;
        status)  ct_status "$kind" ;;
        *) warn "用法: bh $kind [install|start|stop|restart|status|logs [n]]" ;;
    esac
}
