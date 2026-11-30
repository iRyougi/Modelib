#!/usr/bin/env python3
"""Standalone Modelib packaging, offline validation, and Steam Workshop upload CLI (standard library only).

Commands:
  python python/modelib_pack.py init <dir> --id my-agent --name "My Agent" [--runtime modelib-onnx|alphadefect-torch]
  python python/modelib_pack.py validate <dir> [--require-dry-run]
  python python/modelib_pack.py build <dir> --out <dist_dir> [--workshop-id 0]
  python python/modelib_pack.py upload <staged_workshop_dir> --user <steam_login> [--steamcmd steamcmd]
"""
from __future__ import annotations

import argparse
import base64
import importlib.util
import inspect
import json
import re
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path
from typing import Any

HERE = Path(__file__).resolve().parent
MODELIB_ROOT = HERE.parent
SAMPLES_PATH = MODELIB_ROOT / "spec" / "examples" / "visible_state.v1.samples.json"
STS2_APP_ID = "2868840"
KNOWN_RUNTIME_WORKSHOP_IDS = {
    "modelib-onnx": "3848566167",
    "alphadefect-torch": "3848566270",
}

if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))
from modelib_client import Frame  # noqa: E402

_DEFAULT_PNG_B64 = (
    "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAAQklEQVR4nO3PQREAAAgDoC2G/Yt6"
    "g4RPTPJM7g4AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADwGQMlAAH7p9nOAAAA"
    "AElFTkSuQmCC"
)

AGENT_TEMPLATE = '''"""Modelib agent entry script (runs on Modelib.Runtime.Onnx).

Pre-installed in Modelib.Runtime.Onnx:
  - Complete Python 3.12 standard library (heapq, dataclasses, bisect, statistics, json, math, random, ...)
  - numpy (import numpy as np)
  - onnxruntime (session is passed automatically to init() when weights is a .onnx file)

Functions:
  - init(weights, session, model_dir): optional startup hook.
  - choose(frame) -> int: returns the chosen index in frame.candidates when playing (F8).
  - advise(frame) -> tuple: returns (choice_idx, scores, note, values[, candidate_values[, meta]]).
"""
from __future__ import annotations

from pathlib import Path
from typing import Any

ORT_SESSION = None


def init(weights: Path | None = None, session: Any = None, model_dir: Path | None = None) -> None:
    global ORT_SESSION
    ORT_SESSION = session


def _score_candidates(frame) -> list[float]:
    """Replace with your feature encoder (numpy) + ORT_SESSION.run(...) inference."""
    cands = frame.candidates
    return [-0.1 if c["kind"] == "EndTurn" else 0.5 for c in cands]


def choose(frame) -> int:
    scores = _score_candidates(frame)
    return max(range(len(scores)), key=scores.__getitem__)


def advise(frame):
    scores = _score_candidates(frame)
    best = max(range(len(scores)), key=scores.__getitem__)
    values = {"fight_win": 0.5} if (frame.state or {}).get("combat") is not None else {"run_win": 0.5}
    return best, scores, "template policy", values
'''


def _mod_pascal_id(model_id: str) -> str:
    parts = [w for w in re.split(r"[^A-Za-z0-9]+", model_id) if w]
    return "Modelib.Model." + "".join(w[:1].upper() + w[1:] for w in parts)


def _contained(base: Path, rel: str, field: str) -> Path:
    p = Path(rel)
    if p.is_absolute():
        raise ValueError(f"{field} must be a relative path inside the package, got {rel!r}")
    base_res = base.resolve()
    full = (base_res / p).resolve()
    try:
        full.relative_to(base_res)
    except ValueError as exc:
        raise ValueError(f"{field} escapes package directory: {rel!r}") from exc
    return full


def _find_manifest(pkg_dir: Path) -> tuple[Path, dict[str, Any], dict[str, Any]]:
    jsons = sorted(pkg_dir.glob("*.json"))
    for jf in jsons:
        data = json.loads(jf.read_text(encoding="utf-8"))
        if isinstance(data, dict) and isinstance(data.get("modelib_model"), dict):
            return jf, data, data["modelib_model"]
    model_json = pkg_dir / "model.json"
    if model_json.is_file():
        data = json.loads(model_json.read_text(encoding="utf-8"))
        if isinstance(data, dict):
            return model_json, data, data
    raise ValueError(f"no manifest carrying 'modelib_model' (or model.json) found in {pkg_dir}")


