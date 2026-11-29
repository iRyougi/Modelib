#!/usr/bin/env python3
"""Check the vendored AlphaDefect-Public encoder sources against their manifest (and, optionally, upstream).

    python modelib/tools/verify_vendor.py                      # files == MANIFEST.sha256, nothing extra or missing
    python modelib/tools/verify_vendor.py --upstream-git DIR   # also byte-compare with `git show <commit>:<path>` in DIR
    python modelib/tools/verify_vendor.py --write              # regenerate the manifest (only after a deliberate re-vendor)

Upstream is read with `git show`, not a checkout: the upstream repository has file names with ':' that Windows
cannot check out. Exit code 0 only when every check passes.
"""
from __future__ import annotations

import argparse
import hashlib
import subprocess
import sys
from pathlib import Path

VENDOR = Path(__file__).resolve().parent.parent / "vendor" / "alphadefect"
MANIFEST = VENDOR / "MANIFEST.sha256"
UPSTREAM_COMMIT = "f77831b6ea77b8ece32daf1912154ae081da875c"
UPSTREAM_PREFIX = "game-v0.114.0/"  # vendor/alphadefect/<path> == upstream game-v0.114.0/<path>
NOT_UPSTREAM = {"MANIFEST.sha256", "UPSTREAM.md", "LICENSE", ".gitattributes"}  # LICENSE is checked separately (repository root upstream)


def vendored_files() -> list[str]:
    return sorted(
        p.relative_to(VENDOR).as_posix()
        for p in VENDOR.rglob("*")
        if p.is_file() and p.relative_to(VENDOR).as_posix() not in NOT_UPSTREAM
    )


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def read_manifest() -> dict[str, str]:
    out: dict[str, str] = {}
    for line in MANIFEST.read_text(encoding="utf-8").splitlines():
        if line.strip():
            digest, path = line.split("  ", 1)
            out[path] = digest
    return out


def git_show(repo: Path, path: str) -> bytes:
    return subprocess.run(
        ["git", "-C", str(repo), "show", f"{UPSTREAM_COMMIT}:{path}"], check=True, capture_output=True
    ).stdout


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--upstream-git", type=Path, help="local clone of hmty-CHEN/AlphaDefect-Public (any checkout state)")
    ap.add_argument("--write", action="store_true", help="rewrite MANIFEST.sha256 from the vendored files")
    args = ap.parse_args()

    files = vendored_files()
    if args.write:
        MANIFEST.write_text("".join(f"{sha256((VENDOR / f).read_bytes())}  {f}\n" for f in files), encoding="utf-8", newline="\n")
        print(f"wrote {MANIFEST} ({len(files)} files)")
        return 0

    errors: list[str] = []
    manifest = read_manifest()
    for f in sorted(set(manifest) - set(files)):
        errors.append(f"missing: {f}")
    for f in sorted(set(files) - set(manifest)):
        errors.append(f"not in manifest: {f}")
    for f in sorted(set(files) & set(manifest)):
        if sha256((VENDOR / f).read_bytes()) != manifest[f]:
            errors.append(f"sha256 differs from manifest: {f}")

    if args.upstream_git:
        for f in files:
            if git_show(args.upstream_git, UPSTREAM_PREFIX + f) != (VENDOR / f).read_bytes():
                errors.append(f"differs from upstream {UPSTREAM_COMMIT[:7]}: {f}")
        if git_show(args.upstream_git, "LICENSE") != (VENDOR / "LICENSE").read_bytes():
            errors.append("LICENSE differs from upstream")

    for e in errors:
        print(e, file=sys.stderr)
    checked = "manifest" + (" + upstream" if args.upstream_git else "")
    print(f"{len(files)} vendored files, {checked}: {'OK' if not errors else f'{len(errors)} problem(s)'}")
    return 0 if not errors else 1


if __name__ == "__main__":
    raise SystemExit(main())
