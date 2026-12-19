#!/usr/bin/env bash
# bh — 百花 CLI（Linux 原生形态：systemd + SQLite，无容器/无 k8s）
#
# 形态说明（2026-11 起 Linux 只有这一种）：
#   - 服务：systemd 用户实例 baihua-server@<user>.service（8788）/ baihua-webui@<user>.service（5177）
#   - 数据：$BAIHUA_HOME（默认 ~/.baihua）：db/baihua.db、config/*.env、vaults/
#   - 部署：bh deploy = 发布 dotnet 产物到 $BAIHUA_HOME/bin + 安装 systemd 单元 + 启动
#
# 为什么放弃 k8s/PostgreSQL：单节点家庭服务器上 k3s 与 PG 的启动/恢复过程会互相拖累
# （PG 崩溃恢复期间被存活探针反复重启 → 后端永远等不到数据库）。原生 systemd + SQLite
# 没有独立数据库进程、没有容器编排，日志进 journald，备份就是打包一个目录。
#
# 用法: bh <command> [args]     （bh help 看全部命令）
set -uo pipefail

# 用 sudo 调用时 $HOME 会变成 /root，产物/数据会被写到错误位置；需要的 root 操作脚本内部会自己 sudo。
if [ "$(id -u)" -eq 0 ] && [ -n "${SUDO_USER:-}" ]; then
    printf '[bh] 请用普通用户执行（需要 root 的步骤会自动 sudo），例如: sudo -u %s bh %s\n' \
        "$SUDO_USER" "${1:-status}" >&2
    exit 2
fi

ROOT="$(cd "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/../../../.." && pwd)"
UNIT_DIR="$ROOT/tools/bh/linux/native/systemd"
LOCATOR="$ROOT/tools/bh/locator.sh"

DATA_HOME="${BAIHUA_HOME:-$HOME/.baihua}"
DB_PATH="${BAIHUA_DATABASE_PATH:-$DATA_HOME/db/baihua.db}"
BIN_DIR="$DATA_HOME/bin"
STAGE_DIR="$BIN_DIR/.next"
CONFIG_DIR="$DATA_HOME/config"
LOGS_DIR="$DATA_HOME/logs"
SERVER_PROJECT="$ROOT/services/Baihua.Server/Baihua.Server.csproj"
WEBUI_PROJECT="$ROOT/services/Baihua.Web/Baihua.Web.csproj"
SERVICES="server webui"
INSTANCE="$(systemd-escape -- "$(id -un)" 2>/dev/null || id -un)"

# 输出辅助（统一前缀，便于 journald/脚本抓取）
info() { printf '[%s] %s\n' "${TAG:-bh}" "$*" 2>/dev/null; }
warn() { printf '[%s] %s\n' "${TAG:-bh}" "$*" >&2; }
die()  { printf '[%s] %s\n' "${TAG:-bh}" "$*" >&2; exit 1; }
tag()  { TAG="$1"; }

# 可选容器组件（open-webui / openobserve）共享实现：Linux 用 podman rootless。
# 放在输出辅助之后——共享库依赖 info/warn/die 与 DATA_HOME/CONFIG_DIR。
# shellcheck source=../../shared/containers.sh
[ -f "$ROOT/tools/bh/shared/containers.sh" ] && . "$ROOT/tools/bh/shared/containers.sh"

# ---------- .NET SDK 解析 ----------
# 仓库 TFM 统一是 net11.0：构建要 SDK >= 11，运行要 11.x 运行时。
# Linux 上常见的多套安装：/usr/share/dotnet（Microsoft deb/rpm）、/usr/lib/dotnet（发行版包）、
# /opt/dotnet、$HOME/.dotnet（dotnet-install.sh）。PATH 里第一个不一定带 SDK 11，
# 只信 `command -v dotnet` 会让 publish 阶段翻成一串 NETSDK1045。
# 这里按"哪个安装里真有 SDK >= 11"挑根目录（与 mac/native 同一套逻辑）。
DOTNET_MIN_MAJOR="${BAIHUA_DOTNET_MIN_MAJOR:-11}"
DOTNET_ROOT_RESOLVED=""
DOTNET_VERSION_RESOLVED=""
# 解析前的 PATH 上的 dotnet（用于提示"你 shell 里那个不是 bh 用的这个"）
DOTNET_ON_PATH_BEFORE="$(command -v dotnet 2>/dev/null || true)"

# 软链换成真实路径（与 mac/native 同一套实现，不依赖 realpath）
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
             /usr/share/dotnet /usr/lib/dotnet /usr/local/share/dotnet /opt/dotnet "$HOME/.dotnet"; do
        [ -n "$c" ] || continue
        if [ -d "$c" ] && [ -x "$c/dotnet" ]; then
            ( cd "$c" 2>/dev/null && pwd -P )
        elif [ -x "$c" ] && [ ! -d "$c" ]; then
            # PATH 上的 dotnet（常是 /usr/bin/dotnet 软链）：取它所在的安装根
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

usage() {
    cat <<'EOF'
bh — 百花 Linux 原生服务管理（systemd + SQLite）

用法: bh <command> [args]

服务生命周期
  bh install [--no-enable]   安装 CLI 定位器 + systemd 单元 + 桌面入口「百花」（默认 enable，不启动）
  bh build [server|webui|all] 发布 .NET 产物到 $BAIHUA_HOME/bin（会先停对应服务）
  bh deploy                  依次 build → install → start
  bh start|stop|restart [server|webui]   控制服务（省略 = 全部；start/restart 缺产物时自动构建）
  bh status [--json]         服务状态 / HTTP 健康 / 数据库路径（--json 供 DSH 插件消费）
  bh logs <server|webui> [n] [-f]   journald 日志（-f 跟随）
  bh doctor                  体检：systemd/dotnet/单元/端口/磁盘/数据库/FTS5/nginx

数据
  bh backup [目录]           冷备份 $BAIHUA_HOME（要求服务已停止；默认 ./backup/）
  bh restore <archive> [-y]  从备份恢复（旧目录改名保留；需确认）
  bh db-migrate [--rewrite-prefix OLD=NEW]  把 PostgreSQL 的 baihua 库迁移到 SQLite（目标不能已存在）
                             旧容器路径可重写，如 --rewrite-prefix /app/data/vaults=$DATA_HOME/vaults

入口 / 升级
  bh proxy install           配置系统 nginx（:80 反代 WebUI 5177 + API 8788）
  bh dashboard               取 CLI token 并输出/打开 WebUI 地址
  bh update                   git pull --ff-only + build + restart
  bh uninstall [--purge]     停服务、删单元与定位器（--purge 同时删数据，慎用）

可选容器组件（Linux 用 podman rootless，未装仅降级）
  bh open-webui [install|start|stop|restart|status|logs [n]]
                             AI 对话页（容器 bh-open-webui，:8080）
  bh openobserve [install|start|stop|restart|status|logs [n]]
                             指标/日志后端（容器 bh-openobserve，:5082）
  bh ovms [status|start|stop|restart|logs [n]]
                             本地推理 OVMS（容器 bh-openvino，:8000；需先按 docker/docker-compose.yml
                             的 inference profile 创建容器；与 Windows 的 bh ovms 对齐）

环境变量
  BAIHUA_HOME                数据目录（默认 ~/.baihua）
  BAIHUA_DATABASE_PATH       SQLite 文件（默认 $BAIHUA_HOME/db/baihua.db）
  BAIHUA_REPO                仓库根（定位器用；默认自动查找）
  BAIHUA_PUBLISH_SELF_CONTAINED=1  发布自包含产物（目标机无需装 .NET 运行时，体积更大）
EOF
}