def cmd_init(args: argparse.Namespace) -> int:
    dest = Path(args.dir).resolve()
    if dest.exists() and any(dest.iterdir()):
        raise SystemExit(f"target directory is not empty: {dest}")
    dest.mkdir(parents=True, exist_ok=True)

    mod_id = _mod_pascal_id(args.id)
    chars = [c.strip().upper() for c in (args.character or "").split(",") if c.strip()]
    # IMPORTANT: Only list Modelib in the game mod manifest's "dependencies"! Listing Modelib.Runtime.* here would
    # cause the game's ModManager to skip loading the model mod when the runtime is missing, hiding the in-game F9
    # "Missing runtime -> Open Workshop to Subscribe" prompt. Declare Runtime as a Steam Workshop Required Item instead.
    deps = [{"id": "Modelib", "min_version": "0.9.1"}]
    ws_id = args.runtime_workshop_id or KNOWN_RUNTIME_WORKSHOP_IDS.get(args.runtime)

    model_spec: dict[str, Any] = {
        "id": args.id,
        "name": args.name,
        "version": args.version,
        "roles": ["play", "advise"],
        "runtime": args.runtime,
        **({"entry": "agent.py"} if args.runtime == "modelib-onnx" else {}),
        **({"weights": args.weights} if args.weights else {}),
        **({"characters": chars} if chars else {}),
        **({"runtime_workshop_id": ws_id} if ws_id else {}),
        "description": f"{args.name} for Modelib.",
    }
    manifest = {
        "id": mod_id,
        "name": f"Modelib model: {args.name}",
        "author": args.author,
        "description": f"{args.name}: AI model for Modelib (press F8 to play, F9 to select models in Modelib Autoplay).",
        "version": args.version,
        "has_pck": False,
        "has_dll": False,
        "dependencies": deps,
        "affects_gameplay": False,
        "min_game_version": "0.114.0",
        "modelib_model": model_spec,
    }
    (dest / f"{mod_id}.json").write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    if args.runtime == "modelib-onnx":
        (dest / "agent.py").write_text(AGENT_TEMPLATE, encoding="utf-8")
    print(f"initialized {dest} ({mod_id})")
    return 0


