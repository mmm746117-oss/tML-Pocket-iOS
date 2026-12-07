"""Small generated import fixtures shared by host and device qualification."""
from pathlib import Path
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
sample = (root / "stored.zip").read_bytes()
(root / "truncated.zip").write_bytes(sample[:-12])
(root / "checksum.zip").write_bytes(sample.replace(b"tML Pocket", b"TML Pocket"))