# ---------- 基础设施 ----------

systemd_available() {
    [ -d /run/systemd/system ] && command -v systemctl >/dev/null 2>&1
}

require_systemd() {
    systemd_available || die "未检测到运行中的 systemd，无法管理服务（容器内请改用 dotnet 直接运行）。"
}

as_root() {
    if [ "$(id -u)" -eq 0 ]; then
        "$@"
    else
        command -v sudo >/dev/null 2>&1 || die "需要 root 权限，但本机没有 sudo。请用 root 重新执行。"
        sudo "$@"
    fi
}

unit_for() {
    case "$1" in
        server) printf 'baihua-server@%s.service\n' "$INSTANCE" ;;
        webui)  printf 'baihua-webui@%s.service\n' "$INSTANCE" ;;
        *) return 2 ;;
    esac
}

validate_service() {
    case "$1" in
        server|webui) ;;
        "") ;;
        *) die "未知服务: $1（可用: server / webui）" ;;
    esac
}

unit_installed() {
    # 模板单元（baihua-server@.service）才是安装产物；baihua-server@<user>.service 是运行时实例，不对应文件
    case "$1" in
        server) [ -f /etc/systemd/system/baihua-server@.service ] ;;
        webui)  [ -f /etc/systemd/system/baihua-webui@.service ] ;;
        *) return 1 ;;
    esac
}

service_active() {
    local unit; unit="$(unit_for "$1")" || return 1
    systemctl is-active --quiet "$unit" 2>/dev/null
}

ensure_built_services() {
    local target="${1:-all}" svc bin missing=""
    for svc in $SERVICES; do
        [ "$target" = all ] || [ "$target" = "$svc" ] || continue
        case "$svc" in
            server) bin="$BIN_DIR/server/bh-server" ;;
            webui)  bin="$BIN_DIR/webui/bh-webui" ;;
        esac
        [ -x "$bin" ] || missing="$missing $svc"
    done
    [ -n "$missing" ] || return 0
    tag build
    info "缺少发布产物（${missing# }），先自动构建"
    for svc in $missing; do
        build_services "$svc"
    done
}

git_head() { cd "$ROOT" && git rev-parse --short HEAD 2>/dev/null || echo unknown; }
git_branch() { cd "$ROOT" && git rev-parse --abbrev-ref HEAD 2>/dev/null || echo unknown; }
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
    ss -ltn "sport = :$1" 2>/dev/null | grep -q LISTEN
}

