#!/usr/bin/env python3
"""Builds the shared Modelib.Runtime.Onnx mod folder (Python + NumPy + ONNX Runtime + modelib_client).

    python runtimes/onnx/build_onnx_runtime.py --out <dir> [--version 1.0.0] [--workshop-id <id>]
"""
from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
MODELIB_ROOT = HERE.parent.parent
UNUSED = ["tkinter", "matplotlib", "IPython", "pyarrow", "scipy", "pandas", "sympy", "PIL", "jinja2", "networkx", "torch"]


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--out", required=True, help="output parent directory")
    ap.add_argument("--version", default="1.0.0")
    ap.add_argument("--runtime-id", default="modelib-onnx")
    ap.add_argument("--workshop-id", default=None)
    args = ap.parse_args()

    out = Path(args.out).resolve()
    work = out / "_build_onnx"
    stage = work / "stage"
    if stage.exists():
        shutil.rmtree(stage)
    stage.mkdir(parents=True)

    shutil.copy2(HERE / "onnx_runner.py", stage / "onnx_runner.py")
    shutil.copy2(MODELIB_ROOT / "python" / "modelib_client.py", stage / "modelib_client.py")

    cmd = [
        sys.executable, "-m", "PyInstaller", "--noconfirm", "--onedir", "--console", "--name", "onnx_runner",
        "--distpath", str(work / "dist"), "--workpath", str(work / "work"), "--specpath", str(work),
        "--paths", str(stage),
        "--hidden-import", "numpy", "--hidden-import", "onnxruntime", "--hidden-import", "modelib_client",
    ]
    for m in UNUSED:
        cmd += ["--exclude-module", m]
    subprocess.run(cmd + [str(stage / "onnx_runner.py")], check=True, cwd=stage)

    mod_id = "Modelib.Runtime.Onnx"
    pkg = out / mod_id
    if pkg.exists():
        shutil.rmtree(pkg)
    shutil.copytree(work / "dist" / "onnx_runner", pkg / "runner")

    exe_name = "onnx_runner.exe" if sys.platform == "win32" else "onnx_runner"
    rt_obj = {
        "id": args.runtime_id,
        "name": "Modelib Universal ONNX & Python Runtime",
        "version": args.version,
        "command": [f"runner/{exe_name}"],
        "description": "Shared Python + NumPy + ONNX Runtime environment for visible_state and custom-encoded Modelib models.",
    }
    if args.workshop_id:
        rt_obj["workshop_id"] = str(args.workshop_id)

    manifest = {
        "id": mod_id,
        "name": "Modelib Runtime: ONNX & Python",
        "author": "Modelib",
        "description": "Shared lightweight runtime (Python + NumPy + ONNX Runtime) for Modelib AI models. Install once; model authors upload small .onnx + agent.py mods without PyInstaller.",
        "version": args.version,
        "has_pck": False,
        "has_dll": False,
        "dependencies": [{"id": "Modelib", "min_version": "0.9.0"}],
        "affects_gameplay": False,
        "min_game_version": "0.114.0",
        "modelib_runtime": rt_obj,
    }
    (pkg / f"{mod_id}.json").write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    size_mb = sum(p.stat().st_size for p in pkg.rglob("*") if p.is_file()) / 2**20
    print(f"{pkg}  {size_mb:.1f} MB", flush=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
