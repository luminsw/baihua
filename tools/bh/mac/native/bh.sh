#!/usr/bin/env bash
# bh — 百花 CLI（macOS 原生形态：launchd + SQLite）
#
# 形态说明：
#   - 服务：用户级 LaunchAgent com.baihua.server / com.baihua.webui
#   - 数据：${BAIHUA_HOME}（默认 ~/.baihua）：db/baihua.db、config/*.env、vaults/、logs/
#   - 部署：bh build = dotnet publish 到 $BAIHUA_HOME/bin/<svc>；bh install = 写 launchd 单元
#
# 与 Linux 实现的差别只在"平台层"：systemd → launchd、journald → 日志文件、
# ss → lsof、stat -c → stat -f、xdg-open → open。命令名与 --json 输出保持一致，
# 供 DSH 插件直接消费。
#
# 用法: bh <command> [args]     （bh help 看全部命令）
set -uo pipefail

if [ "$(uname -s)" != "Darwin" ]; then
    printf '[bh] 本脚本只用于 macOS；其他系统请用 tools/bh/bh.sh 的自动分发。\n' >&2
    exit 2
fi

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../.." && pwd -P)"
LOCATOR="$ROOT/tools/bh/locator.sh"

DATA_HOME="${BAIHUA_HOME:-$HOME/.baihua}"
DB_PATH="${BAIHUA_DATABASE_PATH:-$DATA_HOME/db/baihua.db}"
BIN_DIR="$DATA_HOME/bin"
# 发布暂存区：先 publish 到这里，全部成功后才停服并一次性切进 BIN_DIR/<svc>。
# 这样把停服窗口从「整段构建」压到「切换 + 启动」——实测（Mac mini M6）原来 23.6s，
# 构建占了其中 17s 左右，而构建期间服务是完全停着的。
STAGE_DIR="$BIN_DIR/.next"
CONFIG_DIR="$DATA_HOME/config"
LOGS_DIR="$DATA_HOME/logs"
SERVER_PROJECT="$ROOT/services/Baihua.Server/Baihua.Server.csproj"
WEBUI_PROJECT="$ROOT/services/Baihua.Web/Baihua.Web.csproj"
AGENT_DIR="$HOME/Library/LaunchAgents"
SERVICES="server webui"
UID_NUM="$(id -u)"

DOMAIN="gui/$UID_NUM"
ROTATE_MB="${BAIHUA_LOG_ROTATE_MB:-64}"

label_for() { printf 'com.baihua.%s\n' "$1"; }
plist_for() { printf '%s/%s.plist\n' "$AGENT_DIR" "$(label_for "$1")"; }
runscript_for() { printf '%s/%s.launch.sh\n' "$BIN_DIR" "$1"; }
bin_for() {
    case "$1" in
        server) printf '%s/server/bh-server\n' "$BIN_DIR" ;;
        webui)  printf '%s/webui/bh-webui\n' "$BIN_DIR" ;;
        *) return 2 ;;
    esac
}

info() { printf '[%s] %s\n' "${TAG:-bh}" "$*" 2>/dev/null; }
warn() { printf '[%s] %s\n' "${TAG:-bh}" "$*" >&2; }
die()  { printf '[%s] %s\n' "${TAG:-bh}" "$*" >&2; exit 1; }
tag()  { TAG="$1"; }

# 可选容器组件（open-webui / openobserve）共享实现：macOS 用 OrbStack 的 docker CLI。
# 放在输出辅助之后——共享库依赖 info/warn/die 与 DATA_HOME/CONFIG_DIR。
# shellcheck source=../../shared/containers.sh
[ -f "$ROOT/tools/bh/shared/containers.sh" ] && . "$ROOT/tools/bh/shared/containers.sh"
# Apple Silicon 本地推理（MLX），仅 macOS arm64 可用；与容器组件一样按需安装。
# shellcheck source=../../shared/mlx.sh
[ -f "$ROOT/tools/bh/shared/mlx.sh" ] && . "$ROOT/tools/bh/shared/mlx.sh"
# Apple Silicon 视觉理解（MLX-VLM），按需安装；OpenAI 兼容 :8011。
# shellcheck source=../../shared/mlx-vlm.sh
[ -f "$ROOT/tools/bh/shared/mlx-vlm.sh" ] && . "$ROOT/tools/bh/shared/mlx-vlm.sh"

# ---------- .NET SDK 解析 ----------
# 仓库 TFM 统一是 net11.0：构建要 SDK >= 11，运行要 11.x 运行时。
# 开发机常同时存在多个 dotnet 安装（~/.dotnet 的旧 SDK、官方 pkg 的
# /usr/local/share/dotnet、brew 的 libexec），而 PATH 里第一个不一定带 SDK 11。
# 只信 `command -v dotnet` 的后果：publish 阶段翻成一串 NETSDK1045（看不出根因），
# 启动时缺 11.0 运行时的报错也不会提"装错了 dotnet"。
# 这里按"哪个安装里真有 SDK >= 11"挑根目录，并把选中安装放回 PATH/DOTNET_ROOT。
DOTNET_MIN_MAJOR="${BAIHUA_DOTNET_MIN_MAJOR:-11}"
DOTNET_ROOT_RESOLVED=""
DOTNET_VERSION_RESOLVED=""
# 解析前的 PATH 上的 dotnet（用于提示"你 shell 里那个不是 bh 用的这个"）
DOTNET_ON_PATH_BEFORE="$(command -v dotnet 2>/dev/null || true)"

# 软链换成真实路径（bash 3.2 的 readlink 没有 -f）
phys_dir() {
    local p="$1" target
    while [ -L "$p" ]; do
        target="$(readlink "$p")"
        case "$target" in
            /*) p="$target" ;;
            *)  p="$(dirname "$p")/$target" ;;
        esac
    done
    ( cd "$(dirname "$p")" 2>/dev/null && pwd -P )
}

# 候选 dotnet 根目录（去重）：显式环境变量 > PATH 上的 dotnet > 常见安装位置
dotnet_candidates() {
    local c first=""
    first="$(command -v dotnet 2>/dev/null)" || first=""
    for c in "${BAIHUA_DOTNET_ROOT:-}" "${DOTNET_ROOT:-}" "$first" \
             /usr/local/share/dotnet /usr/local/share/dotnet/x64 \
             /opt/homebrew/opt/dotnet/libexec /usr/local/opt/dotnet/libexec \
             "$HOME/.dotnet" /usr/share/dotnet; do
        [ -n "$c" ] || continue
        if [ -d "$c" ] && [ -x "$c/dotnet" ]; then
            ( cd "$c" 2>/dev/null && pwd -P )
        elif [ -x "$c" ] && [ ! -d "$c" ]; then
            # PATH 上的 dotnet 可执行文件：取它所在的安装根
            phys_dir "$c"
        fi
    done | awk 'NF && !seen[$0]++'
}

# 该安装里最高的 SDK 主版本（只有运行时、没装 SDK 时输出空）
dotnet_sdk_major() {
    "$1/dotnet" --list-sdks 2>/dev/null | sed -n 's/^\([0-9][0-9]*\)\..*/\1/p' | sort -n | tail -n 1
}

# 选中安装并导出 PATH/DOTNET_ROOT；返回 0 表示选中的安装带 SDK >= 要求。
# 找不到合格安装时仍记住现有安装（让 require_dotnet / doctor 报得出真实版本）。
resolve_dotnet() {
    local root major fallback="" fallback_version=""
    if [ -z "$DOTNET_ROOT_RESOLVED" ]; then
        while IFS= read -r root; do
            [ -n "$root" ] || continue
            major="$(dotnet_sdk_major "$root")"
            [ -n "$major" ] || continue
            if [ "$major" -ge "$DOTNET_MIN_MAJOR" ] 2>/dev/null; then
                DOTNET_ROOT_RESOLVED="$root"
                DOTNET_VERSION_RESOLVED="$("$root/dotnet" --version 2>/dev/null)"
                break
            fi
            [ -n "$fallback" ] || { fallback="$root"; fallback_version="$("$root/dotnet" --version 2>/dev/null)"; }
        done <<EOF
$(dotnet_candidates)
EOF
        [ -n "$DOTNET_ROOT_RESOLVED" ] || { DOTNET_ROOT_RESOLVED="$fallback"; DOTNET_VERSION_RESOLVED="$fallback_version"; }
    fi
    [ -n "$DOTNET_ROOT_RESOLVED" ] || return 1
    if [ "$(command -v dotnet 2>/dev/null)" != "$DOTNET_ROOT_RESOLVED/dotnet" ]; then
        export PATH="$DOTNET_ROOT_RESOLVED:$PATH"
    fi
    export DOTNET_ROOT="$DOTNET_ROOT_RESOLVED"
    major="$(dotnet_sdk_major "$DOTNET_ROOT_RESOLVED")"
    [ "${major:-0}" -ge "$DOTNET_MIN_MAJOR" ] 2>/dev/null
}