# 打印监听该端口的进程：形如 bh-server(1234)；拿不到进程信息时输出空串。
# 用途：doctor 里区分「自己的服务在跑」与「外来进程占着端口」——只看端口监听与否，
# 会把 dotnet run / nginx / 别的服务误当成自己的实例（Windows 那边同理，
# 见 tools/bh/win/native/bh.ps1 的 Get-PortOwnerInfo）。查别家进程需要 root，
# 非 root 时 ss 会省掉 users:() 段，这里就返回空串，由调用方提示用 sudo。
port_owner() {
    local port="$1" line
    line="$(ss -ltnp "sport = :$port" 2>/dev/null | sed -n '2p')"
    [ -n "$line" ] || return 0
    printf '%s' "$line" \
        | sed -n 's/.*users:((\"\([^"]*\)\",pid=\([0-9]\{1,\}\).*/\1(\2)/p'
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

# 家庭局域网网段（排除 docker / k3s 网桥），用于放行 WebUI 的 /hubs/* 与管理 API
lan_cidr() {
    local ip_prefix
    ip_prefix="$(ip -4 -o addr show scope global 2>/dev/null \
        | awk '$2 !~ /^(docker|br-|cni|flannel|veth|virbr)/ {print $4; exit}')"
    [ -n "$ip_prefix" ] || return 1
    if command -v python3 >/dev/null 2>&1; then
        python3 - "$ip_prefix" <<'PYCODE'
import ipaddress, sys
print(ipaddress.ip_interface(sys.argv[1]).network)
PYCODE
    else
        # 回退：家庭局域网绝大多数是 /24
        local ip="${ip_prefix%/*}"
        printf '%s.0/24\n' "${ip%.*}"
    fi
}

db_size() {
    [ -f "$DB_PATH" ] || { printf '0\n'; return; }
    stat -c '%s' "$DB_PATH" 2>/dev/null || printf '0\n'
}

# ---------- 安装 ----------

# 单元模板里的 %h/.baihua 是默认数据目录；安装时替换为实际 BAIHUA_HOME
render_unit() {
    local src="$1" dst="$2"
    sed "s#%h/\.baihua#${DATA_HOME}#g" "$src" > "$dst" || die "渲染 systemd 单元失败: $src"
}

ensure_linux_profile_path() {
    local bin_dir="$1" profile="$2" label="$3"
    [ -e "$profile" ] || : > "$profile" 2>/dev/null || true
    if grep -q '\.local/bin' "$profile" 2>/dev/null; then
        info "${bin_dir} 已在 ${label}，无需重复写入"
    else
        printf '\nexport PATH="%s:$PATH"\n' "$bin_dir" >> "$profile"
        info "已把 ${bin_dir} 追加到 ${label}（重新登录或 source ${label} 后生效）"
    fi
}

install_cli() {
    local bin_dir="${HOME}/.local/bin"
    mkdir -p "$bin_dir" || die "无法创建 $bin_dir"
    install -m 0755 "$LOCATOR" "$bin_dir/bh" || die "安装定位器失败"
    info "已安装 ${bin_dir}/bh（自包含定位器，仓库改名/移动后无需重装）"

    # 把定位器同时装到全局 PATH 目录，任意终端无需 source 配置即可直接执行 bh
    if [ "$(id -u)" -eq 0 ] || command -v sudo >/dev/null 2>&1; then
        if ! cmp -s "$LOCATOR" /usr/local/bin/bh 2>/dev/null; then
            if as_root install -D -m 0755 "$LOCATOR" /usr/local/bin/bh 2>/dev/null; then
                info "已安装 /usr/local/bin/bh（任意终端可直接运行 bh）"
            else
                warn "无法写入 /usr/local/bin/bh（不影响 ${bin_dir}/bh）"
            fi
        else
            info "/usr/local/bin/bh 已是最新"
        fi
    fi

    ensure_linux_profile_path "$bin_dir" "${HOME}/.bashrc" "~/.bashrc"
    ensure_linux_profile_path "$bin_dir" "${HOME}/.profile" "~/.profile"
    if [ -f "${HOME}/.zshrc" ]; then
        ensure_linux_profile_path "$bin_dir" "${HOME}/.zshrc" "~/.zshrc"
    fi
}

install_desktop_entry() {
    local wrapper="${HOME}/.local/bin/baihua-dashboard"
    local log_file="${LOGS_DIR}/launcher.log"
    mkdir -p "${HOME}/.local/bin" "${HOME}/.local/share/applications" || { warn "无法创建桌面入口目录，跳过"; return 0; }

    cat > "$wrapper" <<LAUNCHER
#!/usr/bin/env bash
set -u
export PATH="/usr/local/bin:${HOME}/.local/bin:\${PATH}"
BH="\${HOME}/.local/bin/bh"
if [ ! -x "\${BH}" ]; then
    BH="/usr/local/bin/bh"
fi
LOG="${log_file}"
mkdir -p "\$(dirname "\${LOG}")" 2>/dev/null || true
notify() {
    if command -v notify-send >/dev/null 2>&1; then
        notify-send "百花" "\$1" >/dev/null 2>&1 || true
    fi
    printf '[baihua] %s\n' "\$1" >&2
}
if [ ! -x "\${BH}" ]; then
    notify "未找到百花命令行入口，请先在终端运行 bh install。"
    exit 1
fi
if ! curl -fsS -m 2 "http://127.0.0.1:5177/" >/dev/null 2>&1; then
    "\${BH}" start >> "\${LOG}" 2>&1 || true
fi
ready=0
i=0
while [ "\$i" -lt 30 ]; do
    if curl -fsS -m 2 "http://127.0.0.1:5177/" >/dev/null 2>&1; then
        ready=1
        break
    fi
    sleep 1
    i=\$((i + 1))
done
if [ "\$ready" = 1 ] && "\${BH}" dashboard >> "\${LOG}" 2>&1; then
    exit 0
fi
notify "百花暂时无法打开。请查看 \${LOG}，或在终端运行 bh doctor。"
exit 1
LAUNCHER
    chmod 0755 "$wrapper" 2>/dev/null || warn "无法设置启动脚本可执行权限: $wrapper"

    local icon_src="$ROOT/services/Baihua.Web/wwwroot/logo.png"
    local desktop_file="${HOME}/.local/share/applications/baihua.desktop"
    {
        cat <<DESKTOP
[Desktop Entry]
Type=Application
Version=1.0
Name=百花
Comment=打开百花管理面板（自动启动服务）
Exec=${wrapper}
Terminal=false
Categories=Office;Finance;
StartupNotify=true
DESKTOP
        [ -f "$icon_src" ] && printf 'Icon=%s\n' "$icon_src"
    } > "$desktop_file"
    chmod 0644 "$desktop_file" 2>/dev/null || true
    info "已创建应用菜单入口：${desktop_file}（应用列表搜索「百花」）"

    if [ -d "${HOME}/Desktop" ]; then
        install -m 0755 "$desktop_file" "${HOME}/Desktop/百花.desktop" 2>/dev/null || true
        if command -v gio >/dev/null 2>&1; then
            gio set "${HOME}/Desktop/百花.desktop" metadata::trusted true >/dev/null 2>&1 || true
        fi
        info "已在桌面创建「百花」图标"
    fi
    if command -v update-desktop-database >/dev/null 2>&1; then
        update-desktop-database "${HOME}/.local/share/applications" >/dev/null 2>&1 || true
    fi
}

install_services() {
    local enable=1
    [ "${1:-}" = "--no-enable" ] && enable=0
    require_systemd

    # 不预建 vaults：知识库目录允许是指向已有目录的符号链接（迁移时把旧知识库挂进来）
    mkdir -p "$DATA_HOME/db" "$DATA_HOME/config" "$DATA_HOME/logs" || die "无法创建 $DATA_HOME 子目录"

    # 单元里写的是 %h/.baihua；安装时替换成实际 BAIHUA_HOME，CLI 与 systemd 才不会各用一套目录
    local tmp_dir; tmp_dir="$(mktemp -d)"
    render_unit "$UNIT_DIR/baihua-server@.service" "$tmp_dir/baihua-server@.service"
    render_unit "$UNIT_DIR/baihua-webui@.service" "$tmp_dir/baihua-webui@.service"
    as_root install -D -m 0644 "$tmp_dir/baihua-server@.service" /etc/systemd/system/baihua-server@.service
    as_root install -D -m 0644 "$tmp_dir/baihua-webui@.service" /etc/systemd/system/baihua-webui@.service
    rm -rf "$tmp_dir"
    as_root systemctl daemon-reload

    # 定位器（~/.local/bin/bh）在不读 shell profile 的环境（GUI/DSH）里靠这个文件找仓库根；
    # 仓库移动后重跑 bh install 即可刷新。与 macOS 实现保持同一约定。
    printf '%s\n' "$ROOT" > "$CONFIG_DIR/repo" 2>/dev/null || warn "无法写入 $CONFIG_DIR/repo"
    [ -f "$CONFIG_DIR/repo" ] && chmod 0600 "$CONFIG_DIR/repo" 2>/dev/null || true

    if [ "$enable" = 1 ]; then
        as_root systemctl enable "baihua-server@${INSTANCE}.service" "baihua-webui@${INSTANCE}.service" >/dev/null 2>&1 \
            || warn "systemctl enable 失败（服务仍可手动 bh start）"
    fi

    if [ -f "$CONFIG_DIR/server.env" ]; then
        info "已存在 $CONFIG_DIR/server.env（不会被覆盖）"
    else
        local admin_nets; admin_nets="$(lan_cidr 2>/dev/null || true)"
        {
            cat <<'ENVEOF'
# 百花后端（baihua-server@<user>.service）环境变量
# 每行 KEY=VALUE；改完执行 bh restart
# 配对二维码/移动端入口：留空时按本机 IP + 8788 自动探测；走 nginx 时设为 http://<host>
#Baihua__PublicBaseUrl=http://192.168.1.10
ENVEOF
            if [ -n "$admin_nets" ]; then
                printf '\n# 家庭局域网访问管理 API / WebUI 实时推送（/hubs/*）；收紧时改成更小网段或删掉\nBAIHUA_ADMIN_ALLOWED_NETS=%s\n' "$admin_nets"
            else
                printf '\n# 家庭局域网访问管理 API / WebUI 实时推送（/hubs/*）的放行网段\n#BAIHUA_ADMIN_ALLOWED_NETS=192.168.1.0/24\n'
            fi
        } > "$CONFIG_DIR/server.env"
        chmod 0600 "$CONFIG_DIR/server.env"
    fi

    info "systemd 单元已安装（用户实例: $INSTANCE）"
    install_desktop_entry
    info "接下来: bh deploy（或 bh start，缺少产物会自动构建）"
}

uninstall_all() {
    local purge=0
    [ "${1:-}" = "--purge" ] && purge=1
    if systemd_available; then
        as_root systemctl disable --now "baihua-webui@${INSTANCE}.service" "baihua-server@${INSTANCE}.service" >/dev/null 2>&1 || true
        as_root rm -f /etc/systemd/system/baihua-server@.service /etc/systemd/system/baihua-webui@.service
        as_root systemctl daemon-reload || true
    fi
    rm -f "${HOME}/.local/bin/bh" "${HOME}/.local/bin/baihua-dashboard" 2>/dev/null || true
    rm -f "${HOME}/.local/share/applications/baihua.desktop" "${HOME}/Desktop/百花.desktop" 2>/dev/null || true
    if [ "$(id -u)" -eq 0 ]; then
        rm -f /usr/local/bin/bh 2>/dev/null || true
    elif command -v sudo >/dev/null 2>&1; then
        sudo rm -f /usr/local/bin/bh 2>/dev/null || true
    fi
    if command -v update-desktop-database >/dev/null 2>&1; then
        update-desktop-database "${HOME}/.local/share/applications" >/dev/null 2>&1 || true
    fi
    info "已移除 systemd 单元、CLI 定位器与桌面入口"
    if [ "$purge" = 1 ]; then
        [ -n "$DATA_HOME" ] && [ "$DATA_HOME" != "/" ] || die "拒绝删除可疑路径: $DATA_HOME"
        read -r -p "确认删除全部数据 $DATA_HOME ？输入 yes 继续: " answer
        [ "$answer" = "yes" ] && rm -rf -- "$DATA_HOME" && info "已删除 $DATA_HOME" || info "已取消删除"
    else
        info "数据保留在 $DATA_HOME（需要时加 --purge）"
    fi
}

# ---------- 构建 ----------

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

publish_service() {
    local svc="$1" project out_dir marker
    case "$svc" in
        server) project="$SERVER_PROJECT"; out_dir="$STAGE_DIR/server" ;;
        webui)  project="$WEBUI_PROJECT";  out_dir="$STAGE_DIR/webui" ;;
    esac

    # 从干净的暂存目录开始：上一次失败的残留不能混进新产物
    rm -rf "$out_dir"
    mkdir -p "$out_dir" || die "无法创建 $out_dir"
    local args=(-c Release -o "$out_dir" --nologo)
    if [ "${BAIHUA_PUBLISH_SELF_CONTAINED:-0}" = "1" ]; then
        args+=(--self-contained true -r linux-x64)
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

