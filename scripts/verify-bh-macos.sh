#!/bin/bash
# verify-bh-macos.sh —— bh（macOS 原生形态：launchd + SQLite）冒烟自检
#
# 对标 scripts/verify-bh-native.ps1（Windows）：把 macOS 实现的不变量变成可重复的检查，
# 避免以后又把 Linux/WSL 的写法和 bash 4+ 语法悄悄带进来。
#
# 检查项：
#   1. 结构：mac/native/bh.sh 存在；bh.sh 按 uname -s 分发到 Darwin；残留容器/k8s 依赖？
#   2. 语法：四个脚本都能被 macOS 自带 /bin/bash（3.2）解析
#   3. bash 3.2 陷阱：变量紧跟中文（非 ASCII）却未写 ${var} —— 3.2 在 UTF-8 locale 下会吞字节
#   4. 输出契约：status --json / doctor --json 是合法 JSON，字段与 Linux 实现一致
#   5. 行为：help、lan/autostart 明确报错、k8s 退役指引、未知命令退出码
#   6. 定位器：~/.local/bin/bh 在最小环境（不读 shell profile，模拟 GUI/DSH）下能定位仓库
#
# 用法：
#   ./scripts/verify-bh-macos.sh          # 全部检查
#   ./scripts/verify-bh-macos.sh -q       # 只输出失败与汇总
#
# 注意：本脚本只读（不 start/stop 任何服务），可在任意时刻运行。
set -u

QUIET=0
{ [ "${1:-}" = "-q" ] || [ "${1:-}" = "--quiet" ]; } && QUIET=1

if [ "$(uname -s)" != "Darwin" ]; then
    printf '[verify] 本脚本只用于 macOS（当前 %s）\n' "$(uname -s)" >&2
    exit 2
fi

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
BH="$ROOT/tools/bh/bh.sh"
MAC="$ROOT/tools/bh/mac/native/bh.sh"
DISPATCH="$ROOT/tools/bh/bh.sh"
LOCATOR="$ROOT/tools/bh/locator.sh"
LINUX="$ROOT/tools/bh/linux/native/bh.sh"
DATA_HOME="${BAIHUA_HOME:-$HOME/.baihua}"

PASSED=0
FAILED=0
SKIPPED=0

ok() { PASSED=$((PASSED + 1)); [ "$QUIET" = 1 ] || printf '[PASS] %s\n' "$1"; }
bad() {
    FAILED=$((FAILED + 1))
    printf '[FAIL] %s\n' "$1"
    [ -n "${2:-}" ] && printf '       %s\n' "$2"
    return 0
}
skip() { SKIPPED=$((SKIPPED + 1)); [ "$QUIET" = 1 ] || printf '[SKIP] %s\n' "$1"; }

printf 'bh 冒烟自检（macOS 原生形态：launchd + SQLite）\n\n'

# ---------- 1. 结构 ----------
[ -f "$MAC" ] && ok "mac/native/bh.sh 存在" || bad "mac/native/bh.sh 缺失"
[ -x "$MAC" ] && ok "mac/native/bh.sh 可执行" || bad "mac/native/bh.sh 不可执行（chmod +x）"
if grep -q 'Darwin) exec bash' "$DISPATCH" 2>/dev/null; then
    ok "bh.sh 按 uname -s 分发到 mac/native"
else
    bad "bh.sh 未分发到 mac/native"
fi
if grep -v '^[[:space:]]*#' "$DISPATCH" "$MAC" "$LOCATOR" 2>/dev/null | grep -q 'readlink -f'; then
    bad "仍在使用 readlink -f" "macOS 的 readlink 没有 -f"
else
    ok "未使用 macOS 不支持的 readlink -f"
fi
legacy="$(grep -l -e 'kubectl' -e 'docker run' -e 'wslc' "$MAC" 2>/dev/null)"
[ -n "$legacy" ] && bad "macOS 实现出现容器/k8s 残留" "$legacy" || ok "macOS 实现不依赖容器/k8s"