# launchd / cron 这类没有登录 shell PATH 的场景先补一个便宜的兜底，保证 `dotnet` 可执行；
# 精确挑"哪套安装带 SDK 11"留给 require_dotnet / doctor / render_*（按需解析），
# 免得 bh status 这种高频命令每条都多花一次 dotnet 启动。
if ! command -v dotnet >/dev/null 2>&1; then
    for c in "$HOME/.dotnet" /usr/local/share/dotnet; do
        if [ -x "$c/dotnet" ]; then export DOTNET_ROOT="$c"; export PATH="$c:$PATH"; break; fi
    done
fi

usage() {
    cat <<'EOF'
bh — 百花 macOS 原生服务管理（launchd + SQLite）

用法: bh <command> [args]

服务生命周期
  bh install [--no-load]     安装 CLI 定位器 + launchd 单元 + 桌面入口「百花」
  bh build [server|webui|all] 发布 .NET 产物到 $BAIHUA_HOME/bin（会先停对应服务）
  bh deploy                  依次 build → install → start
  bh start|stop|restart [server|webui]   控制服务（省略 = 全部；start/restart 缺产物时自动构建）
  bh status [--json]         服务状态 / HTTP 健康 / 数据库路径（--json 供 DSH 插件消费）
  bh doctor [--json]         体检（--json 输出 checks[]，供 DSH 卡片）
  bh logs <server|webui> [n] [-f]   日志文件（-f 跟随）

数据
  bh backup [目录]           冷备份 $BAIHUA_HOME（要求服务已停止；默认 ./backup/）
  bh restore <archive> [-y]  从备份恢复（旧目录改名保留；需确认）
  bh db-migrate [--rewrite-prefix OLD=NEW]  把 PostgreSQL 的 baihua 库迁移到 SQLite

入口 / 升级
  bh dashboard               取 CLI token 并打开 WebUI
  bh proxy install           配置 Homebrew nginx（:80 反代 WebUI 5177 + API 8788）
  bh update                  git pull --ff-only + build + restart
  bh uninstall [--purge]     停服务、删单元与定位器（--purge 同时删数据，慎用）

可选容器组件（macOS 用 OrbStack 提供的 docker CLI，未装仅降级）
  bh open-webui [install|start|stop|restart|status|logs [n]]
                             AI 对话页（容器 bh-open-webui，:8080）
  bh openobserve [install|start|stop|restart|status|logs [n]]
                             指标/日志后端（容器 bh-openobserve，:5082）

Apple Silicon 本地推理（仅 M 系列 mac，替代 Windows 的 OVMS）
  bh mlx install             装 mlx-lm + 下载模型 + launchd 托管（OpenAI 兼容 :8010）
  bh mlx start|stop|restart|status
  bh mlx logs [n]            查看推理服务日志（含模型下载进度）
  bh mlx model <name>        切换模型（默认 mlx-community/Qwen3-4B-4bit）
  bh mlx-vlm install         装 mlx-vlm + 下载视觉模型 + launchd 托管（OpenAI 兼容 :8011）
  bh mlx-vlm start|stop|restart|status
  bh mlx-vlm logs [n]        查看视觉推理日志（含模型下载进度）

Windows 专有（macOS 上明确报错，避免误以为未实现）
  bh lan on|off              局域网 :80 入口 —— macOS 用 bh proxy install 或路由器端口映射
  bh autostart on|off        登录自启 —— macOS 由 plist 的 RunAtLoad 提供

环境变量
  BAIHUA_HOME                数据目录（默认 ~/.baihua）
  BAIHUA_DATABASE_PATH       SQLite 文件（默认 $BAIHUA_HOME/db/baihua.db）
  BAIHUA_REPO                仓库根（定位器用；默认自动查找）
  BAIHUA_PUBLISH_SELF_CONTAINED=1  发布自包含产物（目标机无需装 .NET 运行时）
  BAIHUA_LOG_ROTATE_MB      日志轮换阈值（默认 64；bh start/restart 时检查，保留 5 份）
  BAIHUA_START_TIMEOUT      bh start/restart 等待接口就绪的秒数（默认 60）
EOF
}

# ---------- 平台基础 ----------

validate_service() {
    case "$1" in
        server|webui) ;;
        "") ;;
        *) die "未知服务: $1（可用: server / webui）" ;;
    esac
}

plist_installed() { [ -f "$(plist_for "$1")" ]; }
service_loaded() { launchctl print "$DOMAIN/$(label_for "$1")" >/dev/null 2>&1; }
service_active() { service_loaded "$1" && grep -q 'state = running' <<< "$(launchctl print "$DOMAIN/$(label_for "$1")" 2>/dev/null)"; }

git_head() { ( cd "$ROOT" && git rev-parse --short HEAD 2>/dev/null ) || echo unknown; }
git_branch() { ( cd "$ROOT" && git rev-parse --abbrev-ref HEAD 2>/dev/null ) || echo unknown; }
git_dirty() {
    local dirty=false
    if command -v git >/dev/null 2>&1 && [ -d "$ROOT/.git" ] \
        && [ -n "$(cd "$ROOT" && git status --porcelain --untracked-files=no 2>/dev/null)" ]; then
        dirty=true
    fi
    printf '%s\n' "$dirty"
}

json_escape() {
    local s="$1"
    s="${s//\\/\\\\}"
    s="${s//\"/\\\"}"
    s="${s//$'\n'/\\n}"
    s="${s//$'\r'/}"
    s="${s//$'\t'/\\t}"
    printf '%s' "$s"
}

port_listening() {
    lsof -nP -iTCP:"$1" -sTCP:LISTEN >/dev/null 2>&1
}

# 打印监听该端口的进程：形如 bh-server(1234)；拿不到时输出空串。
# 用途同 Linux 版：doctor 里区分「自己的服务在跑」与「外来进程占着端口」，
# 只看端口监听与否会把 dotnet run / 别的服务误当成自己的实例。
# lsof -F pc 的字段输出是 p<pid> / c<命令名> 交替，取第一组即可。
port_owner() {
    local port="$1" pid="" name="" line
    while IFS= read -r line; do
        case "$line" in
            p*) [ -z "$pid" ] && pid="${line#p}" ;;
            c*) [ -z "$name" ] && name="${line#c}" ;;
        esac
        [ -n "$pid" ] && [ -n "$name" ] && break
    done <<EOF
$(lsof -nP -iTCP:"$port" -sTCP:LISTEN -F pc 2>/dev/null | head -n 4)
EOF
    [ -n "$name" ] || return 0
    printf '%s(%s)' "$name" "${pid:-?}"
}

file_bytes() {
    [ -f "$1" ] || { printf '0\n'; return; }
    stat -f '%z' "$1" 2>/dev/null || printf '0\n'
}

human_bytes() {
    local bytes="${1:-0}"
    if [ "$bytes" -ge 1073741824 ] 2>/dev/null; then
        awk -v b="$bytes" 'BEGIN { printf "%.1fG", b/1073741824 }'
    elif [ "$bytes" -ge 1048576 ] 2>/dev/null; then
        awk -v b="$bytes" 'BEGIN { printf "%.1fM", b/1048576 }'
    elif [ "$bytes" -ge 1024 ] 2>/dev/null; then
        awk -v b="$bytes" 'BEGIN { printf "%.1fK", b/1024 }'
    else
        printf '%sB\n' "$bytes"
    fi
}

check_http() { curl -fsS --max-time 3 "$1" >/dev/null 2>&1; }

# 等 <url> 可用（最多 <秒>）；把"启动完成"从"进程已拉起"变成"接口真的能访问"
wait_http() {
    local url="$1" secs="${2:-60}" i=0
    while [ "$i" -lt "$secs" ]; do
        check_http "$url" && return 0
        i=$((i + 1))
        sleep 1
    done
    return 1
}

health_url_for() {
    case "$1" in
        server) printf 'http://127.0.0.1:8788/health\n' ;;
        webui)  printf 'http://127.0.0.1:5177/\n' ;;
    esac
}

primary_ip() {
    local iface ip
    for iface in en0 en1 en2; do
        ip="$(ipconfig getifaddr "$iface" 2>/dev/null)"
        [ -n "$ip" ] && { printf '%s\n' "$ip"; return 0; }
    done
    return 1
}

lan_cidr() {
    local ip; ip="$(primary_ip)" || return 1
    printf '%s.0/24\n' "${ip%.*}"
}

