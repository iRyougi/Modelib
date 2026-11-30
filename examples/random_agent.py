#!/usr/bin/env python3
"""Smallest complete Modelib agent: adapter "none" + visible_state, a seeded random choice among the candidates.

Start the isolated client first (scripts/run_live_windows.ps1 start or scripts/run_live_macos.sh start), then:

    python examples/random_agent.py --seed MYSEED01 --character SILENT

Replace choose() with your model. It receives the visible_state/1 snapshot and the candidate descriptors and returns
an index into the candidates; the agent submits the descriptor itself, so the choice cannot drift onto another
candidate if the order ever differs.
"""
from __future__ import annotations

import argparse
import random
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "python"))
from modelib_client import ModelibClient, load_schema, validate_visible_state  # noqa: E402


def choose(state: dict, candidates: list[dict], rng: random.Random) -> int:
    """Your model goes here. Example: end the turn only when no card can be played."""
    playable = [i for i, c in enumerate(candidates) if c["kind"] != "EndTurn"]
    return rng.choice(playable or list(range(len(candidates))))


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--seed", default="MODELIB1")
    ap.add_argument("--character", default="SILENT")
    ap.add_argument("--ascension", type=int, default=10)
    ap.add_argument("--port", type=int, default=None, help="override bridge port (default: MODELIB_PORT / bridge.json / 8765)")
    ap.add_argument("--policy-seed", type=int, default=0)
    ap.add_argument("--attach", action="store_true", help="take over the run already in progress instead of starting one")
    args = ap.parse_args()

    rng = random.Random(args.policy_seed)
    schema = load_schema()
    with ModelibClient(port=args.port) as c:
        reply = c.hello(adapter={"id": "none"}, capabilities=["visible_state", "attach"])
        print("connected:", reply["protocol"], reply["mode"], "game", reply.get("game_version"), "granted", reply["granted"])
        frame = c.attach() if args.attach else c.reset(seed=args.seed, character=args.character, ascension=args.ascension)
        steps = 0
        while not frame.done:
            problems = validate_visible_state(frame.state, schema, strict=True)
            if problems:
                raise SystemExit(f"visible_state does not match the schema at step {steps}: {problems[:5]}")
            i = choose(frame.state, frame.candidates, rng)
            frame = c.step(descriptor=frame.candidates[i])
            steps += 1
        run = frame.state["run"] if frame.state else {}
        print(f"{frame.kind} after {steps} decisions: act {run.get('act')}, floor {run.get('floor')}, hp {run.get('hp')}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