# 把暂存产物切进运行位置。调用前应已停服（运行中的可执行文件虽可被 rename，
# 但停掉能保证新进程立刻用上新产物，且与 mac 侧语义一致）。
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
    case "$target" in all|server|webui) ;; *) die "未知构建目标: $target（可用: all / server / webui）" ;; esac
    require_dotnet

    # 第一步：只往暂存区发布，全程不碰正在运行的服务。
    # 旧实现是「先 systemctl stop → 再 dotnet publish」，理由是「Linux 不允许写入运行中的可执行文件」，
    # 但 ETXTBSY 只阻挡「直接覆盖」运行中的文件；这里最终用的是 rename，运行中的进程继续持有旧 inode。
    # 换成暂存发布后，停服窗口从「整个 publish（实测十几秒）」缩到「切换 + 重启」。
    local svc
    for svc in $SERVICES; do
        [ "$target" = all ] || [ "$target" = "$svc" ] || continue
        publish_service "$svc"
    done

    # 第二步：产物齐了才停服，停的时间只覆盖切换本身
    local stopped=0
    if systemd_available; then
        for svc in $SERVICES; do
            [ "$target" = all ] || [ "$target" = "$svc" ] || continue
            local unit; unit="$(unit_for "$svc")"
            if systemctl is-active --quiet "$unit" 2>/dev/null; then
                tag build
                info "停止 $svc（切换产物前释放运行位置）"
                as_root systemctl stop "$unit" || die "停止 $unit 失败"
                stopped=1
            fi
        done
    fi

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
    require_systemd

    local units=() svc unit
    if [ -n "$only" ]; then
        units+=("$(unit_for "$only")")
    else
        # 先 server 后 webui（webui 的 unit 里也声明了 Requires/After，双保险）
        for svc in $SERVICES; do units+=("$(unit_for "$svc")"); done
    fi
    if [ "$action" != "stop" ]; then
        ensure_built_services "${only:-all}"
    fi

    tag "$action"
    if ! as_root systemctl "$action" "${units[@]}"; then
        if [ "$action" = "stop" ]; then
            # stop 要幂等：单元没装/本来就停着时 systemctl 返回非 0，不该让脚本失败。
            # 但不能只看返回码就往下报「完成」——真失败（卡在 deactivating、权限不足、
            # 依赖单元拉不起来）时单元仍在跑，谎报 done 会让人以为服务已停，
            # 在 bh backup / bh restore 之前尤其危险。所以再核实一次真实状态。
            local u still=""
            for u in "${units[@]}"; do
                systemctl is-active --quiet "$u" 2>/dev/null && still="$still $u"
            done
            if [ -n "$still" ]; then
                die "stop 失败：${still# } 仍在运行（查日志：journalctl -u ${units[0]} -n 100）"
            fi
            info "stop 幂等：单元未安装或已停止（${units[*]}）"
            return 0
        fi
        die "$action 失败：${units[*]}（查日志：bh logs server 100 / journalctl -u ${units[0]} -n 100）"
    fi
    # start/restart 之后要等健康就绪再报完成：systemctl start 只保证单元拉起来了，
    # .NET 启动 + SQLite 初始化还要几秒。过早报「完成」会让人立刻打开页面撞上连接拒绝，
    # 脚本里 `bh start && curl` 也会误判。与 mac/Windows 同款：轮询 health，超时不谎报成功。
    if [ "$action" = "start" ] || [ "$action" = "restart" ]; then
        local secs="${BAIHUA_START_TIMEOUT:-60}" url bad=0
        for svc in $SERVICES; do
            if [ -n "$only" ] && [ "$only" != "$svc" ]; then continue; fi
            url="$(health_url_for "$svc")"
            if wait_http "$url" "$secs"; then
                info "${svc}: ready（${url}）"
            else
                warn "${svc}: ${secs}s 内未就绪（${url}）；bh logs ${svc} 100 查看"
                bad=1
            fi
        done
        info "$action 完成：${units[*]}"
        return "$bad"
    fi

    info "$action 完成：${units[*]}"
}

