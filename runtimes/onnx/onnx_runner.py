#!/usr/bin/env python3
"""Universal Python + NumPy + ONNX Runtime runner for Modelib (runtime id: "modelib-onnx").

Started by Modelib for any model mod that declares::

    "modelib_model": {
      "id": "my-agent",
      "name": "My Agent",
      "version": "1.0.0",
      "roles": ["play", "advise"],
      "runtime": "modelib-onnx",
      "entry": "agent.py",
      "weights": "policy.onnx"   // optional: omitted for pure rule/search agents, or .npz / .json weights
    }

In ``agent.py``, define ``choose(frame) -> int`` and/or ``advise(frame) -> tuple`` (plus optional
``init(weights, session, model_dir)``). Both ``numpy`` and ``onnxruntime`` are pre-installed in this runtime.
"""
from __future__ import annotations

import argparse
import importlib.util
import inspect
import os
import sys
from pathlib import Path
from typing import Any

HERE = Path(getattr(sys, "_MEIPASS", Path(__file__).resolve().parent))
for p in (HERE, HERE.parent.parent / "python"):
    if p.is_dir() and str(p) not in sys.path:
        sys.path.insert(0, str(p))

import numpy as np  # noqa: E402,F401 — ensure bundled & importable by user entry scripts
import onnxruntime as ort  # noqa: E402
from modelib_client import Frame, run_model  # noqa: E402


def _load_entry_module(entry_path: Path):
    if str(entry_path.parent) not in sys.path:
        sys.path.insert(0, str(entry_path.parent))
    spec = importlib.util.spec_from_file_location("modelib_user_agent", entry_path)
    if spec is None or spec.loader is None:
        raise RuntimeError(f"cannot load Python entry script: {entry_path}")
    mod = importlib.util.module_from_spec(spec)
    sys.modules["modelib_user_agent"] = mod
    spec.loader.exec_module(mod)
    return mod


def _wrap_callback(fn, session: Any):
    if fn is None:
        return None
    params = list(inspect.signature(fn).parameters.values())
    accepts_two = any(p.kind == inspect.Parameter.VAR_POSITIONAL for p in params) or len(
        [p for p in params if p.kind in (inspect.Parameter.POSITIONAL_ONLY, inspect.Parameter.POSITIONAL_OR_KEYWORD)]
    ) >= 2
    return (lambda frame: fn(frame, session)) if accepts_two else fn


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--entry", default=os.environ.get("MODELIB_ENTRY"), help="path to agent.py")
    ap.add_argument("--weights", default=os.environ.get("MODELIB_WEIGHTS"), help="optional path to .onnx / weights file")
    ap.add_argument("--roles", default=os.environ.get("MODELIB_MODEL_ROLES", "play,advise"))
    args = ap.parse_args()

    model_dir = Path(os.environ.get("MODELIB_MODEL_DIR") or Path.cwd()).resolve()
    # No implicit default: only an entry declared by a mod-sourced package (passed as --entry / MODELIB_ENTRY) is executed.
    # User weight packs never declare "entry", so this runtime refuses them instead of running a stray agent.py.
    if not args.entry:
        raise SystemExit("no entry script declared (model.json \"entry\"); modelib-onnx never runs an implicit agent.py")
    entry = Path(args.entry).resolve()
    if not entry.is_file():
        raise SystemExit(f"entry script not found: {entry}")

    weights = Path(args.weights).resolve() if args.weights else None
    if weights is not None and not weights.is_file():
        raise SystemExit(f"weights file not found: {weights}")

    session = None
    if weights is not None and weights.suffix.lower() == ".onnx":
        sess_opts = ort.SessionOptions()
        sess_opts.intra_op_num_threads = 1
        sess_opts.inter_op_num_threads = 1
        session = ort.InferenceSession(str(weights), sess_options=sess_opts, providers=["CPUExecutionProvider"])

    mod = _load_entry_module(entry)
    init_fn = getattr(mod, "init", None)
    if callable(init_fn):
        init_fn(weights=weights, session=session, model_dir=model_dir)

    choose_fn = _wrap_callback(getattr(mod, "choose", None), session)
    advise_fn = _wrap_callback(getattr(mod, "advise", None), session)
    if choose_fn is None and advise_fn is None:
        raise SystemExit(f"{entry.name} must define choose(frame) and/or advise(frame)")

    adapter = getattr(mod, "ADAPTER", {"id": "none"})
    capabilities = tuple(getattr(mod, "CAPABILITIES", ("visible_state",)))
    roles = [r for r in args.roles.split(",") if r]
    print(f"[modelib-onnx] loaded {entry.name} (weights={weights.name if weights else 'none'}, roles={roles})", flush=True)

    run_model(choose=choose_fn, advise=advise_fn, adapter=adapter, capabilities=capabilities,
              roles=roles, log=lambda m: print(m, flush=True))
    return 0


if __name__ == "__main__":
    sys.exit(main())