require_dotnet() {
    if ! resolve_dotnet; then
        local hint="curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel ${DOTNET_MIN_MAJOR}.0"
        if [ -n "${DOTNET_ROOT_RESOLVED:-}" ]; then
            warn "找到的 dotnet 最高只有 SDK ${DOTNET_VERSION_RESOLVED:-?}：${DOTNET_ROOT_RESOLVED}"
            warn "已检查：$(dotnet_candidates | tr '\n' ' ')"
            die "构建需要 .NET SDK ${DOTNET_MIN_MAJOR}+（仓库 TFM 为 net${DOTNET_MIN_MAJOR}.0）。安装：$hint"
        fi
        die "未找到 dotnet。安装 .NET SDK ${DOTNET_MIN_MAJOR}：$hint"
    fi
    if [ -n "$DOTNET_ON_PATH_BEFORE" ] && [ "$DOTNET_ON_PATH_BEFORE" != "$DOTNET_ROOT_RESOLVED/dotnet" ]; then
        info "dotnet ${DOTNET_VERSION_RESOLVED}（${DOTNET_ROOT_RESOLVED}）；PATH 上原先是 $DOTNET_ON_PATH_BEFORE"
    fi
}

ensure_built_services() {
    local target="${1:-all}" svc bin missing=""
    for svc in $SERVICES; do
        [ "$target" = all ] || [ "$target" = "$svc" ] || continue
        bin="$(bin_for "$svc")"
        [ -x "$bin" ] || missing="$missing $svc"
    done
    [ -n "$missing" ] || return 0
    tag build
    info "缺少发布产物（${missing# }），先自动构建"
    for svc in $missing; do
        build_services "$svc"
    done
}

# ---------- launchd 单元 ----------

# launchd 不支持 EnvironmentFile，用一层 wrapper 把 $DATA_HOME/config/<svc>.env 带进进程
render_runscript() {
    local svc="$1" out env_file bin dotnet_home=""
    out="$(runscript_for "$svc")"; env_file="$CONFIG_DIR/$svc.env"; bin="$(bin_for "$svc")"
    # 运行时同样要 11.x：把 bh 选中的 dotnet 安装写死进 wrapper，
    # 否则 launchd 的默认 DOTNET_ROOT（~/.dotnet）只有旧 SDK 时，服务起不来还看不出原因。
    resolve_dotnet >/dev/null 2>&1 && dotnet_home="$DOTNET_ROOT_RESOLVED"
    mkdir -p "$BIN_DIR"
    {
        printf '#!/bin/bash\n'
        printf '# 由 bh install 生成，勿手改；改配置请编辑 %s\n' "$env_file"
        printf 'set -a\n'
        printf '[ -f "%s" ] && . "%s"\n' "$env_file" "$env_file"
        printf 'set +a\n'
        if [ -n "$dotnet_home" ]; then
            printf 'if [ -x "%s/dotnet" ]; then export DOTNET_ROOT="%s"; export PATH="%s:$PATH"; fi\n' \
                "$dotnet_home" "$dotnet_home" "$dotnet_home"
        else
            printf 'if [ -z "${DOTNET_ROOT:-}" ] && [ -x "$HOME/.dotnet/dotnet" ]; then export DOTNET_ROOT="$HOME/.dotnet"; fi\n'
            printf 'export PATH="${DOTNET_ROOT:-/usr/local/share/dotnet}:$PATH"\n'
        fi
        printf 'export BAIHUA_HOME="%s"\n' "$DATA_HOME"
        printf 'export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1\n'
        if [ "$svc" = server ]; then
            printf 'export BAIHUA_DATABASE_PATH="%s"\n' "$DB_PATH"
            printf 'export ASPNETCORE_URLS="${ASPNETCORE_URLS:-http://0.0.0.0:8788}"\n'
        else
            printf 'export WEBUI_CONFIG_DIR="%s"\n' "$DATA_HOME"
            printf 'export ASPNETCORE_URLS="${ASPNETCORE_URLS:-http://0.0.0.0:5177}"\n'
            printf 'export BaihuaServer__BaseUrl="${BaihuaServer__BaseUrl:-http://127.0.0.1:8788/}"\n'
            # 登录时 launchd 同时拉起两个单元（RunAtLoad），webui 可能先于 server 就绪；
            # 先等后端 /health 再 exec，避免首屏 502 / 白屏。server 起不来时也照常启动，
            # 由 plist 的 KeepAlive 与页面自身重试兜底，因此超时只告警。
            printf 'i=0\n'
            printf 'while [ "$i" -lt 30 ]; do\n'
            printf '    /usr/bin/curl -fsS -m 1 "http://127.0.0.1:8788/health" >/dev/null 2>&1 && break\n'
            printf '    i=$((i + 1))\n'
            printf '    sleep 1\n'
            printf 'done\n'
            printf '[ "$i" -lt 30 ] || echo "[bh] webui: 等待 server:8788 超时（30s），仍然启动"\n'
        fi
        printf 'cd "%s" || exit 1\n' "$(dirname "$bin")"
        printf 'exec "%s"\n' "$bin"
    } > "$out"
    chmod 0700 "$out" || die "无法写入 $out"
}

render_plist() {
    local svc="$1" plist label runscript dotnet_home="$HOME/.dotnet"
    plist="$(plist_for "$svc")"; label="$(label_for "$svc")"; runscript="$(runscript_for "$svc")"
    # 用 bh 解析出的安装（通常带 11.x 运行时）覆盖默认的 ~/.dotnet，避免
    # "构建用 SDK 11、运行却指向只有 SDK 10 的目录"这类跨安装错配。
    resolve_dotnet >/dev/null 2>&1 && [ -n "$DOTNET_ROOT_RESOLVED" ] && dotnet_home="$DOTNET_ROOT_RESOLVED"
    if [ ! -x "$dotnet_home/dotnet" ]; then dotnet_home="$HOME/.dotnet"; fi
    mkdir -p "$AGENT_DIR"
    cat > "$plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>Label</key>
    <string>${label}</string>
    <key>ProgramArguments</key>
    <array>
        <string>/bin/bash</string>
        <string>${runscript}</string>
    </array>
    <key>RunAtLoad</key>
    <true/>
    <key>KeepAlive</key>
    <dict>
        <key>SuccessfulExit</key>
        <false/>
    </dict>
    <key>ThrottleInterval</key>
    <integer>5</integer>
    <key>ProcessType</key>
    <string>Background</string>
    <key>WorkingDirectory</key>
    <string>$(dirname "$(bin_for "$svc")")</string>
    <key>StandardOutPath</key>
    <string>${LOGS_DIR}/${svc}.log</string>
    <key>StandardErrorPath</key>
    <string>${LOGS_DIR}/${svc}.log</string>
    <key>EnvironmentVariables</key>
    <dict>
        <key>HOME</key>
        <string>${HOME}</string>
        <key>PATH</key>
        <string>${dotnet_home}:/usr/local/bin:/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin</string>
        <key>LANG</key>
        <string>en_US.UTF-8</string>
        <key>DOTNET_ROOT</key>
        <string>${dotnet_home}</string>
    </dict>
</dict>
</plist>
PLIST
    plutil -lint "$plist" >/dev/null 2>&1 || die "plist 校验失败: $plist"
}

load_service() {
    local svc="$1" plist
    plist="$(plist_for "$svc")"
    plist_installed "$svc" || die "$svc 单元未安装（bh install）"
    if service_loaded "$svc"; then
        return 0
    fi
    launchctl bootstrap "$DOMAIN" "$plist" 2>/dev/null \
        || launchctl load -w "$plist" 2>/dev/null \
        || die "launchctl 加载 $svc 失败（plist: ${plist}）"
}

unload_service() {
    local svc="$1" plist port
    plist="$(plist_for "$svc")"
    if service_loaded "$svc"; then
        launchctl bootout "$DOMAIN/$(label_for "$svc")" 2>/dev/null \
            || launchctl unload -w "$plist" 2>/dev/null \
            || warn "launchctl 卸载 $svc 未成功"
    fi

    # bootout 只表示"停止请求已下发"，进程还要走完优雅退出，端口会短暂仍被占用。
    # 不等它释放就 start，新进程会 bind 失败退出，再由 launchd 按 ThrottleInterval
    # 5s 重试 —— 表现为"启动卡很久才 ready"。这里显式等端口释放（最多 15s）。
    case "$svc" in
        server) port=8788 ;;
        webui)  port=5177 ;;
        *) return 0 ;;
    esac
    local tries=0
    while port_listening "$port" && [ "$tries" -lt 150 ]; do
        sleep 0.1
        tries=$((tries + 1))
    done
    [ "$tries" -ge 150 ] && warn "$svc 端口 $port 15s 后仍被占用（旧进程可能卡在退出）"
    return 0
}

rotate_log() {
    local svc="$1" log="$LOGS_DIR/$1.log" size limit
    [ -f "$log" ] || return 0
    limit=$(( ROTATE_MB * 1024 * 1024 ))
    size="$(file_bytes "$log")"
    if [ "${size:-0}" -gt "$limit" ] 2>/dev/null; then
        mv "$log" "$LOGS_DIR/$svc.$(date +%Y%m%d-%H%M%S).log" 2>/dev/null || true
        # 只保留最近 5 份（文件名由本脚本生成，形如 server.<时间戳>.log，不接受任意输入）
        # shellcheck disable=SC2012
        ls -1t "$LOGS_DIR/$svc".*.log 2>/dev/null | tail -n +6 | while read -r old; do rm -f "$old"; done
        info "日志已轮换：${log}（> ${ROTATE_MB}MB）"
    fi
}

