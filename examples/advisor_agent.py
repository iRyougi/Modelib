#!/usr/bin/env python3
"""Smallest advisor: answers advice requests that other mods send through ModelibApi.RequestAdvice.

Nothing is played: the player keeps control and a mod (a hint overlay, for example) shows the answer. Replace
advise() with your model; return a candidate index, one score per candidate, and/or a short note.

    python examples/advisor_agent.py
"""
from __future__ import annotations

import random
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "python"))
from modelib_client import ModelibClient  # noqa: E402


def advise(state: dict | None, candidates: list[dict], rng: random.Random) -> tuple[int, list[float], str]:
    scores = [rng.random() for _ in candidates]
    best = max(range(len(candidates)), key=scores.__getitem__)
    return best, scores, f"random pick among {len(candidates)}"


def main() -> int:
    rng = random.Random(0)
    with ModelibClient(timeout=120) as c:
        print("advisor connected:", c.hello(adapter={"id": "none"}, capabilities=["advise", "visible_state"])["granted"])
        while True:
            frame = c.advice_wait(wait_timeout_ms=60000)
            if frame is None:
                continue
            best, scores, note = advise(frame.state, frame.candidates, rng)
            c.advice(frame.header["request_id"], choice=frame.candidates[best], scores=scores, note=note)
            print(f"{frame.header['request_id']}: {frame.kind} -> {frame.candidates[best]['kind']}")


if __name__ == "__main__":
    sys.exit(main())