# ---------- 2. 语法（macOS 自带 bash 3.2） ----------
for f in "$MAC" "$DISPATCH" "$LOCATOR" "$LINUX"; do
    if /bin/bash -n "$f" 2>/dev/null; then
        ok "/bin/bash -n 通过：${f#$ROOT/}"
    else
        bad "/bin/bash -n 失败：${f#$ROOT/}" "$(/bin/bash -n "$f" 2>&1 | head -3)"
    fi
done

# bash 4+ 专有语法（macOS 3.2 不支持）：关联数组与大小写替换
if grep -q -e 'declare -A' -e 'local -A' "$MAC" 2>/dev/null \
    || grep -q -e ',,' -e '\^\^' "$MAC" 2>/dev/null; then
    bad "macOS 实现疑似使用 bash 4+ 专有语法" "关联数组 / 大小写替换在 /bin/bash 3.2 上不可用"
else
    ok "未使用 bash 4+ 专有语法（关联数组、大小写替换）"
fi

# ---------- 3. bash 3.2 多字节陷阱 ----------
# /bin/bash 3.2 在 UTF-8 locale 下会把变量名后面紧跟的中文首字节当成变量名的一部分，
# 既吞字节又可能触发 unbound variable。规则：变量后接非 ASCII 必须写 ${var}。
if command -v python3 >/dev/null 2>&1; then
    scan="$(python3 - "$MAC" <<'PY'
import re, sys
pat = re.compile(r'\$[A-Za-z_][A-Za-z0-9_]*[^\x00-\x7f]')
hits = []
heredoc = None   # 单引号 heredoc（<<'EOF'）里的文本不展开，$var 不会被解析，跳过
for i, line in enumerate(open(sys.argv[1], encoding='utf-8'), 1):
    if heredoc:
        if line.strip() == heredoc:
            heredoc = None
        continue
    m = re.search(r"<<'([A-Za-z_][A-Za-z0-9_]*)'", line)
    if m:
        heredoc = m.group(1)
        continue
    if line.lstrip().startswith('#'):
        continue
    if pat.search(line):
        hits.append('%s:%d: %s' % (sys.argv[1].split('/')[-1], i, line.strip()[:70]))
print('\n'.join(hits))
PY
)"
    if [ -n "$scan" ]; then
        bad "存在变量紧跟中文字符（bash 3.2 会吞字节）" "$(printf '%s' "$scan" | head -3)"
    else
        ok "变量后接中文处均使用花括号形式（bash 3.2 安全）"
    fi
else
    skip "未安装 python3，跳过 bash 3.2 多字节陷阱扫描"
fi

# ---------- 4. status --json / doctor --json 输出契约 ----------
TMP_PY="$(mktemp -t bh-verify)"
trap 'rm -f "$TMP_PY"' EXIT

if command -v python3 >/dev/null 2>&1; then
    status_json="$("$BH" status --json 2>/dev/null)"
    cat > "$TMP_PY" <<'PY'
import json, sys
try:
    d = json.load(sys.stdin)
except Exception as exc:
    print('不是合法 JSON: %s' % exc); raise SystemExit
need_top = ['cell', 'updatedAt', 'git', 'services', 'summary', 'database', 'home']
missing = [k for k in need_top if k not in d]
if missing:
    print('缺顶层字段: %s' % missing); raise SystemExit
need_svc = ['name', 'ready', 'replicas', 'image', 'age', 'restarts', 'phase',
            'imageCommit', 'upToDate', 'pid', 'health']
for s in d['services']:
    miss = [k for k in need_svc if k not in s]
    if miss:
        print('services[] 缺字段 %s: %s' % (s.get('name'), miss)); raise SystemExit
if d['cell'] != 'native':
    print('cell 应为 native，实际 %r' % d['cell']); raise SystemExit
print('')
PY
    err="$(printf '%s' "$status_json" | python3 "$TMP_PY")"
    if [ -z "$err" ]; then
        ok "status --json 字段形状与 Linux 实现一致（cell/git/services[]/summary/database/home）"
    else
        bad "status --json 契约不符" "$err"
    fi

    doctor_json="$("$BH" doctor --json 2>/dev/null | tail -n1)"
    cat > "$TMP_PY" <<'PY'