# ---------- 安装 ----------

ensure_mac_profile_path() {
    local bin_dir="$1" profile="$2" label
    case "$profile" in
        "$HOME/.zprofile") label="~/.zprofile" ;;
        "$HOME/.zshrc") label="~/.zshrc" ;;
        *) label="$profile" ;;
    esac
    [ -e "$profile" ] || : > "$profile" 2>/dev/null || true
    if grep -q '\.local/bin' "$profile" 2>/dev/null; then
        info "$bin_dir 已在 ${label}，无需重复写入"
    else
        printf '\nexport PATH="%s:$PATH"\n' "$bin_dir" >> "$profile"
        info "已把 $bin_dir 追加到 ${label}（重新打开终端或 source ${label} 后生效）"
    fi
}

install_cli() {
    tag install
    local bin_dir="${HOME}/.local/bin"
    mkdir -p "$bin_dir" || die "无法创建 $bin_dir"
    install -m 0755 "$LOCATOR" "$bin_dir/bh" || die "安装定位器失败"
    info "已安装 $bin_dir/bh（自包含定位器，仓库改名/移动后无需重装）"
    ensure_mac_profile_path "$bin_dir" "$HOME/.zprofile"
    ensure_mac_profile_path "$bin_dir" "$HOME/.zshrc"
    # 定位器在仓库外执行时靠 BAIHUA_REPO 找仓库；仓库移动后该项自然失效并回退到其它策略
    if ! grep -q '^export BAIHUA_REPO=' "$HOME/.zprofile" 2>/dev/null; then
        printf '\nexport BAIHUA_REPO="%s"\n' "$ROOT" >> "$HOME/.zprofile"
        info "已写入 BAIHUA_REPO=$ROOT 到 ~/.zprofile"
    fi
}

install_desktop_entry() {
    local app_dir="$HOME/Applications/百花.app"
    local contents="$app_dir/Contents"
    local launcher="$contents/MacOS/baihua"
    mkdir -p "$contents/MacOS" "$contents/Resources" || { warn "无法创建 ${app_dir}，跳过桌面入口"; return 0; }

    cat > "$contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>百花</string>
    <key>CFBundleDisplayName</key>
    <string>百花</string>
    <key>CFBundleIdentifier</key>
    <string>com.baihua.launcher</string>
    <key>CFBundleExecutable</key>
    <string>baihua</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleVersion</key>
    <string>1.0</string>
    <key>CFBundleShortVersionString</key>
    <string>1.0</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>NSHighResolutionCapable</key>
    <true/>
</dict>
</plist>
PLIST

    cat > "$launcher" <<'LAUNCHER'
#!/bin/bash
set -u
export PATH="/usr/local/bin:/opt/homebrew/bin:${HOME}/.local/bin:${PATH}"
BH="${HOME}/.local/bin/bh"
if [ ! -x "${BH}" ]; then
    REPO_FILE="${HOME}/.baihua/config/repo"
    if [ -f "${REPO_FILE}" ]; then
        REPO="$(cat "${REPO_FILE}")"
        if [ -x "${REPO}/tools/bh/bh.sh" ]; then
            BH="${REPO}/tools/bh/bh.sh"
        fi
    fi
fi
if [ ! -x "${BH}" ]; then
    osascript -e 'display dialog "未找到百花命令行入口，请先在终端运行 bh install。" buttons {"好"} default button 1 with icon caution' >/dev/null 2>&1 || true
    exit 1
fi

LOG="${BAIHUA_HOME:-${HOME}/.baihua}/logs/launcher.log"
mkdir -p "$(dirname "${LOG}")" 2>/dev/null || true

if ! curl -fsS -m 2 "http://127.0.0.1:5177/" >/dev/null 2>&1; then
    "${BH}" start >> "${LOG}" 2>&1 || true
fi

ready=0
i=0
while [ "$i" -lt 30 ]; do
    if curl -fsS -m 2 "http://127.0.0.1:5177/" >/dev/null 2>&1; then
        ready=1
        break
    fi
    sleep 1
    i=$((i + 1))
done

if [ "$ready" = 1 ] && "${BH}" dashboard >> "${LOG}" 2>&1; then
    exit 0
fi

osascript -e 'display dialog "百花暂时无法打开。请查看 ~/.baihua/logs/launcher.log，或在终端运行 bh doctor。" buttons {"好"} default button 1 with icon caution' >/dev/null 2>&1 || true
exit 1
LAUNCHER
    chmod 0755 "$launcher" || warn "无法设置启动脚本可执行权限: $launcher"

    local icon_src="$ROOT/services/Baihua.Web/wwwroot/logo.png"
    if [ -f "$icon_src" ] && command -v sips >/dev/null 2>&1 && command -v iconutil >/dev/null 2>&1; then
        local iconset="$contents/Resources/AppIcon.iconset"
        rm -rf "$iconset"
        mkdir -p "$iconset"
        local spec size name
        for spec in "16 icon_16x16" "32 icon_16x16@2x" "32 icon_32x32" "64 icon_32x32@2x" \
                    "128 icon_128x128" "256 icon_128x128@2x" "256 icon_256x256" "512 icon_256x256@2x" \
                    "512 icon_512x512" "1024 icon_512x512@2x"; do
            size="${spec%% *}"
            name="${spec#* }"
            sips -z "$size" "$size" "$icon_src" --out "$iconset/$name.png" >/dev/null 2>&1 || true
        done
        iconutil -c icns "$iconset" -o "$contents/Resources/AppIcon.icns" >/dev/null 2>&1 || true
        rm -rf "$iconset"
    fi

    info "已创建桌面入口：${app_dir}（可在启动台/聚焦搜索「百花」打开）"
}

install_services() {
    local no_load=0
    [ "${1:-}" = "--no-load" ] && no_load=1
    tag install

    mkdir -p "$DATA_HOME/db" "$DATA_HOME/config" "$LOGS_DIR" "$BIN_DIR" || die "无法创建 $DATA_HOME 子目录"

    local svc
    for svc in $SERVICES; do
        render_runscript "$svc"
        render_plist "$svc"
    done

    # 定位器（~/.local/bin/bh）在 GUI/DSH 这类不读 ~/.zprofile 的环境里执行时，
    # 靠这个文件找到仓库根；仓库移动后重跑 bh install 即可刷新。
    printf '%s\n' "$ROOT" > "$CONFIG_DIR/repo" 2>/dev/null || warn "无法写入 $CONFIG_DIR/repo"
    [ -f "$CONFIG_DIR/repo" ] && chmod 0600 "$CONFIG_DIR/repo" 2>/dev/null || true

    if [ ! -f "$CONFIG_DIR/server.env" ]; then
        local admin_nets; admin_nets="$(lan_cidr 2>/dev/null || true)"
        {
            cat <<'ENVEOF'
# 百花后端环境变量（bh 重启后生效）
# 每行 KEY=VALUE
# 配对二维码/移动端入口：留空时按本机 IP + 8788 自动探测
#Baihua__PublicBaseUrl=http://192.168.1.10
ENVEOF
            if [ -n "$admin_nets" ]; then
                printf '\n# 家庭局域网访问管理 API / WebUI 实时推送（/hubs/*）\nBAIHUA_ADMIN_ALLOWED_NETS=%s\n' "$admin_nets"
            else
                printf '\n#BAIHUA_ADMIN_ALLOWED_NETS=192.168.1.0/24\n'
            fi
        } > "$CONFIG_DIR/server.env"
        chmod 0600 "$CONFIG_DIR/server.env"
    fi
    [ -f "$CONFIG_DIR/webui.env" ] || { printf '# 百花 WebUI 环境变量\n' > "$CONFIG_DIR/webui.env"; chmod 0600 "$CONFIG_DIR/webui.env"; }

    info "launchd 单元已写入 $AGENT_DIR"
    install_desktop_entry
    if [ "$no_load" = 0 ]; then
        for svc in $SERVICES; do load_service "$svc"; done
        info "服务已加载（RunAtLoad）"
    fi
    info "接下来: bh deploy（或 bh start，缺少产物会自动构建）"
}

