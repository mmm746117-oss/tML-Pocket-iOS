"""Small generated import fixtures shared by host and device qualification."""
from pathlib import Path
import plistlib
import sys
import zipfile

root = Path(sys.argv[1])
root.mkdir(parents=True, exist_ok=True)
for name, method in [("stored", zipfile.ZIP_STORED), ("deflated", zipfile.ZIP_DEFLATED)]:
    with zipfile.ZipFile(root / f"{name}.zip", "w", compression=method) as archive:
        archive.writestr("probe.txt", b"tML Pocket")
        archive.writestr("empty.txt", b"")
with zipfile.ZipFile(root / "filtered.zip", "w") as archive:
    archive.writestr("game/Content/Images/Item_1.xnb", bytes.fromhex("584e427705000b00000000"))
    archive.writestr("game/Content/extra.exe", b"synthetic non-resource")
    archive.writestr("game/Terraria.exe", b"synthetic executable bytes")
    archive.writestr("other/Terraria.exe", b"wrong installation")
    archive.writestr("game/helper.exe", b"unrelated executable")
with zipfile.ZipFile(root / "content-casing.zip", "w", compression=zipfile.ZIP_DEFLATED) as archive:
    prefix = "Desktop/Terraria 1.4.4.9/"
    for name in ["TIles_650", "gore_240", "projectile_179", "projectile_618"]:
        archive.writestr(prefix + "Content/Images/" + name + ".xnb", bytes.fromhex("584e427705000b00000000"))
    archive.writestr(prefix + "Terraria.exe", b"synthetic executable bytes")
sample = (root / "stored.zip").read_bytes()
(root / "truncated.zip").write_bytes(sample[:-12])
(root / "checksum.zip").write_bytes(sample.replace(b"tML Pocket", b"TML Pocket"))

for variant in ["complete", "missing", "other-build"]:
    prefix = "Payload/Terraria.app/"
    info = {"CFBundleIdentifier": "com.505games.terraria", "CFBundleShortVersionString": "4.4.9",
            "CFBundleVersion": "100994" if variant == "other-build" else "100993"}
    with zipfile.ZipFile(root / f"mobile-{variant}.ipa", "w", compression=zipfile.ZIP_DEFLATED) as archive:
        archive.writestr(prefix + "Info.plist", plistlib.dumps(info))
        archive.writestr(prefix + "Data/data.unity3d", b"synthetic archive")
        if variant != "missing":
            archive.writestr(prefix + "Data/resources.resource", b"synthetic audio stream")
        archive.writestr(prefix + "Terraria", b"synthetic executable entry to ignore")