def validate_package(pkg_dir: Path, *, require_dry_run: bool = False) -> list[str]:
    errors: list[str] = []
    try:
        mf_path, top, m = _find_manifest(pkg_dir)
    except Exception as exc:
        return [str(exc)]

    # Warn if someone put Modelib.Runtime.* in game mod dependencies
    for dep in top.get("dependencies") or []:
        if isinstance(dep, dict) and str(dep.get("id", "")).startswith("Modelib.Runtime."):
            errors.append(
                f"{mf_path.name}: remove '{dep['id']}' from 'dependencies' (keep only 'Modelib' so the game still loads "
                "this mod and shows the F9 Workshop subscribe button when the runtime is missing; link the runtime via "
                "'runtime_workshop_id' and Steam Workshop Required Items instead)."
            )

    for req_str in ("id", "name", "version"):
        if not isinstance(m.get(req_str), str) or not m[req_str].strip():
            errors.append(f"{mf_path.name}: missing non-empty string '{req_str}'")

    roles = m.get("roles")
    if not isinstance(roles, list) or not roles or any(r not in ("play", "advise") for r in roles):
        errors.append(f"{mf_path.name}: 'roles' must be a non-empty list of 'play' / 'advise'")
        roles = []

    cmd = m.get("command")
    cmds = m.get("commands")
    rt = m.get("runtime")
    weights = m.get("weights")
    entry = m.get("entry")
    if not cmd and not cmds and not rt:
        errors.append(f"{mf_path.name}: must declare 'runtime', 'commands', or 'command'")
    if rt and not weights and not entry:
        errors.append(f"{mf_path.name}: runtime-based package must specify 'weights' and/or 'entry'")

    ws_id = m.get("runtime_workshop_id")
    if ws_id is not None and (not isinstance(ws_id, str) or not ws_id.isdigit()):
        errors.append(f"{mf_path.name}: 'runtime_workshop_id' must be a digits-only string")

    weights_path: Path | None = None
    entry_path: Path | None = None
    for field, val in (("weights", weights), ("entry", entry), ("catalog", m.get("catalog"))):
        if val is not None:
            try:
                resolved = _contained(pkg_dir, val, field)
                if not resolved.exists():
                    errors.append(f"{mf_path.name}: {field} does not exist: {val}")
                elif field == "weights":
                    weights_path = resolved
                elif field == "entry":
                    entry_path = resolved
            except ValueError as exc:
                errors.append(str(exc))

    if errors:
        return errors

    if entry_path is not None and entry_path.suffix.lower() == ".py" and SAMPLES_PATH.is_file():
        samples = json.loads(SAMPLES_PATH.read_text(encoding="utf-8"))
        session = None
        if weights_path is not None and weights_path.suffix.lower() == ".onnx":
            try:
                import onnxruntime as ort  # type: ignore
                session = ort.InferenceSession(str(weights_path), providers=["CPUExecutionProvider"])
            except ImportError:
                msg = ("current Python does not have 'onnxruntime' installed "
                       "(run 'pip install numpy onnxruntime' to dry-run ONNX inference locally)")
                if require_dry_run:
                    errors.append(msg)
                    return errors
                print(f"[validate] note: {msg}; skipping local dry-run.")
                return errors
            except Exception as exc:
                errors.append(f"ONNX model failed to load ({weights_path.name}): {exc}")
                return errors

        try:
            if str(entry_path.parent) not in sys.path:
                sys.path.insert(0, str(entry_path.parent))
            spec = importlib.util.spec_from_file_location("_validate_agent", entry_path)
            mod = importlib.util.module_from_spec(spec)  # type: ignore[arg-type]
            spec.loader.exec_module(mod)  # type: ignore[union-attr]
            init_fn = getattr(mod, "init", None)
            if callable(init_fn):
                init_fn(weights=weights_path, session=session, model_dir=pkg_dir)

            choose_fn = getattr(mod, "choose", None)
            advise_fn = getattr(mod, "advise", None)
            if "play" in roles and not callable(choose_fn):
                errors.append(f"{entry_path.name}: role 'play' declared, but choose(frame) is missing")
            if "advise" in roles and not callable(advise_fn):
                errors.append(f"{entry_path.name}: role 'advise' declared, but advise(frame) is missing")

            def _call(fn, f):
                params = [p for p in inspect.signature(fn).parameters.values()
                          if p.kind in (inspect.Parameter.POSITIONAL_ONLY, inspect.Parameter.POSITIONAL_OR_KEYWORD)]
                return fn(f, session) if len(params) >= 2 else fn(f)

            for s in samples:
                fake_cands = [
                    {"kind": "PlayCard", "a": {"t": "card", "id": "STRIKE", "upgrade": 0, "pile": "Hand", "pos": 0},
                     "b": None, "key": None, "f": [0, 0, 0], "dup": 0},
                    {"kind": "EndTurn", "a": None, "b": None, "key": None, "f": [0, 0, 0], "dup": 0},
                ]
                header = {"protocol": "modelib/1", "step": 1, "decision": s["decision"], "candidates": fake_cands, "state": s}
                frame = Frame(header=header, adapter_bytes=b"", state=s)
                if callable(choose_fn):
                    idx = _call(choose_fn, frame)
                    if not isinstance(idx, int) or not (0 <= idx < len(fake_cands)):
                        errors.append(f"choose() on {s['decision']['kind']} returned invalid index {idx!r}")
                if callable(advise_fn):
                    ans = _call(advise_fn, frame)
                    if not isinstance(ans, tuple) or not (3 <= len(ans) <= 6):
                        errors.append(f"advise() on {s['decision']['kind']} must return a 3..6-tuple, got {ans!r}")
                    else:
                        a_idx, scores, note, *rest = ans
                        if a_idx is not None and (not isinstance(a_idx, int) or not (0 <= a_idx < len(fake_cands))):
                            errors.append(f"advise() choice index out of range: {a_idx!r}")
                        if scores is not None and len(scores) != len(fake_cands):
                            errors.append(f"advise() scores length {len(scores)} != {len(fake_cands)}")
                        if rest and rest[0] is not None:
                            for vk, vv in rest[0].items():
                                if vk in ("run_win", "fight_win") and not (0.0 <= float(vv) <= 1.0):
                                    errors.append(f"advise() values.{vk}={vv} must be in [0, 1]")
                        if len(rest) > 2 and rest[2] is not None:
                            json.dumps(rest[2])
        except ModuleNotFoundError as exc:
            if exc.name in ("numpy", "onnxruntime") and not require_dry_run:
                print(f"[validate] note: local Python does not have '{exc.name}' installed "
                      f"(it IS pre-installed inside Modelib.Runtime.Onnx; run 'pip install numpy onnxruntime' "
                      "if you want local dry-run execution). Manifest and path checks passed.")
            else:
                errors.append(
                    f"{entry_path.name} imports unavailable module '{exc.name}' "
                    "(Modelib.Runtime.Onnx provides Python 3.12 stdlib + numpy + onnxruntime; bundle any custom .py helper inside your mod folder)."
                )
        except Exception as exc:
            errors.append(f"dry-run of {entry_path.name} failed: {exc}")

    return errors