uninstall_all() {
    local purge=0
    [ "${1:-}" = "--purge" ] && purge=1
    local svc
    for svc in $SERVICES; do
        unload_service "$svc"
        rm -f "$(plist_for "$svc")" 2>/dev/null || true
    done
    rm -f "${HOME}/.local/bin/bh" 2>/dev/null || true
    rm -rf "${HOME}/Applications/百花.app" 2>/dev/null || true
    info "已移除 launchd 单元、CLI 定位器与桌面入口"
    if [ "$purge" = 1 ]; then
        [ -n "$DATA_HOME" ] && [ "$DATA_HOME" != "/" ] && [ "$DATA_HOME" != "$HOME" ] || die "拒绝删除可疑路径: $DATA_HOME"
        read -r -p "确认删除全部数据 $DATA_HOME ？输入 yes 继续: " answer
        if [ "$answer" = "yes" ]; then
            rm -rf -- "$DATA_HOME"
            info "已删除 $DATA_HOME"
        else
            info "已取消删除"
        fi
    else
        info "数据保留在 ${DATA_HOME}（需要时加 --purge）"
    fi
}

# ---------- 构建 ----------

publish_service() {
    local svc="$1" project out_dir marker
    case "$svc" in
        server) project="$SERVER_PROJECT"; out_dir="$STAGE_DIR/server" ;;
        webui)  project="$WEBUI_PROJECT";  out_dir="$STAGE_DIR/webui" ;;
    esac

    # 每次都从干净的暂存目录开始，避免上一次失败的残留文件混进新产物
    rm -rf "$out_dir"
    mkdir -p "$out_dir" || die "无法创建 $out_dir"
    # 两个服务项目里 Release 的 RuntimeIdentifier 写死为 linux-x64（为 Linux 部署包服务），
    # macOS 上必须显式覆盖成 osx-*，否则会产出 linux 可执行文件。
    local rid="osx-arm64"
    [ "$(uname -m)" = "x86_64" ] && rid="osx-x64"
    local args=(-c Release -o "$out_dir" --nologo -r "$rid")
    if [ "${BAIHUA_PUBLISH_SELF_CONTAINED:-0}" = "1" ]; then
        args+=(--self-contained true)
    else
        args+=(--self-contained false)
    fi

    tag build
    info "发布 $svc → $out_dir"
    if ! dotnet publish "$project" "${args[@]}"; then
        die "$svc 发布失败"
    fi

    marker="$out_dir/.build-commit"
    {
        printf 'commit=%s\n' "$(git_head)"
        printf 'branch=%s\n' "$(git_branch)"
        printf 'builtAt=%s\n' "$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    } > "$marker"
}

# 把暂存产物切进运行位置。调用前服务必须已停（否则可执行文件被占用，mv 会失败）。
# 切换失败时回滚到上一版本，保证磁盘上始终有一套可用产物。
swap_in() {
    local svc="$1" live="$BIN_DIR/$svc" stage="$STAGE_DIR/$svc" old="$BIN_DIR/.old-$svc"

    [ -d "$stage" ] || die "暂存产物缺失：${stage}（发布阶段可能没跑完）"

    rm -rf "$old"
    if [ -d "$live" ]; then
        mv "$live" "$old" || die "无法移走旧产物 ${live}"
    fi
    # 测试钩子：让下一步因「源缺失」失败，从而走进真实的回滚分支。
    # 只用于验证回滚路径（BH_SWAP_FAIL=<svc>），不设时行为完全不变。
    if [ "${BH_SWAP_FAIL:-}" = "$svc" ]; then
        rm -rf "$stage.injected"        # 上一次注入的残留：不清掉 mv 会把它当成目录嵌套进去
        mv "$stage" "$stage.injected"
    fi
    if ! mv "$stage" "$live"; then
        [ -d "$old" ] && mv "$old" "$live"
        die "${svc} 切换产物失败，已回滚到上一版本"
    fi
    rm -rf "$old"
}

build_services() {
    local target="${1:-all}"
    case "$target" in all|server|webui) ;; *) die "未知构建目标: ${target}（可用: all / server / webui）" ;; esac
    require_dotnet

    # 第一步：只往暂存区发布，全程不碰正在运行的服务。
    # 原来是「先停服 → 再 publish」：构建失败就成了「服务停了、新版本也没有」，
    # 而且整个构建期（实测约 17s）用户都打不开百花；现在这段完全不影响线上。
    local svc
    for svc in $SERVICES; do
        [ "$target" = all ] || [ "$target" = "$svc" ] || continue
        publish_service "$svc"
    done

    # 第二步：产物齐了才停服，停的时间只覆盖切换本身。
    local stopped=0
    for svc in $SERVICES; do
        [ "$target" = all ] || [ "$target" = "$svc" ] || continue
        if service_active "$svc"; then
            tag build
            info "停止 ${svc}（切换产物前需释放可执行文件）"
            unload_service "$svc"
            stopped=1
        fi
    done

    for svc in $SERVICES; do
        [ "$target" = all ] || [ "$target" = "$svc" ] || continue
        swap_in "$svc"
    done
    rm -rf "$STAGE_DIR"

    [ "$stopped" = 1 ] && info "服务已停止；发布完成后执行 bh start 恢复"
    tag build
    info "发布完成（commit $(git_head)）"
}

# ---------- 服务控制 ----------

service_action() {
    local action="$1" only="${2:-}"
    validate_service "$only"

    local targets=() svc
    if [ -n "$only" ]; then
        targets=("$only")
    else
        for svc in $SERVICES; do targets+=("$svc"); done
    fi
    if [ "$action" != "stop" ]; then
        ensure_built_services "${only:-all}"
    fi

    tag "$action"
    case "$action" in
        start)
            for svc in "${targets[@]}"; do
                rotate_log "$svc"
                load_service "$svc"
                # 已加载但进程没跑（例如上次异常退出且 KeepAlive 未触发）时手动拉起
                service_active "$svc" || launchctl kickstart "$DOMAIN/$(label_for "$svc")" 2>/dev/null || true
            done
            ;;
        stop)
            for svc in "${targets[@]}"; do unload_service "$svc"; done
            ;;
        restart)
            for svc in "${targets[@]}"; do
                rotate_log "$svc"
                if service_loaded "$svc"; then
                    launchctl kickstart -k "$DOMAIN/$(label_for "$svc")" 2>/dev/null \
                        || { unload_service "$svc"; load_service "$svc"; }
                else
                    load_service "$svc"
                fi
            done
            ;;
    esac

    case "$action" in
        start|restart)
            local secs="${BAIHUA_START_TIMEOUT:-60}" url bad=0
            for svc in "${targets[@]}"; do
                url="$(health_url_for "$svc")"
                # 注意：macOS 自带 bash 3.2 在 UTF-8 locale 下，$var 紧跟中文会吞字节，
                # 变量后接非 ASCII 字符时必须写成 ${var}
                if wait_http "$url" "$secs"; then
                    info "${svc}: ready（${url}）"
                else
                    warn "${svc}: ${secs}s 内未就绪（${url}）；bh logs ${svc} 查看"
                    bad=1
                fi
            done
            info "$action 完成：${targets[*]}"
            return "$bad"
            ;;
    esac
    info "$action 完成：${targets[*]}"
}

launchd_field() {
    local svc="$1" key="$2"
    launchctl print "$DOMAIN/$(label_for "$svc")" 2>/dev/null \
        | awk -v k="$key" '$1 == k { sub(/^[^=]*= */, ""); print; exit }'
}

