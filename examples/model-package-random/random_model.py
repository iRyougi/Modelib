"""Template model package runner: plays the run the player starts, with random choices.

Modelib starts this program (see "modelib_model" in Modelib.Model.Random.json) and passes the port in MODELIB_PORT. Replace choose() with your
model; for an advice model use run_advise_loop and set "role": "advise" in the manifest's "modelib_model".
"""
import random

from modelib_client import Frame, run_play_loop  # copied next to this file by build.py

rng = random.Random()


def choose(frame: Frame) -> int:
    return rng.randrange(len(frame.candidates))


if __name__ == "__main__":
    run_play_loop(choose)