unit_field() {
    systemctl show -p "$2" --value "$1" 2>/dev/null | head -n1
}

check_http() {
    curl -fsS --max-time 3 "$1" >/dev/null 2>&1
}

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

show_status() {
    local as_json="${1:-}"
    local head branch dirty
    head="$(git_head)"; branch="$(git_branch)"; dirty="$(git_dirty)"

    if [ "$as_json" = "--json" ] && systemd_available; then
        local entries="" first=1 ready_total=0 total=0 svc unit phase ready replicas restarts since pid image up_to_date health
        for svc in $SERVICES; do
            unit="$(unit_for "$svc")"
            if unit_installed "$svc"; then
                replicas=1
            else
                replicas=0
            fi
            phase="$(unit_field "$unit" ActiveState)"
            [ -n "$phase" ] || phase="not-installed"
            ready=0; service_active "$svc" && ready=1
            restarts="$(unit_field "$unit" NRestarts)"; [ -n "$restarts" ] || restarts=0
            pid="$(unit_field "$unit" MainPID)"; [ -n "$pid" ] || pid=0
            since="$(unit_field "$unit" ActiveEnterTimestamp)"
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
            "$ready_total" "$total" "$(json_escape "$DB_PATH")" "$(db_size)" \
            "$([ -f "$DB_PATH" ] && echo true || echo false)" "$(json_escape "$DATA_HOME")"
        return 0
    fi

    if systemd_available; then
        local svc unit phase sub pid restarts since
        for svc in $SERVICES; do
            unit="$(unit_for "$svc")"
            if ! unit_installed "$svc"; then
                info "$svc: 单元未安装（bh install）"
                continue
            fi
            phase="$(unit_field "$unit" ActiveState)"
            sub="$(unit_field "$unit" SubState)"
            pid="$(unit_field "$unit" MainPID)"
            restarts="$(unit_field "$unit" NRestarts)"
            since="$(unit_field "$unit" ActiveEnterTimestamp)"
            info "$svc: ${phase:-unknown}/${sub:-unknown} pid=${pid:-0} restarts=${restarts:-0} since=${since:-'-'}"
        done
    else
        warn "systemd 不可用，无法查询服务状态"
    fi

    check_http "http://127.0.0.1:8788/health" && info "health: server OK (8788)" || info "health: server 无响应 (8788)"
    check_http "http://127.0.0.1:5177/"      && info "health: webui OK (5177)"  || info "health: webui 无响应 (5177)"
    info "database: $DB_PATH ($(human_bytes "$(db_size)"))"
    info "git: $head ($branch) dirty=$dirty"
}

show_logs() {
    local svc="${1:-server}" count="${2:-50}" follow="${3:-}"
    case "$svc" in
        server|webui) ;;
        *) die "未知服务: $svc（可用: server / webui）" ;;
    esac
    [[ "$count" =~ ^[0-9]+$ ]] || die "行数必须是数字: $count"
    require_systemd
    local unit; unit="$(unit_for "$svc")"
    if [ "$follow" = "-f" ]; then
        journalctl -u "$unit" -n "$count" -f
    else
        journalctl -u "$unit" -n "$count" --no-pager
    fi
}

# ---------- 体检 ----------