show_status() {
    local as_json="${1:-}"
    local head branch dirty
    head="$(git_head)"; branch="$(git_branch)"; dirty="$(git_dirty)"

    if [ "$as_json" = "--json" ]; then
        local entries="" first=1 ready_total=0 total=0 svc phase ready replicas restarts pid image up_to_date health since
        for svc in $SERVICES; do
            if plist_installed "$svc"; then replicas=1; else replicas=0; fi
            if ! plist_installed "$svc"; then
                phase="not-installed"
            elif service_active "$svc"; then
                phase="running"
            elif service_loaded "$svc"; then
                phase="loaded"
            else
                phase="stopped"
            fi
            ready=0; service_active "$svc" && ready=1
            pid="$(launchd_field "$svc" pid)"; [ -n "$pid" ] || pid=0
            restarts="$(launchd_field "$svc" runs)"; [ -n "$restarts" ] || restarts=0
            if [ "$pid" != 0 ] && [ -n "$pid" ]; then
                since="$(ps -p "$pid" -o lstart= 2>/dev/null | sed -e 's/^ *//' -e 's/ *$//')"
            else
                since=""
            fi
            case "$svc" in
                server) health=0; check_http "http://127.0.0.1:8788/health" && health=1 ;;
                webui)  health=0; check_http "http://127.0.0.1:5177/" && health=1 ;;
            esac
            image="unknown"; up_to_date=false
            if [ -f "$BIN_DIR/$svc/.build-commit" ]; then
                image="$(sed -n 's/^commit=//p' "$BIN_DIR/$svc/.build-commit" | head -n1)"
                [ -n "$image" ] || image="unknown"
                [ "$image" = "$head" ] && up_to_date=true
            fi
            ready_total=$((ready_total + ready))
            total=$((total + replicas))
            [ "$first" = 0 ] && entries="$entries,"
            first=0
            entries="$entries{\"name\":\"$svc\",\"ready\":$ready,\"replicas\":$replicas,\"image\":\"$image\",\"age\":\"$(json_escape "$since")\",\"restarts\":$restarts,\"phase\":\"$phase\",\"imageCommit\":\"$image\",\"upToDate\":$up_to_date,\"pid\":$pid,\"health\":$health}"
        done
        printf '{"cell":"native","updatedAt":"%s","git":{"head":"%s","branch":"%s","dirty":%s},"services":[%s],"summary":{"ready":%s,"total":%s},"database":{"path":"%s","bytes":%s,"exists":%s},"home":"%s"}\n' \
            "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$head" "$branch" "$dirty" "$entries" \
            "$ready_total" "$total" "$(json_escape "$DB_PATH")" "$(file_bytes "$DB_PATH")" \
            "$([ -f "$DB_PATH" ] && echo true || echo false)" "$(json_escape "$DATA_HOME")"
        return 0
    fi

    for svc in $SERVICES; do
        if ! plist_installed "$svc"; then
            info "$svc: 单元未安装（bh install）"
            continue
        fi
        if service_active "$svc"; then
            phase=running
        elif service_loaded "$svc"; then
            phase=loaded
        else
            phase=stopped
        fi
        pid="$(launchd_field "$svc" pid)"; [ -n "$pid" ] || pid=0
        info "$svc: $phase pid=${pid} plist=$(plist_for "$svc")"
    done
    if check_http "http://127.0.0.1:8788/health"; then
        info "health: server OK (8788)"
    else
        info "health: server 无响应 (8788)"
    fi
    if check_http "http://127.0.0.1:5177/"; then
        info "health: webui OK (5177)"
    else
        info "health: webui 无响应 (5177)"
    fi
    info "database: $DB_PATH ($(human_bytes "$(file_bytes "$DB_PATH")"))"
    info "git: $head ($branch) dirty=$dirty"
}

show_logs() {
    local svc="${1:-server}" count="${2:-50}" follow="${3:-}"
    case "$svc" in server|webui) ;; *) die "未知服务: ${svc}（可用: server / webui）" ;; esac
    [[ "$count" =~ ^[0-9]+$ ]] || die "行数必须是数字: $count"
    local log="$LOGS_DIR/$svc.log"
    [ -f "$log" ] || die "日志不存在: ${log}（先 bh start）"
    if [ "$follow" = "-f" ]; then
        tail -n "$count" -f "$log"
    else
        tail -n "$count" "$log"
    fi
}

# ---------- 体检 ----------

# 体检结果同时给人看、给 DSH 卡片用：--json → {"cell":"native","ok":bool,"checks":[...]}
DOC_JSON=0
DOC_FAILED=0
DOC_CHECKS=""
doc_add() {
    local status="$1" name="$2" detail="$3"
    [ "$status" = fail ] && DOC_FAILED=1
    [ -z "$DOC_CHECKS" ] || DOC_CHECKS="$DOC_CHECKS,"
    DOC_CHECKS="$DOC_CHECKS{\"name\":\"$(json_escape "$name")\",\"status\":\"$status\",\"detail\":\"$(json_escape "$detail")\"}"
    [ "$DOC_JSON" = 1 ] || printf '[%s] %-4s %s %s\n' "${TAG:-doctor}" "$status" "$name" "$detail"
}

doctor() {
    DOC_JSON=0
    [ "${1:-}" = "--json" ] && DOC_JSON=1
    DOC_FAILED=0
    DOC_CHECKS=""
    tag doctor

    doc_add ok "launchd" "可用（${DOMAIN}）"

    if resolve_dotnet 2>/dev/null; then
        doc_add ok "dotnet SDK" "${DOTNET_VERSION_RESOLVED}（${DOTNET_ROOT_RESOLVED}）"
        # PATH 上是另一套安装时要说清楚，否则手动 dotnet build 会莫名报 NETSDK1045
        if [ -n "$DOTNET_ON_PATH_BEFORE" ] && [ "$DOTNET_ON_PATH_BEFORE" != "$DOTNET_ROOT_RESOLVED/dotnet" ]; then
            doc_add info "dotnet PATH" "PATH 上是 $("$DOTNET_ON_PATH_BEFORE" --version 2>/dev/null)（${DOTNET_ON_PATH_BEFORE}），bh 用上面的安装"
        fi
    elif [ -n "${DOTNET_ROOT_RESOLVED:-}" ]; then
        doc_add warn "dotnet SDK" "最高 ${DOTNET_VERSION_RESOLVED:-未知}（${DOTNET_ROOT_RESOLVED}）；构建需要 SDK ${DOTNET_MIN_MAJOR}+（仓库 TFM net${DOTNET_MIN_MAJOR}.0）"
    else
        doc_add warn "dotnet" "未安装（仅运行已发布产物时可忽略）"
    fi
    if [ -n "${DOTNET_ROOT_RESOLVED:-}" ]; then
        if "$DOTNET_ROOT_RESOLVED/dotnet" --list-runtimes 2>/dev/null | grep -q "Microsoft.NETCore.App ${DOTNET_MIN_MAJOR}\."; then
            doc_add ok ".NET 运行时" "${DOTNET_MIN_MAJOR}.x 已安装（${DOTNET_ROOT_RESOLVED}）"
        else
            doc_add warn ".NET 运行时" "未发现 ${DOTNET_MIN_MAJOR}.x（framework-dependent 产物无法启动）"
        fi
    fi

    local svc bin
    for svc in $SERVICES; do
        bin="$(bin_for "$svc")"
        if plist_installed "$svc"; then doc_add ok "$svc 单元" "已安装"; else doc_add warn "$svc 单元" "未安装（bh install）"; fi
        if [ -x "$bin" ]; then doc_add ok "$svc 产物" "已发布（${bin}）"; else doc_add warn "$svc 产物" "未发布（bh build ${svc}）"; fi
    done

    local svc_port svc_name port owner
    for svc_port in "server:8788" "webui:5177"; do
        svc_name="${svc_port%%:*}"
        port="${svc_port##*:}"
        if port_listening "$port"; then
            owner="$(port_owner "$port")"
            doc_add ok "端口 $port" "监听中（${owner:-占用者未知}）"
            # 端口活着不代表自己的服务活着：dotnet run / 外来进程同样会占端口。
            if ! service_active "$svc_name"; then
                doc_add warn "$svc_name 进程" "端口 $port 被 ${owner:-未知进程} 占用，但 launchd 未在运行（可能是 dotnet run 或外来进程）"
            fi
        else
            doc_add info "端口 $port" "未监听"
        fi
    done

    if [ -f "$DB_PATH" ]; then
        doc_add ok "SQLite" "$(human_bytes "$(file_bytes "$DB_PATH")")（${DB_PATH}）"
        if command -v python3 >/dev/null 2>&1; then
            local result
            result="$(python3 - "$DB_PATH" <<'PY' 2>/dev/null
import sqlite3, sys
path = sys.argv[1]
try:
    # 先按只读打开。WAL 库在 -shm 不存在（服务已停）时 mode=ro 会报 SQLITE_CANTOPEN，
    # 这时退回普通连接：本次只执行 pragma/select，不会写数据；而用 immutable=1 会绕过
    # -wal 里未 checkpoint 的内容，integrity_check 结果不可信。
    try:
        con = sqlite3.connect(f"file:{path}?mode=ro", uri=True)
    except sqlite3.OperationalError:
        con = sqlite3.connect(path)
    print("|".join([
        con.execute("pragma integrity_check").fetchone()[0],
        str(len(con.execute("select name from sqlite_master where type='table'").fetchall())),
        "ft5" if any("ENABLE_FTS5" in row[0] for row in con.execute("pragma compile_options")) else "nofts5",
        con.execute("pragma journal_mode").fetchone()[0],
    ]))
except Exception as exc:
    print(f"error|{exc}")
PY
)"
            IFS='|' read -r integrity tables fts journal <<< "$result"
            if [ "${integrity:-}" = "ok" ]; then
                doc_add ok "数据库完整性" "integrity_check=ok，${tables} 张表，journal=${journal}，${fts}"
            else
                doc_add fail "数据库完整性" "${result:-无输出}"
            fi
        else
            doc_add info "数据库完整性" "未安装 python3，跳过"
        fi
    else
        doc_add info "SQLite" "尚未创建（首次 bh start 时自动建库）：$DB_PATH"
    fi

    local avail_kb df_target="$DATA_HOME"
    while [ ! -d "$df_target" ] && [ "$df_target" != "/" ]; do df_target="$(dirname "$df_target")"; done
    avail_kb="$(df -Pk "$df_target" 2>/dev/null | awk 'NR==2 {print $4}')"
    if [ -n "${avail_kb:-}" ]; then
        if [ "$avail_kb" -lt 262144 ] 2>/dev/null; then
            doc_add warn "磁盘空间" "$DATA_HOME 剩余不足 256MB（${avail_kb}KB）"
        else
            doc_add ok "磁盘空间" "剩余 $(human_bytes $((avail_kb * 1024)))（${DATA_HOME}）"
        fi
    fi

    if command -v nginx >/dev/null 2>&1; then
        if port_listening 80; then
            doc_add ok "nginx" ":80 入口监听中（WebUI 5177 / API 8788）"
        else
            doc_add info "nginx" "已安装，:80 未监听（bh proxy install 配置入口）"
        fi
    else
        doc_add info "nginx" "未安装（可选：brew install nginx 后 bh proxy install）"
    fi

    if [ "$DOC_JSON" = 1 ]; then
        local ok=true
        [ "$DOC_FAILED" = 0 ] || ok=false
        printf '{"cell":"native","ok":%s,"checks":[%s]}\n' "$ok" "$DOC_CHECKS"
    else
        if [ "$DOC_FAILED" = 0 ]; then
            info "体检完成：没有致命问题"
        else
            warn "体检完成：存在致命问题（见上）"
        fi
    fi
    return "$DOC_FAILED"
}

