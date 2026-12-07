"""Print shareable format metadata for a user-authorized resource-only folder."""
import argparse
import json
import os
import struct
from collections import Counter
from pathlib import Path


def unity_header(data):
    if not data.startswith(b"UnityFS\0"):
        return None
    if len(data) < 12:
        raise ValueError("Truncated UnityFS version")
    version, = struct.unpack_from(">I", data, 8)
    fields = data[12:].split(b"\0", 2)
    if len(fields) != 3 or len(fields[2]) < 20:
        raise ValueError("Truncated UnityFS header")
    # Only version-like identifiers can enter the shareable report.
    def identifier(raw):
        return raw.decode("ascii") if raw and len(raw) <= 64 and all(
            c in b"0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ._-" for c in raw) else "unknown"
    size, packed, unpacked, flags = struct.unpack_from(">QIII", fields[2])
    return {"format": version, "playerVersion": identifier(fields[0]), "engineVersion": identifier(fields[1]),
            "declaredBytes": size, "blockInfoPackedBytes": packed, "blockInfoBytes": unpacked,
            "blockInfoCompressionId": flags & 63}


def inspect(root, platform, version):
    formats = Counter()
    bundles = []
    streams = []
    entries = 0

    def fail(error):
        raise error

    for folder, dirs, names in os.walk(root, onerror=fail, followlinks=False):
        current = Path(folder)
        entries += len(dirs) + len(names)
        if entries > 100000:
            raise ValueError("Folder exceeds 100,000 entries")
        dirs[:] = [d for d in dirs if not (current / d).is_symlink()]
        for name in names:
            path = current / name
            if path.is_symlink() or not path.is_file():
                continue
            ext = path.suffix.lower()
            recognized = ext if ext in {".assets", ".resource", ".ress", ".unity3d", ".bundle", ".xnb", ".xgs", ".xsb", ".xwb"} else "other"
            formats[recognized] += 1
            size = path.stat().st_size
            if recognized in {".resource", ".ress"}:
                if len(streams) < 100:
                    streams.append({"kind": recognized, "bytes": size})
            if recognized in {".bundle", ".unity3d"} or name == "data.unity3d":
                if len(bundles) >= 100:
                    raise ValueError("Too many candidate bundles")
                with path.open("rb") as stream:
                    header = unity_header(stream.read(512))
                bundles.append({"bytes": size, "header": header, "declaredSizeMatches":
                                header["declaredBytes"] == size if header else None})
    return {"schema": 1, "sourcePlatformReported": platform, "terrariaVersionReported": version,
            "fileTypes": dict(formats), "bundles": bundles, "streamsSample": streams,
            "conversionQualified": False}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--platform", required=True, choices=["ios", "android", "desktop"])
    parser.add_argument("--version", help="Terraria version shown by the owned game", default="unknown")
    args = parser.parse_args()
    if args.folder.is_symlink() or not args.folder.is_dir():
        parser.error("Select an exported resource directory")
    print(json.dumps(inspect(args.folder, args.platform, args.version), indent=2))