doctor() {
    local failed=0
    tag doctor

    if systemd_available; then
        info "ok   systemd 运行中"
    else
        warn "fail systemd 未运行（容器/WSL 内无法用 systemd 形态）"; failed=1
    fi

    if resolve_dotnet 2>/dev/null; then
        info "ok   dotnet SDK ${DOTNET_VERSION_RESOLVED}（${DOTNET_ROOT_RESOLVED}）"
        # PATH 上是另一套安装时要说清楚，否则手动 dotnet build 会莫名报 NETSDK1045
        if [ -n "$DOTNET_ON_PATH_BEFORE" ] && [ "$DOTNET_ON_PATH_BEFORE" != "$DOTNET_ROOT_RESOLVED/dotnet" ]; then
            info "info PATH 上是 $("$DOTNET_ON_PATH_BEFORE" --version 2>/dev/null)（${DOTNET_ON_PATH_BEFORE}），bh 用上面的安装"
        fi
    elif [ -n "${DOTNET_ROOT_RESOLVED:-}" ]; then
        warn "warn dotnet 最高只有 SDK ${DOTNET_VERSION_RESOLVED:-未知}（${DOTNET_ROOT_RESOLVED}）；构建需要 SDK ${DOTNET_MIN_MAJOR}+（仓库 TFM net${DOTNET_MIN_MAJOR}.0）"
    else
        warn "warn 未安装 dotnet（仅运行已发布产物时可忽略）"
    fi
    if [ -n "${DOTNET_ROOT_RESOLVED:-}" ]; then
        if "$DOTNET_ROOT_RESOLVED/dotnet" --list-runtimes 2>/dev/null | grep -q "Microsoft.NETCore.App ${DOTNET_MIN_MAJOR}\."; then
            info "ok   .NET ${DOTNET_MIN_MAJOR} 运行时已安装（${DOTNET_ROOT_RESOLVED}）"
        else
            warn "warn 未发现 .NET ${DOTNET_MIN_MAJOR} 运行时（framework-dependent 产物无法启动）"
        fi
    fi

    local svc unit bin
    for svc in $SERVICES; do
        unit="$(unit_for "$svc")"
        case "$svc" in
            server) bin="$BIN_DIR/server/bh-server" ;;
            webui)  bin="$BIN_DIR/webui/bh-webui" ;;
        esac
        if unit_installed "$svc"; then info "ok   $svc 单元已安装"; else warn "warn $svc 单元未安装（bh install）"; fi
        if [ -x "$bin" ]; then info "ok   $svc 已发布（$bin）"; else warn "warn $svc 未发布（bh build $svc）"; fi
    done

    local svc_port svc_name port owner
    for svc_port in "server:8788" "webui:5177"; do
        svc_name="${svc_port%%:*}"
        port="${svc_port##*:}"
        if port_listening "$port"; then
            owner="$(port_owner "$port")"
            info "ok   端口 $port 监听中（${owner:-占用者未知}）"
            # 端口活着不代表自己的服务活着：dotnet run / 外来进程同样会占端口，
            # 只报「监听中」会让人误以为服务正常。
            if ! service_active "$svc_name"; then
                warn "warn 端口 $port 有进程监听，但 $svc_name 单元未运行（${owner:-可能是 dotnet run 或外来进程}；用 sudo ss -ltnp 'sport = :$port' 确认）"
            fi
        else
            info "info 端口 $port 未监听"
        fi
    done

    if [ -f "$DB_PATH" ]; then
        local size; size="$(db_size)"
        info "ok   SQLite 数据库 $(human_bytes "$size")（$DB_PATH）"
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
                info "ok   integrity_check=ok，$tables 张表，journal=$journal，$fts"
            else
                warn "fail 数据库检查失败：${result:-无输出}"; failed=1
            fi
            [ "${fts:-}" = "ft5" ] || [ -z "${fts:-}" ] || warn "warn 当前 python sqlite 未启用 FTS5（仅影响体检，服务端用自带 e_sqlite3）"
        else
            info "info 未安装 python3，跳过完整性检查"
        fi
    else
        info "info 数据库尚未创建（首次 bh start 时自动建库）：$DB_PATH"
    fi

    local avail_kb df_target="$DATA_HOME"
    # 数据目录可能尚未创建：沿父目录向上找到第一个存在的路径再查磁盘
    while [ ! -d "$df_target" ] && [ "$df_target" != "/" ]; do df_target="$(dirname "$df_target")"; done
    avail_kb="$(df -Pk "$df_target" 2>/dev/null | awk 'NR==2 {print $4}')"
    if [ -n "${avail_kb:-}" ]; then
        if [ "$avail_kb" -lt 262144 ] 2>/dev/null; then
            warn "warn $DATA_HOME 剩余空间不足 256MB（${avail_kb}KB）"
        else
            info "ok   磁盘剩余 $(human_bytes $((avail_kb * 1024)))（$DATA_HOME）"
        fi
    fi

    if command -v nginx >/dev/null 2>&1; then
        if [ -f /etc/nginx/sites-enabled/baihua ]; then
            info "ok   nginx :80 入口已配置（/etc/nginx/sites-enabled/baihua）"
        else
            info "info 已安装 nginx 但未配置百花入口（bh proxy install）"
        fi
    else
        info "info 未安装 nginx（可选：局域网 :80 统一入口）"
    fi

    [ "$failed" = 0 ] && info "体检完成：没有致命问题" || warn "体检完成：存在致命问题（见上）"
    return "$failed"
}

# ---------- 数据 ----------

backup_data() {
    local out="${1:-$PWD/backup}"
    tag backup
    if systemd_available && { service_active server || service_active webui; }; then
        die "请先停止服务再冷备份：bh stop（SQLite 在运行中复制可能不一致）"
    fi
    [ -d "$DATA_HOME" ] || die "数据目录不存在: $DATA_HOME"
    mkdir -p "$out" || die "无法创建备份目录 $out"

    local stamp archive
    stamp="$(date +%Y%m%d-%H%M%S)"
    archive="$out/baihua-backup-$stamp.tar.gz"

    # 排除可重建的发布产物（bin）；db/config/vaults/logs 全部保留
    if ! tar -czf "$archive" --warning=no-file-changed \
        --exclude='./bin' -C "$DATA_HOME" .; then
        die "打包失败：$archive"
    fi
    tar -tzf "$archive" >/dev/null 2>&1 || die "备份包校验失败：$archive"
    if command -v sha256sum >/dev/null 2>&1; then
        (cd "$out" && sha256sum "$(basename "$archive")" > "$(basename "$archive").sha256")
    fi
    info "备份完成：$archive（$(human_bytes "$(stat -c '%s' "$archive")")）"
    info "恢复：bh restore $archive（缺少产物时 bh start 会自动构建）"
}

restore_data() {
    local archive="${1:-}" assume_yes="${2:-}"
    tag restore
    [ -n "$archive" ] && [ -f "$archive" ] || die "用法: bh restore <archive.tar.gz> [-y]"
    if systemd_available && { service_active server || service_active webui; }; then
        die "请先停止服务再恢复：bh stop"
    fi

    if [ "$assume_yes" != "-y" ]; then
        read -r -p "将用 $archive 覆盖 $DATA_HOME（旧目录会改名保留）。输入 yes 继续: " answer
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
    mkdir -p "$DATA_HOME/db" "$DATA_HOME/config" "$DATA_HOME/logs"
    [ -f "$DB_PATH" ] && chmod 0600 "$DB_PATH" 2>/dev/null || true
    info "恢复完成：$DATA_HOME"
    info "缺少产物时 bh start 会自动构建；也可执行 bh build && bh start"
}

