#!/usr/bin/env python3
"""Builds the shared Modelib.Runtime.Onnx mod folder (full Python stdlib + NumPy + ONNX Runtime + modelib_client).

    python runtimes/onnx/build_onnx_runtime.py --out <dir> [--version 1.0.1] [--workshop-id <id>] [--merge]

Places binaries under ``runner/<platform>/`` and writes ``"commands": {"windows": [...], "macos": [...]}`` so Windows
and macOS builds can be merged into a single cross-platform Workshop Runtime item (--merge keeps existing platforms).
Bundles the entire Python standard library via --hidden-import so dynamic agent.py scripts never hit ModuleNotFoundError
on stdlib modules such as heapq, bisect, dataclasses, statistics, csv, sqlite3, gzip, decimal, fractions, etc.
"""
from __future__ import annotations

import argparse
import importlib.util
import json
import shutil
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
MODELIB_ROOT = HERE.parent.parent
UNUSED = [
    "tkinter", "turtle", "turtledemo", "idlelib", "test", "lib2to3", "ensurepip", "venv",
    "antigravity", "this", "pydoc_data", "matplotlib", "IPython", "pyarrow", "scipy",
    "pandas", "sympy", "PIL", "jinja2", "networkx", "torch",
]
if sys.platform == "win32":
    UNUSED.append("curses")


def _platform_key() -> str:
    if sys.platform == "win32":
        return "windows"
    if sys.platform == "darwin":
        return "macos"
    return "linux"


def _collect_stdlib_modules() -> list[str]:
    skip = set(UNUSED)
    mods: list[str] = []
    for name in sorted(sys.stdlib_module_names):
        if name.startswith("_") or name in skip:
            continue
        try:
            if importlib.util.find_spec(name) is not None:
                mods.append(name)
        except Exception:
            continue
    # Include key submodules commonly imported directly by RL/agent scripts
    for sub in ("concurrent.futures", "urllib.request", "urllib.parse", "xml.etree.ElementTree", "unittest.mock"):
        mods.append(sub)
    return mods


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--out", required=True, help="output parent directory")
    ap.add_argument("--version", default="1.0.1")
    ap.add_argument("--runtime-id", default="modelib-onnx")
    ap.add_argument("--workshop-id", default="3848566167")
    ap.add_argument("--merge", action="store_true", help="keep existing runner/<other_platform> folders and merge commands")
    args = ap.parse_args()

    plat = _platform_key()
    out = Path(args.out).resolve()
    work = out / f"_build_onnx_{plat}"
    stage = work / "stage"
    if stage.exists():
        shutil.rmtree(stage)
    stage.mkdir(parents=True)

    shutil.copy2(HERE / "onnx_runner.py", stage / "onnx_runner.py")
    shutil.copy2(MODELIB_ROOT / "python" / "modelib_client.py", stage / "modelib_client.py")

    stdlib_mods = _collect_stdlib_modules()
    cmd = [
        sys.executable, "-m", "PyInstaller", "--noconfirm", "--onedir", "--console", "--name", "onnx_runner",
        "--distpath", str(work / "dist"), "--workpath", str(work / "work"), "--specpath", str(work),
        "--paths", str(stage),
        "--hidden-import", "numpy", "--hidden-import", "onnxruntime", "--hidden-import", "modelib_client",
    ]
    for sm in stdlib_mods:
        cmd += ["--hidden-import", sm]
    for m in UNUSED:
        cmd += ["--exclude-module", m]
    subprocess.run(cmd + [str(stage / "onnx_runner.py")], check=True, cwd=stage)

    mod_id = "Modelib.Runtime.Onnx"
    pkg = out / mod_id
    manifest_file = pkg / f"{mod_id}.json"

    existing_commands: dict[str, list[str]] = {}
    if args.merge and manifest_file.is_file():
        old = json.loads(manifest_file.read_text(encoding="utf-8"))
        existing_commands = dict(old.get("modelib_runtime", {}).get("commands") or {})
    elif pkg.exists():
        shutil.rmtree(pkg)

    plat_runner_dir = pkg / "runner" / plat
    if plat_runner_dir.exists():
        shutil.rmtree(plat_runner_dir)
    plat_runner_dir.parent.mkdir(parents=True, exist_ok=True)
    shutil.copytree(work / "dist" / "onnx_runner", plat_runner_dir)
    shutil.rmtree(work, ignore_errors=True)

    exe_name = "onnx_runner.exe" if plat == "windows" else "onnx_runner"
    existing_commands[plat] = [f"runner/{plat}/{exe_name}"]

    rt_obj: dict[str, object] = {
        "id": args.runtime_id,
        "name": "Modelib Universal ONNX & Python Runtime",
        "version": args.version,
        "commands": existing_commands,
        "description": "Shared Python 3.12 (full stdlib) + NumPy + ONNX Runtime environment for Modelib models.",
    }
    if args.workshop_id:
        rt_obj["workshop_id"] = str(args.workshop_id)

    manifest = {
        "id": mod_id,
        "name": "Modelib Runtime: ONNX & Python",
        "author": "Modelib",
        "description": "Shared lightweight runtime (Python 3.12 full stdlib + NumPy + ONNX Runtime) for Modelib AI models.",
        "version": args.version,
        "has_pck": False,
        "has_dll": False,
        "dependencies": [{"id": "Modelib", "min_version": "0.9.1"}],
        "affects_gameplay": False,
        "min_game_version": "0.114.0",
        "modelib_runtime": rt_obj,
    }
    manifest_file.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    size_mb = sum(p.stat().st_size for p in pkg.rglob("*") if p.is_file()) / 2**20
    print(f"{pkg} ({plat}, {len(stdlib_mods)} stdlib modules)  {size_mb:.1f} MB", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
