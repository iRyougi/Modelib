"""Template model package runner: plays the runs it is asked to play, with random choices.

Modelib starts this program (see "modelib_model" in Modelib.Model.Random.json) and passes the port in MODELIB_PORT. Replace choose() with your
model; to also give advice, pass advise= and add "advise" to "roles" in the manifest's "modelib_model".
"""
import random

from modelib_client import Frame, run_model  # copied next to this file by build.py

rng = random.Random()


def choose(frame: Frame) -> int:
    return rng.randrange(len(frame.candidates))


if __name__ == "__main__":
    run_model(choose=choose)