migrate_database() {
    local extra=("$@")
    tag db-migrate
    require_dotnet
    if [ -e "$DB_PATH" ]; then
        die "目标已存在，拒绝覆盖：$DB_PATH（先移走旧库）"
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
    command -v nginx >/dev/null 2>&1 || die "请先安装 nginx（Debian/Ubuntu: sudo apt install nginx）"
    command -v envsubst >/dev/null 2>&1 || die "需要 envsubst（Debian/Ubuntu: sudo apt install gettext-base）"
    local template="$ROOT/docker/nginx/default.conf.template"
    local headers="$ROOT/docker/nginx/server-proxy-headers.conf"
    [ -f "$template" ] || die "缺少 nginx 模板: $template"

    local temp
    temp="$(mktemp)"
    BAIHUA_NGINX_PORT=80 BAIHUA_WEBUI_PREFIX= BAIHUA_NGINX_CLIENT_MAX_BODY_SIZE=100M \
        envsubst '${BAIHUA_NGINX_PORT} ${BAIHUA_WEBUI_PREFIX} ${BAIHUA_NGINX_CLIENT_MAX_BODY_SIZE}' \
        < "$template" > "$temp" || { rm -f "$temp"; die "渲染 nginx 配置失败"; }

    local target_dir="/etc/nginx/sites-available"
    [ -d "$target_dir" ] || target_dir="/etc/nginx/conf.d"
    as_root install -D -m 0644 "$temp" "$target_dir/baihua.conf"
    as_root install -D -m 0644 "$headers" /etc/nginx/server-proxy-headers.conf
    # 服务未启动时的说明页（模板里 error_page 指向 /etc/nginx/baihua-offline/bh-offline.html）
    if [ -f "$ROOT/docker/nginx/bh-offline.html" ]; then
        as_root install -D -m 0644 "$ROOT/docker/nginx/bh-offline.html" /etc/nginx/baihua-offline/bh-offline.html \
            || warn "安装「服务未启动」说明页失败（WebUI 停服时仍会看到裸 502）"
    else
        warn "缺少 docker/nginx/bh-offline.html，跳过安装停服说明页"
    fi
    if [ -d /etc/nginx/sites-enabled ]; then
        # 老版本装的是 sites-enabled/baihua（无 .conf），留着会和 baihua.conf 争 :80
        as_root rm -f /etc/nginx/sites-enabled/baihua
        as_root ln -sfn "$target_dir/baihua.conf" /etc/nginx/sites-enabled/baihua.conf
        # 关掉 Debian/Ubuntu 默认站点，避免 :80 抢占
        [ -e /etc/nginx/sites-enabled/default ] && as_root rm -f /etc/nginx/sites-enabled/default || true
    fi
    rm -f "$temp"
    as_root nginx -t || die "nginx 配置校验失败，未重启"
    # 首次安装时 nginx 可能因发行版默认站点的 IPv6 listen 起不来；这里统一 enable + 重启
    as_root systemctl enable nginx >/dev/null 2>&1 || true
    as_root systemctl restart nginx || die "nginx 启动失败（journalctl -u nginx -n 50）"

    local lan_ip env_file="$CONFIG_DIR/server.env"
    lan_ip="$(ip -4 route get 1.1.1.1 2>/dev/null | sed -n 's/.* src \([^ ]*\).*/\1/p' | head -n1)"
    mkdir -p "$CONFIG_DIR"
    touch "$env_file"
    chmod 0600 "$env_file" 2>/dev/null || true

    # WebUI 浏览器的 /hubs/*（设备待授权、任务进度等实时推送）走管理 API 的访问控制：
    # 只放行 loopback 时，局域网页面能打开但收不到推送（表现为"扫码后待授权一直是空的"）。
    if ! grep -q '^BAIHUA_ADMIN_ALLOWED_NETS=' "$env_file"; then
        local cidr; cidr="$(lan_cidr 2>/dev/null || true)"
        if [ -n "$cidr" ]; then
            printf '\n# 家庭局域网访问管理 API / WebUI 实时推送（/hubs/*）\nBAIHUA_ADMIN_ALLOWED_NETS=%s\n' "$cidr" >> "$env_file"
            info "已写入 BAIHUA_ADMIN_ALLOWED_NETS=$cidr（WebUI 实时推送需要）"
        else
            warn "未探测到局域网网段，请手工在 $env_file 设置 BAIHUA_ADMIN_ALLOWED_NETS"
        fi
    fi
    if [ -n "$lan_ip" ]; then
        if grep -q '^Baihua__PublicBaseUrl=' "$env_file"; then
            info "保留已有 Baihua__PublicBaseUrl（$(grep '^Baihua__PublicBaseUrl=' "$env_file" | tail -n1)）"
        else
            printf 'Baihua__PublicBaseUrl=http://%s\n' "$lan_ip" >> "$env_file"
            info "已写入 Baihua__PublicBaseUrl=http://$lan_ip（配对二维码/移动端入口走 :80）"
        fi
        service_active server && as_root systemctl restart "baihua-server@${INSTANCE}.service" >/dev/null 2>&1 || true
    else
        warn "未探测到局域网地址，请手工在 $env_file 设置 Baihua__PublicBaseUrl"
    fi
    info "nginx :80 入口已就绪（WebUI 5177 / API 8788）"
}

open_dashboard() {
    tag dashboard
    # CLI token 由 WebUI 签发（/api/auth/cli-token 在 5177），不是后端 8788
    local token="" attempt url base
    for attempt in 1 2 3 4 5; do
        token="$(curl -fsS -m 5 -X POST "http://127.0.0.1:5177/api/auth/cli-token" 2>/dev/null \
            | sed -n 's/.*"token":"\([^"]*\)".*/\1/p')"
        [ -n "$token" ] && break
        [ "$attempt" = 5 ] || sleep 2
    done

    # 装了 nginx（:80）就走统一入口；否则直连 5177
    if port_listening 80; then
        base="http://$(ip -4 route get 1.1.1.1 2>/dev/null | sed -n 's/.* src \([^ ]*\).*/\1/p' | head -n1)"
        [ "$base" = "http://" ] && base="http://127.0.0.1"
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
    if command -v xdg-open >/dev/null 2>&1; then
        xdg-open "$url" >/dev/null 2>&1 & disown 2>/dev/null || true
    fi
}

