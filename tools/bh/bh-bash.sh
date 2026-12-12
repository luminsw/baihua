#!/bin/sh
# bh 的 Git Bash / MSYS 入口（由 `bh install` 写到 %USERPROFILE%\.local\bin\bh，与 bh.ps1 同目录）。
# sh 里调不动 bh.cmd（不是可执行脚本）也调不动 bh.ps1（非可执行），所以需要这个 shim。
# 写入时由 install 强制 LF + 无 BOM：CRLF 会让 `#!/bin/sh\r` 直接失效。
dir=$(CDPATH= cd -- "$(dirname -- "$0")" && { pwd -W 2>/dev/null || pwd; })
ps1="$dir/bh.ps1"
if [ ! -f "$ps1" ]; then
    echo "bh: 找不到 $ps1 —— 先跑一次: powershell -NoProfile -ExecutionPolicy Bypass -File tools\\bh\\bh.ps1 install" >&2
    exit 127
fi
if command -v pwsh >/dev/null 2>&1; then shell=pwsh; else shell=powershell; fi
# exec：退出码原样透传给调用方（bh 的非 0 退出码是给脚本/CI 看的）
exec "$shell" -NoProfile -ExecutionPolicy Bypass -File "$ps1" "$@"
