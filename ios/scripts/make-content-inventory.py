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
    image_layout = {row["Path"] + ".xnb": (int(row["Width"]), int(row["Height"]))
                    for row in csv.DictReader(source, delimiter="\t")}
required = {path for path in image_layout.keys() - overlays
            if not re.fullmatch(r"Images/logo_[1-8]\.xnb", path)
            and not (path.startswith("Images/UI/Minimap/") and "/MinimapButton_" in path)}
# The Android reference includes these crossover sounds from Terraria 1.4.5.
# The iOS qualification target is Terraria 1.4.4.9.
later_crossover_sounds = ("sounds/custom/deadcells_", "sounds/custom/pal_")
# These additional sound families are registered in Terraria 1.4.5.8 and absent
# from the pinned 1.4.4.9 SoundID. Some have several numbered variations.
later_custom_sounds = {
    "best_reforge", "eow_dig", "fish_splash", "fuse", "hungry", "instant_thunder",
    "menu_accept", "meteor_shower", "player_death_retro", "player_hit_balloon",
    "player_hit_cat", "player_hit_chicken", "player_hit_chicken_rare", "player_hit_crow",
    "player_hit_default", "player_hit_dog", "player_hit_fairy", "player_hit_frog",
    "player_hit_goat", "player_hit_goblin", "player_hit_retro", "player_hit_turkey",
    "player_hit_undead", "player_hit_vampire", "rainbow_boulder", "rccar", "sizzle",
    "sonar_potion", "statuemimic_jump", "statuemimic_laugh", "statuemimic_scare", "trash_item",
}
# These are the exclusive array bounds in the pinned release's LegacySoundPlayer.
legacy_sound_counts = {"Item": 179, "NPC_Hit": 58, "NPC_Killed": 67}


def uses_baseline_sound(path):
    lower = path.lower()
    if lower.startswith(later_crossover_sounds):
        return False
    if lower.startswith("sounds/custom/"):
        family = re.sub(r"_\d+$", "", Path(lower).stem)
        if family in later_custom_sounds:
            return False
    numbered = re.fullmatch(r"Sounds/(Item|NPC_Hit|NPC_Killed)_(\d+)\.xnb", path)
    return not numbered or int(numbered[2]) < legacy_sound_counts[numbered[1]]


required.update(path for path in metadata["soundsAndFonts"] if uses_baseline_sound(path))
required.update(("TerrariaMusic.xgs", "Sound Bank.xsb", "Wave Bank.xwb"))
if len(required) < 10000 or any(".." in Path(p).parts or Path(p).is_absolute() for p in required):
    raise ValueError("Incomplete or unsafe converter inventory")
Path(sys.argv[1]).write_text("\n".join(sorted(required)) + "\n")
if len(sys.argv) == 3:
    Path(sys.argv[2]).write_text("".join(
        f"{path}\t{image_layout[path][0]}\t{image_layout[path][1]}\n"
        for path in sorted(required & image_layout.keys())
    ))
