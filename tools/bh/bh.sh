#!/bin/bash
# bh — 百花 CLI 入口（按平台分发）
#
# 支持的部署形态：
#   - Linux：原生 systemd + SQLite，实现见 tools/bh/linux/native/bh.sh
#   - macOS：原生 launchd + SQLite（LaunchAgent），实现见 tools/bh/mac/native/bh.sh
#   - Windows：bh.cmd / bh.ps1（native，dotnet 进程 + SQLite）
#
# 为什么 Linux 换掉 k8s：单节点家庭服务器上 k3s + PostgreSQL 的启动/恢复互相拖累
# （PG 崩溃恢复期间被存活探针反复重启，后端永远等不到数据库就退出）。
# 原生形态没有独立数据库进程、没有编排层：日志进 journald，备份就是打包 ~/.baihua。
#
# 用法: bh <command> [args]      bh help 查看全部命令
set -u

# 解析软链：经 ~/.local/bin/bh 调用时也能定位到仓库根。
# 不用 readlink -f —— macOS 的 readlink 没有 -f。
SCRIPT_PATH="${BASH_SOURCE[0]}"
while [ -L "$SCRIPT_PATH" ]; do
    LINK="$(readlink "$SCRIPT_PATH")"
    case "$LINK" in
        /*) SCRIPT_PATH="$LINK" ;;
        *)  SCRIPT_PATH="$(dirname "$SCRIPT_PATH")/$LINK" ;;
    esac
done
ROOT="$(cd "$(dirname "$SCRIPT_PATH")/../.." && pwd -P)"

case "${1:-}" in
    k8s|k3s|bh-k3s)
        echo "[bh] k8s 形态已退役（Linux 改为原生 systemd + SQLite）。" >&2
        echo "     直接执行: bh ${*:2}" >&2
        exit 1
        ;;
    dev|wslc|container|docker)
        echo "[bh] '$1' 是 Windows 侧的形态名；Linux/macOS 上直接用 bh <command>。" >&2
        echo "     例: bh status / bh start / bh doctor" >&2
        exit 1
        ;;
esac

case "$(uname -s)" in
    Darwin) exec bash "$ROOT/tools/bh/mac/native/bh.sh" "$@" ;;
    Linux)  exec bash "$ROOT/tools/bh/linux/native/bh.sh" "$@" ;;
    *)
        echo "[bh] 不支持的平台: $(uname -s)（可用: Linux / macOS；Windows 用 bh.cmd）" >&2
        exit 2
        ;;
esac