def cmd_validate(args: argparse.Namespace) -> int:
    pkg_dir = Path(args.dir).resolve()
    errs = validate_package(pkg_dir, require_dry_run=args.require_dry_run)
    if errs:
        print("VALIDATION FAILED:\n  - " + "\n  - ".join(errs), file=sys.stderr)
        return 1
    print(f"OK: {pkg_dir} passed validation.")
    return 0


def cmd_build(args: argparse.Namespace) -> int:
    src = Path(args.dir).resolve()
    errs = validate_package(src)
    if errs:
        print("VALIDATION FAILED:\n  - " + "\n  - ".join(errs), file=sys.stderr)
        return 1

    mf_path, top, m = _find_manifest(src)
    mod_id = top.get("id") if "modelib_model" in top else _mod_pascal_id(m["id"])
    out_root = Path(args.out).resolve() / f"{m['id']}-{m['version']}"
    if out_root.exists():
        shutil.rmtree(out_root)
    content_mod = out_root / "content" / mod_id
    content_mod.mkdir(parents=True)

    ignore = shutil.ignore_patterns("__pycache__", "*.pyc", ".git", ".DS_Store", "dist", "_build*")
    for item in src.iterdir():
        if item.name in ("__pycache__", ".git", "dist") or item.name.endswith(".vdf"):
            continue
        dest = content_mod / item.name
        if item.is_dir():
            shutil.copytree(item, dest, ignore=ignore)
        else:
            shutil.copy2(item, dest)

    if "modelib_model" not in top:
        if m.get("runtime") and not m.get("runtime_workshop_id") and m["runtime"] in KNOWN_RUNTIME_WORKSHOP_IDS:
            m = {**m, "runtime_workshop_id": KNOWN_RUNTIME_WORKSHOP_IDS[m["runtime"]]}
        mod_manifest = {
            "id": mod_id,
            "name": f"Modelib model: {m['name']}",
            "author": m.get("author", "Community"),
            "description": m.get("description") or f"{m['name']} for Modelib.",
            "version": m["version"],
            "has_pck": False,
            "has_dll": False,
            "dependencies": [{"id": "Modelib", "min_version": "0.9.1"}],
            "affects_gameplay": False,
            "min_game_version": "0.114.0",
            "modelib_model": m,
        }
        (content_mod / f"{mod_id}.json").write_text(json.dumps(mod_manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        if (content_mod / "model.json").exists():
            (content_mod / "model.json").unlink()

    preview = out_root / "preview.png"
    if (src / "preview.png").is_file():
        shutil.copy2(src / "preview.png", preview)
    else:
        preview.write_bytes(base64.b64decode(_DEFAULT_PNG_B64))

    content_escaped = str((out_root / "content").resolve()).replace("\\", "\\\\")
    preview_escaped = str(preview.resolve()).replace("\\", "\\\\")
    title = f"Modelib Model: {m['name']}"
    desc = m.get("description") or f"{m['name']} AI model for Slay the Spire 2 (built on Modelib)."
    vis_line = '\t"visibility"\t\t"0"\n' if str(args.workshop_id) == "0" else ""
    vdf = (
        '"workshopitem"\n{\n'
        f'\t"appid"\t\t"{STS2_APP_ID}"\n'
        f'\t"publishedfileid"\t\t"{args.workshop_id}"\n'
        f'\t"contentfolder"\t\t"{content_escaped}"\n'
        f'\t"previewfile"\t\t"{preview_escaped}"\n'
        f'{vis_line}'
        f'\t"title"\t\t"{title}"\n'
        f'\t"description"\t\t"{desc}"\n'
        f'\t"changenote"\t\t"Version {m["version"]}"\n'
        '}\n'
    )
    vdf_path = out_root / "workshop.vdf"
    vdf_path.write_text(vdf, encoding="utf-8", newline="\n")

    if m.get("runtime") and m.get("weights") and not m.get("command") and not m.get("commands") and not m.get("entry"):
        pack_file = out_root / f"{m['id']}-{m['version']}.modelpack"
        with zipfile.ZipFile(pack_file, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            zf.writestr("model.json", json.dumps(m, indent=2, ensure_ascii=False) + "\n")
            w_src = _contained(src, m["weights"], "weights")
            zf.write(w_src, arcname=m["weights"])
        print(f"built pure weight pack: {pack_file}")

    print(f"built Workshop staging folder: {out_root}\n  VDF: {vdf_path}\n  Mod folder: {content_mod}")
    return 0


def cmd_upload(args: argparse.Namespace) -> int:
    staged = Path(args.staged_dir).resolve()
    vdf = staged / "workshop.vdf"
    if not vdf.is_file():
        raise SystemExit(f"workshop.vdf not found in {staged} (run 'modelib_pack.py build' first)")
    cmd = [args.steamcmd, "+login", args.user, "+workshop_build_item", str(vdf), "+quit"]
    print("running:", " ".join(cmd))
    res = subprocess.run(cmd)
    if res.returncode == 0:
        print("\nUpload finished! Tip: on your Steam Workshop item page -> 'Add/Edit Required Items', "
              "add Modelib (3848138220) and your Runtime mod (3848566167 or 3848566270) so subscribers get prompted automatically.")
    return res.returncode


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = ap.add_subparsers(dest="sub", required=True)

    p_init = sub.add_parser("init", help="scaffold a new Modelib model mod")
    p_init.add_argument("dir")
    p_init.add_argument("--id", required=True, help="short model id, e.g. alice-silent-onnx")
    p_init.add_argument("--name", required=True, help="display name")
    p_init.add_argument("--author", default="Community")
    p_init.add_argument("--version", default="0.1.0")
    p_init.add_argument("--runtime", default="modelib-onnx", choices=("modelib-onnx", "alphadefect-torch"))
    p_init.add_argument("--weights", default=None, help="optional relative path to .onnx / .pt file")
    p_init.add_argument("--character", default=None, help="comma-separated characters, e.g. SILENT")
    p_init.add_argument("--runtime-workshop-id", default=None)
    p_init.set_defaults(fn=cmd_init)

    p_val = sub.add_parser("validate", help="validate manifest, paths, and dry-run against live visible_state samples")
    p_val.add_argument("dir")
    p_val.add_argument("--require-dry-run", action="store_true", help="fail if numpy/onnxruntime is missing locally")
    p_val.set_defaults(fn=cmd_validate)

    p_bld = sub.add_parser("build", help="assemble Workshop mod folder + workshop.vdf (+ .modelpack if pure weights)")
    p_bld.add_argument("dir")
    p_bld.add_argument("--out", default="dist")
    p_bld.add_argument("--workshop-id", default="0", help="0 to create a new Workshop item, or existing publishedfileid")
    p_bld.set_defaults(fn=cmd_build)

    p_up = sub.add_parser("upload", help="upload a built Workshop folder via steamcmd")
    p_up.add_argument("staged_dir")
    p_up.add_argument("--user", required=True, help="Steam account username")
    p_up.add_argument("--steamcmd", default="steamcmd", help="path to steamcmd executable")
    p_up.set_defaults(fn=cmd_upload)

    args = ap.parse_args()
    return args.fn(args)


if __name__ == "__main__":
    sys.exit(main())
