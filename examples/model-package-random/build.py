"""Assembles the installable package: dist/Modelib.Model.Random/ (copy it into the game's mods/ folder)."""
import shutil
from pathlib import Path

here = Path(__file__).resolve().parent
out = here / "dist" / "Modelib.Model.Random"
if out.exists():
    shutil.rmtree(out)
out.mkdir(parents=True)
for name in ("Modelib.Model.Random.json", "random_model.py"):
    shutil.copy2(here / name, out / name)
shutil.copy2(here.parent.parent / "python" / "modelib_client.py", out / "modelib_client.py")
print(out)
