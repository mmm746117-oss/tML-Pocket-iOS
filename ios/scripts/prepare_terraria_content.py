#!/usr/bin/env python3
"""Prepare privately owned desktop Terraria Content; never execute a game installer."""
import argparse
import os
from pathlib import Path, PurePosixPath
import shutil
import stat
import subprocess
import tempfile
import zipfile

MAX_WRAPPER_BYTES = 8 * 1024**3


def desktop_header(path):
    try:
        if path.is_symlink() or not path.is_file():
            return False
        with path.open("rb") as stream:
            h = stream.read(10)
        return (len(h) == 10 and h[:3] == b"XNB" and h[4] in (4, 5)
                and int.from_bytes(h[6:10], "little") == path.stat().st_size
                and path.stat().st_size > 10)
    except OSError:
        return False


def content_root(root):
    candidates = []
    for directory, dirs, _ in os.walk(root, followlinks=False):
        p = Path(directory)
        dirs[:] = [d for d in dirs if not (p / d).is_symlink()]
        if p.name.casefold() != "content":
            continue
        images = p / "Images"
        if images.is_dir() and not images.is_symlink() and any(
            desktop_header(f) for f in images.glob("*.xnb")
        ):
            candidates.append(p)
        dirs[:] = []
    if len(candidates) != 1:
        raise ValueError("Expected exactly one Content folder with valid XNB Images; found %d. "
                         "Use a complete, matching desktop Terraria installation." % len(candidates))
    return candidates[0]


def unpack_wrapper(source, target):
    with zipfile.ZipFile(source) as archive:
        selected = []
        seen = set()
        total = 0
        for item in archive.infolist():
            if item.is_dir():
                continue
            name = item.filename.replace("\\", "/")
            parts = PurePosixPath(name).parts
            if not parts or name.startswith("/") or ".." in parts or any(":" in p for p in parts):
                raise ValueError("Unsafe ZIP path")
            if stat.S_ISLNK(item.external_attr >> 16):
                raise ValueError("Symlink in ZIP wrapper")
            suffix = Path(parts[-1]).suffix.lower()
            if suffix not in (".exe", ".bin"):
                continue
            # Only unpack installer components; no executable is ever launched.
            key = parts[-1].casefold()
            if key in seen:
                raise ValueError("Duplicate installer filename")
            seen.add(key)
            total += item.file_size
            if total > MAX_WRAPPER_BYTES:
                raise ValueError("Installer wrapper exceeds 8 GiB safety limit")
            selected.append((item, parts[-1]))
        exes = [name for _, name in selected if name.lower().endswith(".exe")]
        if len(exes) != 1:
            raise ValueError("ZIP must contain exactly one installer EXE")
        for item, name in selected:
            with archive.open(item) as src, (target / name).open("xb") as dst:
                shutil.copyfileobj(src, dst, length=1024 * 1024)
        return target / exes[0]


def extract_installer(exe, target, extractor):
    tool = shutil.which(extractor)
    if not tool:
        raise ValueError("innoextract not found. Install a compatible version, or use an installed Terraria folder.")
    # Do not run the installer. Abort on unknown Inno versions or bad checksums.
    subprocess.run([tool, "--extract", "--test", "--no-extract-unknown",
                    "--exclude-temp", "--output-dir", str(target), "--", str(exe)],
                   check=True)


def write_content(content, output):
    if output.exists():
        raise ValueError("Output already exists; choose another filename")
    output.parent.mkdir(parents=True, exist_ok=True)
    temp = None
    count = 0
    try:
        with tempfile.NamedTemporaryFile(dir=output.parent, prefix=".terraria-", delete=False) as f:
            temp = Path(f.name)
        with zipfile.ZipFile(temp, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=3) as archive:
            for directory, dirs, files in os.walk(content, followlinks=False):
                p = Path(directory)
                dirs[:] = sorted(d for d in dirs if not (p / d).is_symlink())
                for name in sorted(files):
                    path = p / name
                    if path.is_symlink() or not path.is_file():
                        continue
                    if path.suffix.lower() in (".exe", ".dll", ".bat", ".cmd", ".ps1", ".sh", ".dylib", ".so"):
                        continue
                    archive.write(path, "Content/" + path.relative_to(content).as_posix())
                    count += 1
        with zipfile.ZipFile(temp) as archive:
            if archive.testzip() is not None:
                raise ValueError("Output ZIP checksum failure")
        # Publish only a fully written ZIP; never replace an existing output.
        os.link(temp, output)
        return count
    finally:
        if temp is not None:
            temp.unlink(missing_ok=True)


def prepare(source, output, extractor="innoextract"):
    source, output = Path(source).resolve(), Path(output).resolve()
    if output.exists():
        raise ValueError("Output already exists; choose another filename")
    if source.is_dir():
        content = content_root(source)
        if output.is_relative_to(content):
            raise ValueError("Output must be outside Content")
        return write_content(content, output)
    if not source.is_file():
        raise ValueError("Source does not exist")
    with tempfile.TemporaryDirectory(prefix="tml-prepare-") as folder:
        work = Path(folder)
        if source.suffix.lower() == ".zip":
            wrapper = work / "wrapper"
            wrapper.mkdir()
            source = unpack_wrapper(source, wrapper)
        elif source.suffix.lower() != ".exe":
            raise ValueError("Choose a GOG EXE, installer ZIP, or installed desktop Terraria folder")
        target = work / "extracted"
        target.mkdir()
        extract_installer(source, target, extractor)
        return write_content(content_root(target), output)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--innoextract", default="innoextract")
    args = parser.parse_args()
    try:
        count = prepare(args.source, args.output, args.innoextract)
    except (OSError, ValueError, RuntimeError, subprocess.CalledProcessError, zipfile.BadZipFile) as error:
        parser.exit(1, "Preparation failed: %s\n" % error)
    print("Prepared %d Content files: %s" % (count, args.output))
    print("Header preflight passed; exact game version, completeness and gameplay remain unverified.")


if __name__ == "__main__":
    main()