# ---------- 数据 ----------

backup_data() {
    local out="${1:-$PWD/backup}"
    tag backup
    if service_active server || service_active webui; then
        die "请先停止服务再冷备份：bh stop（SQLite 在运行中复制可能不一致）"
    fi
    [ -d "$DATA_HOME" ] || die "数据目录不存在: $DATA_HOME"
    mkdir -p "$out" || die "无法创建备份目录 $out"

    local stamp archive
    stamp="$(date +%Y%m%d-%H%M%S)"
    archive="$out/baihua-backup-$stamp.tar.gz"

    if ! tar -czf "$archive" --exclude='./bin' -C "$DATA_HOME" .; then
        die "打包失败：$archive"
    fi
    tar -tzf "$archive" >/dev/null 2>&1 || die "备份包校验失败：$archive"
    ( cd "$out" && shasum -a 256 "$(basename "$archive")" > "$(basename "$archive").sha256" )
    info "备份完成：${archive}（$(human_bytes "$(file_bytes "$archive")")）"
    info "恢复：bh restore ${archive}（缺少产物时 bh start 会自动构建）"
}

restore_data() {
    local archive="${1:-}" assume_yes="${2:-}"
    tag restore
    [ -n "$archive" ] && [ -f "$archive" ] || die "用法: bh restore <archive.tar.gz> [-y]"
    if service_active server || service_active webui; then
        die "请先停止服务再恢复：bh stop"
    fi

    if [ "$assume_yes" != "-y" ]; then
        read -r -p "将用 $archive 覆盖 ${DATA_HOME}（旧目录会改名保留）。输入 yes 继续: " answer
        [ "$answer" = "yes" ] || { info "已取消"; return 0; }
    fi

    local staging old
    staging="$(mktemp -d "$(dirname "$DATA_HOME")/.baihua-restore.XXXXXX")" || die "无法创建临时目录"
    tar -xzf "$archive" -C "$staging" || { rm -rf "$staging"; die "解包失败"; }

    if [ -e "$DATA_HOME" ]; then
        old="$DATA_HOME.pre-restore-$(date +%Y%m%d-%H%M%S)"
        mv "$DATA_HOME" "$old" || { rm -rf "$staging"; die "无法移走旧数据目录"; }
        info "旧数据已保留在 $old"
    fi
    mv "$staging" "$DATA_HOME" || { rm -rf "$staging"; die "恢复失败"; }
    mkdir -p "$DATA_HOME/db" "$DATA_HOME/config" "$DATA_HOME/logs" "$BIN_DIR"
    [ -f "$DB_PATH" ] && chmod 0600 "$DB_PATH" 2>/dev/null || true
    # bin/ 不在备份包里（体积大且可重建）：wrapper 也丢在这里，必须重新生成，
    # 否则 launchd 执行 <bin>/<svc>.launch.sh 会失败（No such file）。
    local svc
    for svc in $SERVICES; do render_runscript "$svc"; done
    info "恢复完成：$DATA_HOME"
    info "缺少产物时 bh start 会自动构建；也可执行 bh build && bh start"
}

migrate_database() {
    local extra=("$@")
    tag db-migrate
    require_dotnet
    if [ -e "$DB_PATH" ]; then
        die "目标已存在，拒绝覆盖：${DB_PATH}（先移走旧库）"
    fi
    if [ -z "${BAIHUA_MIGRATION_POSTGRES_CONNECTION:-}" ] && [ -z "${PG_PASSWORD:-}" ]; then
        cat >&2 <<EOF
[db-migrate] 需要 PostgreSQL 源库连接：
  export BAIHUA_MIGRATION_POSTGRES_CONNECTION='Host=127.0.0.1;Port=5432;Database=baihua;Username=baihua;Password=...'
  或 export PG_PASSWORD=...（配合 PG_HOST/PG_PORT/PG_DATABASE/PG_USER）
EOF
        exit 2
    fi
    mkdir -p "$(dirname "$DB_PATH")"
    dotnet run --project "$ROOT/tools/db-migrate/Baihua.DbMigrator.csproj" -c Release -- \
        --target "$DB_PATH" ${extra[@]+"${extra[@]}"} || die "迁移失败（目标库未写入）"
    chmod 0600 "$DB_PATH" 2>/dev/null || true
    info "迁移完成：$DB_PATH"
    info "下一步：bh build && bh start"
}

# ---------- 入口 / 升级 ----------

