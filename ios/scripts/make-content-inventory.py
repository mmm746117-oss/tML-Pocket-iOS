"""Generate a portable baseline from the converter's existing public path metadata."""
import csv
import json
import re
import sys
from pathlib import Path

raw = Path(__file__).resolve().parents[2] / "android/app/src/main/res/raw"
metadata = json.loads((raw / "pe_conversion_inventory.json").read_text())
overlays = set(metadata["tmlTextures"]) | set(metadata["uiTextures"])
with (raw / "pe_texture_layout.tsv").open(encoding="utf-8-sig") as source:
    images = {row["Path"] + ".xnb" for row in csv.DictReader(source, delimiter="\t")}
required = {path for path in images - overlays
            if not re.fullmatch(r"Images/logo_[1-8]\.xnb", path)
            and not (path.startswith("Images/UI/Minimap/") and "/MinimapButton_" in path)}
required.update(metadata["soundsAndFonts"])
required.update(("TerrariaMusic.xgs", "Sound Bank.xsb", "Wave Bank.xwb"))
if len(required) < 10000 or any(".." in Path(p).parts or Path(p).is_absolute() for p in required):
    raise ValueError("Incomplete or unsafe converter inventory")
Path(sys.argv[1]).write_text("\n".join(sorted(required)) + "\n")