import json, sys
try:
    d = json.load(sys.stdin)
except Exception as exc:
    print('不是合法 JSON: %s' % exc); raise SystemExit
if 'ok' not in d or not isinstance(d.get('checks'), list) or not d['checks']:
    print('缺少 ok/checks[]: %r' % d); raise SystemExit
for c in d['checks']:
    if not {'name', 'status', 'detail'} <= set(c):
        print('check 项缺字段: %r' % c); raise SystemExit
print('')
PY
    err="$(printf '%s' "$doctor_json" | python3 "$TMP_PY")"
    if [ -z "$err" ]; then
        ok "doctor --json 输出 ok/checks[]"
    else
        bad "doctor --json 契约不符" "$err"
    fi
else
    skip "未安装 python3，跳过 JSON 契约检查"
fi

# ---------- 5. 行为 ----------
help_out="$("$BH" help 2>&1)"
case "$help_out" in
    *"bh status [--json]"*) ok "bh help 列出 status --json" ;;
    *) bad "bh help 缺少 status --json" ;;
esac
case "$help_out" in
    *"bh doctor [--json]"*) ok "bh help 列出 doctor --json" ;;
    *) bad "bh help 缺少 doctor --json" ;;
esac

out="$("$BH" lan on 2>&1)"; rc=$?
if [ "$rc" != 0 ] && printf '%s' "$out" | grep -q 'Windows 专有'; then
    ok "bh lan 明确报错（Windows 专有，指向 bh proxy install）"
else
    bad "bh lan 未按约定报错" "rc=$rc out=$(printf '%s' "$out" | head -1)"
fi

out="$("$BH" autostart on 2>&1)"; rc=$?
if [ "$rc" != 0 ] && printf '%s' "$out" | grep -q 'RunAtLoad'; then
    ok "bh autostart 明确报错（登录自启由 launchd RunAtLoad 提供）"
else
    bad "bh autostart 未按约定报错" "rc=$rc out=$(printf '%s' "$out" | head -1)"
fi

out="$("$BH" k8s status 2>&1)"; rc=$?
if [ "$rc" != 0 ] && printf '%s' "$out" | grep -q '退役'; then
    ok "bh k8s 给出退役指引并失败"
else
    bad "bh k8s 未给出退役指引" "rc=$rc"
fi

out="$("$BH" 不存在的命令 2>&1)"; rc=$?
[ "$rc" = 2 ] && ok "未知命令退出码为 2" || bad "未知命令退出码应为 2，实际 $rc"

# ---------- 6. 定位器（模拟 GUI/DSH：最小环境） ----------
if [ -x "$HOME/.local/bin/bh" ]; then
    if [ -f "$DATA_HOME/config/repo" ]; then
        ok "仓库标记存在：${DATA_HOME}/config/repo"
    else
        bad "缺少仓库标记 ${DATA_HOME}/config/repo" "GUI/DSH 不读 ~/.zprofile，需要 bh install 写入"
    fi
    out="$(cd /tmp && env -i HOME="$HOME" PATH="/usr/bin:/bin:/usr/sbin:/sbin" "$HOME/.local/bin/bh" status 2>&1)"
    rc=$?
    if [ "$rc" = 0 ] && printf '%s' "$out" | grep -q 'health:'; then
        ok "$HOME/.local/bin/bh 在最小环境下能定位仓库"
    else
        bad "$HOME/.local/bin/bh 在最小环境下无法工作" "rc=$rc $(printf '%s' "$out" | head -2)"
    fi
else
    skip "未安装 ~/.local/bin/bh（bh install 后可检查定位器）"
fi

printf '\n汇总：通过 %s，失败 %s，跳过 %s\n' "$PASSED" "$FAILED" "$SKIPPED"
[ "$FAILED" = 0 ] || exit 1