configure_proxy() {
    tag proxy
    command -v nginx >/dev/null 2>&1 || die "请先安装 nginx：brew install nginx"
    local template="$ROOT/docker/nginx/default.conf.template"
    local headers="$ROOT/docker/nginx/server-proxy-headers.conf"
    [ -f "$template" ] || die "缺少 nginx 模板: $template"

    # 用 Homebrew 的**全局**前缀：nginx 真正加载的配置在 $(brew --prefix)/etc/nginx
    # （brew --prefix nginx 指到 opt/nginx，那里没有 nginx.conf，写进去永远不会被 include）
    local prefix conf_dir servers_dir
    prefix="$(brew --prefix 2>/dev/null)" || die "无法定位 Homebrew 前缀"
    conf_dir="$prefix/etc/nginx"
    servers_dir="$conf_dir/servers"
    [ -f "$conf_dir/nginx.conf" ] || die "未找到 $conf_dir/nginx.conf（先 brew install nginx）"
    mkdir -p "$servers_dir"

    # macOS 默认没有 envsubst（gettext），用 sed 替换同样的三个变量
    # 服务未启动时的说明页：模板里写死 /etc/nginx/baihua-offline，
    # macOS 没有该目录，改指到 $DATA_HOME/offline（用户可写，无需 sudo）。
    local offline_dir="$DATA_HOME/offline"
    mkdir -p "$offline_dir" || warn "无法创建 $offline_dir"
    local temp
    temp="$(mktemp)"
    sed -e 's|\${BAIHUA_NGINX_PORT}|80|g' \
        -e 's|\${BAIHUA_WEBUI_PREFIX}||g' \
        -e 's|\${BAIHUA_NGINX_CLIENT_MAX_BODY_SIZE}|100M|g' \
        -e "s|/etc/nginx/server-proxy-headers.conf|$conf_dir/server-proxy-headers.conf|g" \
        -e "s|/etc/nginx/baihua-offline|$offline_dir|g" \
        < "$template" > "$temp" || { rm -f "$temp"; die "渲染 nginx 配置失败"; }

    cp "$temp" "$servers_dir/baihua.conf" || die "无法写入 $servers_dir/baihua.conf"
    cp "$headers" "$conf_dir/server-proxy-headers.conf" || true
    cp "$ROOT/docker/nginx/bh-offline.html" "$offline_dir/bh-offline.html" \
        || warn "复制「服务未启动」说明页失败（WebUI 停服时仍会看到裸 502）：$offline_dir"
    rm -f "$temp"

    # Homebrew 默认 nginx.conf 自带一个 listen 8080 的欢迎页 server，会和
    # bh-open-webui（绑 0.0.0.0:8080，供局域网设备访问 AI 对话页）抢端口。
    # 注释掉它让位；幂等（已注释则跳过），改动前留一份备份。
    local nginx_conf="$conf_dir/nginx.conf"
    if grep -qE '^[[:space:]]*listen[[:space:]]+8080[[:space:]]*;' "$nginx_conf" 2>/dev/null; then
        # 用临时文件改写再 cp 回去：macOS/BSD 的 sed -i '' 在部分 shell 下会把脚本误当文件名，
        # 导致「改动没落地却报成功」。改写后立刻校验，失败则回滚，绝不半途留残缺配置。
        local nc_tmp
        nc_tmp="$(mktemp)"
        sed -E 's/^([[:space:]]*)listen[[:space:]]+8080[[:space:]]*;/\1listen       8090;  # 从 8080 让位 bh-open-webui（AI 对话页）/' \
            "$nginx_conf" > "$nc_tmp"
        # 校验：替换确实生效（有 8090、无未注释的 8080），且行数没变（没误伤其它行）
        local before_lines after_lines
        before_lines="$(wc -l < "$nginx_conf" | tr -d ' ')"
        after_lines="$(wc -l < "$nc_tmp" | tr -d ' ')"
        if grep -qE '^[[:space:]]*listen[[:space:]]+8090' "$nc_tmp" \
            && ! grep -qE '^[[:space:]]*listen[[:space:]]+8080[[:space:]]*;' "$nc_tmp" \
            && [ "$before_lines" = "$after_lines" ]; then
            cp "$nginx_conf" "$nginx_conf.bak-baihua" 2>/dev/null || true
            cp "$nc_tmp" "$nginx_conf" || { rm -f "$nc_tmp"; die "写回 nginx.conf 失败，已保留备份 ${nginx_conf}.bak-baihua"; }
            # 写回后用真实的全局配置做语法校验，失败则回滚备份
            if ! nginx -t >/dev/null 2>&1; then
                cp "$nginx_conf.bak-baihua" "$nginx_conf" 2>/dev/null || true
                warn "改写后 nginx 配置校验失败，已回滚；bh-open-webui 可能无法绑定 8080"
            else
                info "已将 nginx.conf 默认站点从 :8080 挪到 :8090（让位 AI 对话页），备份 ${nginx_conf}.bak-baihua"
            fi
        else
            warn "nginx.conf :8080 让位改写未通过校验，已跳过；可手动把默认 server 的 listen 8080 改成 8090"
        fi
        rm -f "$nc_tmp"
    fi

    nginx -t 2>&1 | tail -3
    if ! nginx -t >/dev/null 2>&1; then
        die "nginx 配置校验失败，未重载"
    fi
    # 优先 reload：不断连，也不碰 launchd 状态。
    # brew services restart 在「nginx 由手动启动、launchd 里没有该服务」的机器上会
    # 先把端口让出来、再启动失败（brew services 显示 error），新配置反而进不了内存
    # ——2026-12-16 实测：配置已写盘、nginx -t 通过，但运行中的 master 仍是几天前的，
    # error_page 不生效。reload 前已做过 nginx -t，语法必然可接受。
    if nginx -s reload 2>/dev/null; then
        info "nginx 已重载，新配置生效"
    elif brew services restart nginx >/dev/null 2>&1; then
        info "nginx 已重启，新配置生效"
    else
        warn "nginx 重载失败，请手动执行: sudo nginx -s reload"
    fi
    info "nginx :80 入口已配置（$servers_dir/baihua.conf）"

    # 与 Linux 实现对齐：有 :80 入口后，配对二维码/移动端要指向 http://<局域网IP>（不带端口），
    # 并确保管理 API 放行局域网网段（否则局域网页面收不到 /hubs/* 实时推送）。
    local lan_ip env_file="$CONFIG_DIR/server.env"
    lan_ip="$(primary_ip 2>/dev/null || true)"
    mkdir -p "$CONFIG_DIR"
    touch "$env_file"
    chmod 0600 "$env_file" 2>/dev/null || true

    if ! grep -q '^BAIHUA_ADMIN_ALLOWED_NETS=' "$env_file"; then
        local cidr; cidr="$(lan_cidr 2>/dev/null || true)"
        if [ -n "$cidr" ]; then
            printf '\n# 家庭局域网访问管理 API / WebUI 实时推送（/hubs/*）\nBAIHUA_ADMIN_ALLOWED_NETS=%s\n' "$cidr" >> "$env_file"
            info "已写入 BAIHUA_ADMIN_ALLOWED_NETS=${cidr}（WebUI 实时推送需要）"
        else
            warn "未探测到局域网网段，请手工在 $env_file 设置 BAIHUA_ADMIN_ALLOWED_NETS"
        fi
    fi

    if [ -n "$lan_ip" ]; then
        if grep -q '^Baihua__PublicBaseUrl=' "$env_file"; then
            info "保留已有 Baihua__PublicBaseUrl（$(sed -n 's/^Baihua__PublicBaseUrl=//p' "$env_file" | tail -n1)）"
        else
            printf 'Baihua__PublicBaseUrl=http://%s\n' "$lan_ip" >> "$env_file"
            info "已写入 Baihua__PublicBaseUrl=http://${lan_ip}（配对二维码/移动端入口走 :80）"
        fi
        if service_active server; then
            info "重启 server 使配置生效"
            service_action restart server
            tag proxy
        fi
    else
        warn "未探测到局域网地址，请手工在 $env_file 设置 Baihua__PublicBaseUrl"
    fi
    info "nginx :80 入口已就绪（WebUI 5177 / API 8788）"
}

open_dashboard() {
    tag dashboard
    local token="" attempt url base
    for attempt in 1 2 3 4 5; do
        token="$(curl -fsS -m 5 -X POST "http://127.0.0.1:5177/api/auth/cli-token" 2>/dev/null \
            | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')"
        [ -n "$token" ] && break
        [ "$attempt" = 5 ] || sleep 2
    done

    if port_listening 80; then
        base="http://$(primary_ip 2>/dev/null || echo 127.0.0.1)"
    else
        base="http://127.0.0.1:5177"
    fi
    if [ -n "$token" ]; then
        url="$base/?cli-token=$token"
        info "CLI token 获取成功（5 分钟内可重复打开）"
    else
        url="$base/"
        warn "CLI token 获取失败（WebUI 未就绪？先 bh start / bh logs webui）"
    fi
    info "URL: $url"
    if [ "${BAIHUA_DASHBOARD_PRINT_ONLY:-0}" = "1" ]; then
        printf 'URL=%s\n' "$url"
        return 0
    fi
    open "$url" >/dev/null 2>&1 || true
}

update_all() {
    tag update
    command -v git >/dev/null 2>&1 || die "需要 git"
    if [ -n "$(cd "$ROOT" && git status --porcelain --untracked-files=no 2>/dev/null)" ]; then
        die "工作区有未提交的已跟踪改动，先处理后再 bh update"
    fi
    ( cd "$ROOT" && git pull --ff-only ) || die "git pull 失败（先确认分支与远端）"
    build_services all
    # 更新后 wrapper/plist 可能也变了（例如 webui 等待 server 的启动逻辑），一并重写
    install_services ""
    service_action start
}

# ---------- 入口 ----------

case "${1:-help}" in
    help|-h|--help|"") usage ;;
    install)   install_cli; install_services "${2:-}" ;;
    uninstall) uninstall_all "${2:-}" ;;
    build)     build_services "${2:-all}" ;;
    # install_cli 只刷新 ~/.local/bin/bh 定位器，不碰运行中的服务，提前到构建之前做，
    # 免得它占着停服窗口（实测约 0.4s）。
    deploy)    install_cli; build_services all; install_services ""; service_action start ;;
    start|stop|restart) service_action "$1" "${2:-}" ;;
    status)    show_status "${2:-}" ;;
    logs)      show_logs "${2:-server}" "${3:-50}" "${4:-}" ;;
    doctor)    doctor "${2:-}" ;;
    backup)    backup_data "${2:-}" ;;
    restore)   restore_data "${2:-}" "${3:-}" ;;
    db-migrate) shift; migrate_database "$@" ;;
    proxy)
        [ "${2:-}" = "install" ] || die "用法: bh proxy install"
        configure_proxy
        ;;
    open-webui)   tag open-webui;   ct_invoke open-webui   "${2:-status}" "${3:-}" ;;
    openobserve)  tag openobserve;  ct_invoke openobserve  "${2:-status}" "${3:-}" ;;
    mlx)          tag mlx;          mlx_invoke "${2:-status}" "${3:-}" ;;
    mlx-vlm)      tag mlx-vlm;      mlx_vlm_invoke "${2:-status}" "${3:-}" ;;
    dashboard) open_dashboard ;;
    update)    update_all ;;
    lan|autostart)
        # Windows native 有这两个命令；macOS 用 launchd 与 nginx 表达同一能力。
        # 明确报错而不是走到 "未知命令"，避免被误读成"功能缺失/没做"。
        warn "bh $1 是 Windows 专有命令，macOS 不适用。"
        case "$1" in
            lan)
                warn "  局域网 :80 入口：brew install nginx && bh proxy install（或在路由器做端口映射）"
                ;;
            autostart)
                warn "  登录自启由 LaunchAgent 的 RunAtLoad 提供：bh install 开启，bh uninstall 关闭"
                ;;
        esac
        exit 2
        ;;
    *)
        warn "未知命令: $1"
        usage
        exit 2
        ;;
esac