update_all() {
    tag update
    command -v git >/dev/null 2>&1 || die "需要 git"
    if [ -n "$(cd "$ROOT" && git status --porcelain --untracked-files=no 2>/dev/null)" ]; then
        die "工作区有未提交的已跟踪改动，先处理后再 bh update"
    fi
    (cd "$ROOT" && git pull --ff-only) || die "git pull 失败（先确认分支与远端）"
    build_services all
    service_action start
}

# ---------- 本地推理（OVMS 容器，:8000）----------
# Linux 原生部署不创建 OVMS 容器：全容器化部署按 docker/docker-compose.yml 的
# --profile inference 生成 bh-openvino 后，这里负责按需启停它（与 Windows bh ovms 对齐）。
OVMS_CONTAINER="bh-openvino"
OVMS_PORT=8000

ovms_show_status() {
    tag ovms
    local state
    state="$(ct_state "$OVMS_CONTAINER" 2>/dev/null || true)"
    if port_listening "$OVMS_PORT"; then
        local models
        # 按 "id": "..." 直接提取模型名：OVMS /v1/models 是单行 JSON，
        # 不能先 tr ',' 再按行 cut（单行下切出来的是字面量 id）。
        models="$(curl -fsS -m 3 "http://127.0.0.1:${OVMS_PORT}/v1/models" 2>/dev/null \
            | grep -oE '"id"[[:space:]]*:[[:space:]]*"[^"]*"' \
            | sed -E 's/^.*:[[:space:]]*"([^"]*)"$/\1/' \
            | tr '\n' ' ' 2>/dev/null || true)"
        models="${models% }"
        info "状态: RUNNING  http://127.0.0.1:${OVMS_PORT}（容器 ${OVMS_CONTAINER}: ${state:-external}）${models:+  模型: $models}"
    elif [ -n "$state" ]; then
        info "状态: STOPPED（容器 ${OVMS_CONTAINER}: ${state}）；bh ovms start 启动"
    else
        info "状态: STOPPED（未找到容器 ${OVMS_CONTAINER}）；参考 docker/docker-compose.yml 的 inference profile 创建"
    fi
}

ovms_start() {
    tag ovms
    ct_available || { ct_install_hint; return 1; }
    local state
    state="$(ct_state "$OVMS_CONTAINER" 2>/dev/null || true)"
    if [ "$state" = "running" ] && port_listening "$OVMS_PORT"; then
        info "已在运行 http://127.0.0.1:${OVMS_PORT}"
        return 0
    fi
    if [ -z "$state" ]; then
        warn "未找到容器 ${OVMS_CONTAINER}；请先按 docker/docker-compose.yml 的 inference profile 创建 OVMS 容器"
        return 1
    fi
    info "启动容器 ${OVMS_CONTAINER} ..."
    ctr start "$OVMS_CONTAINER" >/dev/null 2>&1 || { warn "启动容器失败"; return 1; }
    if ct_wait_port "$OVMS_PORT" 120; then
        info "就绪 http://127.0.0.1:${OVMS_PORT}"
    else
        warn "120s 内 :${OVMS_PORT} 未就绪（容器日志: bh ovms logs 100）"
        return 1
    fi
}

ovms_stop() {
    tag ovms
    ct_available || { ct_install_hint; return 1; }
    local state
    state="$(ct_state "$OVMS_CONTAINER" 2>/dev/null || true)"
    if [ "$state" != "running" ]; then
        if port_listening "$OVMS_PORT"; then
            warn ":${OVMS_PORT} 被外部进程占用（不是容器 ${OVMS_CONTAINER}），bh 不接管"
        else
            info "未在运行"
        fi
        return 0
    fi
    info "停止容器 ${OVMS_CONTAINER} ..."
    ctr stop "$OVMS_CONTAINER" >/dev/null 2>&1 || { warn "停止容器失败"; return 1; }
    local i=0
    while [ "$i" -lt 30 ]; do
        port_listening "$OVMS_PORT" || break
        i=$((i + 1)); sleep 1
    done
    if port_listening "$OVMS_PORT"; then
        warn ":${OVMS_PORT} 30s 内仍在监听"
        return 1
    fi
    info "已停止（容器与模型文件还在，bh ovms start 可恢复）"
}

ovms_logs() {
    tag ovms
    ct_available || { ct_install_hint; return 1; }
    ctr logs --tail "${1:-50}" "$OVMS_CONTAINER" 2>&1
}

ovms_invoke() {
    local action="${1:-status}"
    case "$action" in
        start)   ovms_start ;;
        stop)    ovms_stop ;;
        restart) ovms_stop; ovms_start ;;
        logs)    ovms_logs "${2:-50}" ;;
        *)       ovms_show_status ;;
    esac
}

# ---------- 入口 ----------

case "${1:-help}" in
    help|-h|--help|"") usage ;;
    install)   install_cli; install_services "${2:-}" ;;
    uninstall) uninstall_all "${2:-}" ;;
    build)     build_services "${2:-all}" ;;
    deploy)    build_services all; install_cli; install_services ""; service_action start ;;
    start|stop|restart) service_action "$1" "${2:-}" ;;
    status)    show_status "${2:-}" ;;
    logs)      show_logs "${2:-server}" "${3:-50}" "${4:-}" ;;
    doctor)    doctor ;;
    backup)    backup_data "${2:-}" ;;
    restore)   restore_data "${2:-}" "${3:-}" ;;
    db-migrate) shift; migrate_database "$@" ;;
    proxy)
        [ "${2:-}" = "install" ] || die "用法: bh proxy install"
        configure_proxy
        ;;
    open-webui)   tag open-webui;   ct_invoke open-webui   "${2:-status}" "${3:-}" ;;
    openobserve)  tag openobserve;  ct_invoke openobserve  "${2:-status}" "${3:-}" ;;
    ovms)         ovms_invoke "${2:-status}" "${3:-}" ;;
    dashboard) open_dashboard ;;
    update)    update_all ;;
    *)
        warn "未知命令: $1"
        usage
        exit 2
        ;;
esac
