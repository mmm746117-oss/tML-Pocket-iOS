"""Compare resource bytes in two local Content directories. Exit 0 for an exact resource match."""
import argparse
import json
import os
import sys
from collections import Counter
from pathlib import Path

EXTENSIONS = {".xnb", ".xgs", ".xwb", ".xsb"}
CHUNK_BYTES = 1024 * 1024


def resource_files(root):
    if root.is_symlink() or not root.is_dir():
        raise ValueError("Select a regular Content directory")
    inventory = {}
    entries = 0

    def fail(error):
        raise error

    for folder, dirs, names in os.walk(root, followlinks=False, onerror=fail):
        entries += len(dirs) + len(names)
        if entries > 100000:
            raise ValueError("Directory exceeds the entry limit")
        for name in dirs + names:
            path = Path(folder) / name
            if path.is_symlink():
                raise ValueError("Directory contains symbolic links")
        for name in names:
            path = Path(folder) / name
            if path.suffix.lower() in EXTENSIONS:
                if not path.is_file():
                    raise ValueError("Directory contains a nonregular resource")
                inventory[path.relative_to(root).as_posix()] = path
    return inventory


def equal_bytes(left, right):
    if left.stat().st_size != right.stat().st_size:
        return False
    with left.open("rb") as a, right.open("rb") as b:
        while True:
            chunk = a.read(CHUNK_BYTES)
            if chunk != b.read(CHUNK_BYTES):
                return False
            if not chunk:
                return True


def prepared_mobile_files(root, expected):
    if root.is_symlink() or not root.is_dir():
        raise ValueError("Select a regular TerrariaMobile preparation directory")
    sounds = {}
    for name in expected:
        if name.startswith("Sounds/"):
            key = name.lower()
            if key in sounds:
                raise ValueError(f"Ambiguous desktop sound name: {name}")
            sounds[key] = name

    inventory = {}
    for folder in ("artwork", "sound-effects", "music"):
        source = root / folder
        if not source.exists() and not source.is_symlink():
            continue
        for name, path in resource_files(source).items():
            if folder == "sound-effects":
                name = "Sounds/" + name
                name = sounds.get(name.lower(), name)
            if name in inventory:
                raise ValueError(f"Multiple mobile files map to {name}")
            inventory[name] = path
    return inventory


def compare(reference, candidate, *, prepared_mobile=False):
    expected = resource_files(reference)
    if not expected:
        raise ValueError("Reference contains no XNB or XACT resources")
    actual = prepared_mobile_files(candidate, expected) if prepared_mobile else resource_files(candidate)
    counts = Counter()
    differences = []
    for name in sorted(expected.keys() | actual.keys()):
        if name not in actual:
            status = "missing"
        elif name not in expected:
            status = "extra"
        elif not equal_bytes(expected[name], actual[name]):
            status = "differentBytes"
        else:
            status = "identical"
        counts[status] += 1
        if status != "identical":
            differences.append({"resource": name, "status": status})
    return {"schema": 1, "comparison": "XNB and XACT file bytes", "exactMatch": not differences,
            "referenceFiles": len(expected), "candidateFiles": len(actual),
            "counts": dict(counts), "differences": differences}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reference", type=Path, help="Owned matching desktop Content directory")
    parser.add_argument("candidate", type=Path, help="Exported or converted Content directory")
    parser.add_argument("--prepared-mobile", action="store_true",
                        help="Compare the launcher's TerrariaMobile preparation directory directly")
    args = parser.parse_args()
    try:
        report = compare(args.reference, args.candidate, prepared_mobile=args.prepared_mobile)
    except (ValueError, OSError) as error:
        parser.exit(2, str(error) + "\n")
    print(json.dumps(report, indent=2))
    sys.exit(0 if report["exactMatch"] else 1)
