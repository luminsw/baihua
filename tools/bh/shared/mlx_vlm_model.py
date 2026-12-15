#!/usr/bin/env python3
"""Download / cache-prepare MLX-VLM model files for `bh mlx-vlm`.

The server identifies a loaded model by the exact `--model` string. To keep the
model id stable (e.g. mlx-community/Qwen3-VL-4B-Instruct-4bit) without relying on
the network at startup, files are stored under $BAIHUA_HOME/mlx-vl/model and
exposed through a local offline HuggingFace cache layout (refs/main + snapshot
symlinks). HF_HUB_CACHE / HF_HUB_OFFLINE then resolve the repo id offline.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import pathlib
import shutil
import sys
import urllib.parse
import urllib.request

USER_AGENT = "baihua-bh-mlx-vlm/1.0"
MODELSCOPE_FILES = "https://modelscope.cn/api/v1/models/{repo}/repo/files?Revision=master&Root="
MODELSCOPE_FILE = "https://modelscope.cn/api/v1/models/{repo}/repo?Revision=master&FilePath={path}"


def log(message: str) -> None:
    print(f"[mlx-vlm] {message}", file=sys.stderr, flush=True)


def http_json(url: str):
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    with urllib.request.urlopen(req, timeout=30) as resp:
        return json.load(resp)


def sha256_file(path: pathlib.Path) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        for chunk in iter(lambda: handle.read(8 * 1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def verify_file(path: pathlib.Path, size: int, sha: str) -> bool:
    if not path.is_file():
        return False
    if size and path.stat().st_size != size:
        return False
    if sha and sha256_file(path).lower() != sha.lower():
        return False
    return True


def safe_target(dest: pathlib.Path, rel: str) -> pathlib.Path:
    rel_path = pathlib.PurePosixPath(rel)
    if rel_path.is_absolute() or ".." in rel_path.parts:
        raise RuntimeError(f"非法文件路径: {rel}")
    target = (dest / pathlib.Path(*rel_path.parts)).resolve()
    dest_resolved = dest.resolve()
    if target != dest_resolved and dest_resolved not in target.parents:
        raise RuntimeError(f"文件路径越界: {rel}")
    return target


def download_file(url: str, target: pathlib.Path, size: int, sha: str) -> None:
    if verify_file(target, size, sha):
        log(f"已存在并校验通过: {target.name}")
        return
    target.parent.mkdir(parents=True, exist_ok=True)
    part = target.with_name(target.name + ".part")
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    log(f"下载 {target.name} ...")
    with urllib.request.urlopen(req, timeout=60) as resp, open(part, "wb") as out:
        expected = int(resp.headers.get("Content-Length") or size or 0)
        got = 0
        last_logged = 0
        while True:
            chunk = resp.read(1024 * 1024)
            if not chunk:
                break
            out.write(chunk)
            got += len(chunk)
            if expected and got - last_logged >= 50 * 1024 * 1024:
                log(f"  {target.name}: {got / 1048576:.1f}/{expected / 1048576:.1f} MB")
                last_logged = got
    actual_size = part.stat().st_size
    if size and actual_size != size:
        part.unlink(missing_ok=True)
        raise RuntimeError(f"大小不匹配 {target.name}: got {actual_size}, expected {size}")
    if sha:
        actual_sha = sha256_file(part)
        if actual_sha.lower() != sha.lower():
            part.unlink(missing_ok=True)
            raise RuntimeError(f"SHA-256 不匹配 {target.name}: got {actual_sha}, expected {sha}")
    os.replace(part, target)
    log(f"完成 {target.name}（{actual_size} bytes）")


def download_modelscope(repo: str, dest: pathlib.Path) -> None:
    listing_url = MODELSCOPE_FILES.format(repo=urllib.parse.quote(repo, safe="/"))
    data = http_json(listing_url)
    payload = data.get("Data") if isinstance(data, dict) else data
    if isinstance(payload, dict):
        payload = payload.get("Files") or payload.get("files") or []
    if not isinstance(payload, list):
        raise RuntimeError(f"ModelScope 返回格式无法识别: {str(data)[:200]}")
    files = []
    for item in payload:
        if not isinstance(item, dict):
            continue
        if item.get("Type") not in (None, "", "blob"):
            continue
        rel = item.get("Path") or item.get("Name")
        if not rel:
            continue
        files.append((rel, int(item.get("Size") or 0), str(item.get("Sha256") or "").strip()))
    if not files:
        raise RuntimeError("ModelScope 文件列表为空")

    log(f"从 ModelScope 下载 {repo}（{len(files)} 个文件）到 {dest}")
    for rel, size, sha in files:
        target = safe_target(dest, rel)
        encoded = urllib.parse.quote(rel, safe="")
        url = MODELSCOPE_FILE.format(repo=urllib.parse.quote(repo, safe="/"), path=encoded)
        download_file(url, target, size, sha)


def download_hf(repo: str, dest: pathlib.Path, hf_endpoint: str) -> None:
    if hf_endpoint:
        os.environ.setdefault("HF_ENDPOINT", hf_endpoint)
    from huggingface_hub import snapshot_download

    log(f"从 HuggingFace（{os.environ.get('HF_ENDPOINT', 'https://huggingface.co')}）下载 {repo} 到 {dest}")
    snapshot_download(repo_id=repo, local_dir=str(dest))


def prepare_cache(repo: str, model_dir: pathlib.Path, cache_dir: pathlib.Path) -> None:
    source = model_dir.resolve()
    if not source.is_dir():
        raise RuntimeError(f"模型目录不存在: {source}")
    # 固定一个 40 位十六进制 commit，确保 offline snapshot_download 能通过 refs/main 找到快照
    commit = "0000000000000000000000000000000000000001"
    repo_dir = cache_dir / ("models--" + repo.replace("/", "--"))
    snapshot = repo_dir / "snapshots" / commit
    refs = repo_dir / "refs"
    snapshot.mkdir(parents=True, exist_ok=True)
    refs.mkdir(parents=True, exist_ok=True)
    (refs / "main").write_text(commit, encoding="utf-8")

    wanted: set[pathlib.Path] = set()
    for path in source.rglob("*"):
        if path.is_dir():
            continue
        rel = path.relative_to(source)
        if ".cache" in rel.parts:
            continue
        wanted.add(rel)
        target = snapshot / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        if target.is_symlink() or target.exists():
            try:
                if target.resolve() == path.resolve():
                    continue
            except OSError:
                pass
            if target.is_dir() and not target.is_symlink():
                continue
            target.unlink()
        os.symlink(path.resolve(), target)

    for path in list(snapshot.rglob("*")):
        if path.is_symlink():
            rel = path.relative_to(snapshot)
            if rel not in wanted:
                path.unlink()

    snapshots_dir = repo_dir / "snapshots"
    for child in snapshots_dir.iterdir():
        if child.name != commit and child.is_dir():
            shutil.rmtree(child, ignore_errors=True)

    log(f"离线 HF 缓存已就绪: {repo_dir}（{len(wanted)} 个文件）")


def main() -> int:
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="command", required=True)

    dl = sub.add_parser("download")
    dl.add_argument("--repo", required=True)
    dl.add_argument("--dest", required=True)
    dl.add_argument("--hf-endpoint", default="")

    cache = sub.add_parser("prepare-cache")
    cache.add_argument("--repo", required=True)
    cache.add_argument("--model-dir", required=True)
    cache.add_argument("--cache-dir", required=True)

    args = parser.parse_args()
    if args.command == "download":
        dest = pathlib.Path(args.dest)
        try:
            download_modelscope(args.repo, dest)
        except Exception as exc:  # noqa: BLE001 - 回退到 HuggingFace
            log(f"ModelScope 下载失败（{exc}），改试 HuggingFace 镜像")
            try:
                download_hf(args.repo, dest, args.hf_endpoint)
            except Exception as hf_exc:  # noqa: BLE001
                log(f"HuggingFace 下载也失败: {hf_exc}")
                return 1
        return 0

    if args.command == "prepare-cache":
        prepare_cache(args.repo, pathlib.Path(args.model_dir), pathlib.Path(args.cache_dir))
        return 0

    return 2


if __name__ == "__main__":
    raise SystemExit(main())
