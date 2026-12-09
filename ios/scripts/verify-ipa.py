"""Verify the final IPA using Xcode's tools. Run on macOS after packaging."""
import plistlib
import re
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path


def run(*args):
    return subprocess.check_output(args, text=True).strip()


def need(condition, message):
    if not condition:
        raise SystemExit(message)


with tempfile.TemporaryDirectory() as tmp, zipfile.ZipFile(sys.argv[1]) as ipa:
    names = ipa.namelist()
    need(len(set(names)) == len(names), "Duplicate IPA entry")
    need(all(name.startswith("Payload/") and ".." not in Path(name).parts for name in names), "Invalid IPA path")
    need(not any((i.external_attr >> 16) & 0o170000 == 0o120000 for i in ipa.infolist()), "IPA contains symlinks")
    need(ipa.testzip() is None, "IPA CRC error")
    # ditto preserves the executable permission and signature files for codesign.
    subprocess.run(["ditto", "-x", "-k", sys.argv[1], tmp], check=True)
    apps = list((Path(tmp).resolve() / "Payload").glob("*.app"))
    need(len(apps) == 1, "Expected one app")
    app, = apps
    need(not any((app / "ui").rglob("terraria-mobile-store.jpg")), "Unqualified store artwork in UI")
    need(not any((app / "ui").rglob("controls-world-preview.png")), "Game preview artwork in UI")
    need((app / "Licenses/LICENSE").is_file(), "Missing distribution license")
    info = plistlib.loads((app / "Info.plist").read_bytes())
    need(info["MinimumOSVersion"] == "15.0" and set(info["UIDeviceFamily"]) == {1, 2}, "Unexpected deployment target")
    libs = app / "Frameworks"
    required = ["libmain", "libSDL2", "libSDL3", "libFNA3D", "libFAudio", "libcoreclr", "libterraria_converter"]
    for name in required:
        need((libs / (name + ".dylib")).is_file(), f"Missing {name}")
    for name in ("ui/index.html", "runtime/bcl/System.Private.CoreLib.dll", "launcher/MobileLauncher.Host.dll",
                 "launcher/MobileLauncher.Ios.dll", "launcher/MobileLauncher.Bootstrap.dll", "qualification.zip",
                 "pocket-desktop-inventory-v1.txt", "pocket-reference-artwork.tsv"):
        need((app / name).stat().st_size > 0, f"Missing {name}")
    exports = run("xcrun", "nm", "-gU", str(libs / "libmain.dylib"))
    for symbol in ("tml_ios_library_inventory_create", "tml_ios_library_inventory_count",
                   "tml_ios_library_inventory_path", "tml_ios_library_inventory_error",
                   "tml_ios_library_inventory_destroy", "tml_ios_remove_preparation_cache",
                   "tml_ios_prune_preparation_caches"):
        need(re.search(r"\b_" + re.escape(symbol) + r"$", exports, re.MULTILINE),
             f"Missing managed preparation export: {symbol}")
    for image in [app / info["CFBundleExecutable"], *sorted(libs.glob("*.dylib"))]:
        need(run("xcrun", "lipo", str(image), "-archs") == "arm64", f"Unexpected architecture in {image.name}")
        platform = run("xcrun", "vtool", "-show-build", str(image))
        need(re.search(r"platform\s+IOS\b", platform), f"Unexpected platform in {image.name}")
        minos = re.search(r"minos\s+([\d.]+)", platform)
        need(minos and tuple(map(int, minos[1].split("."))) <= (15, 0, 0), f"Deployment mismatch in {image.name}")
        for line in run("otool", "-L", str(image)).splitlines()[1:]:
            dep = line.strip().split(" (compatibility version")[0]
            if dep.startswith(("/System/Library/", "/usr/lib/")):
                continue
            if dep.startswith("@rpath/libswift") and Path(dep).name == dep.removeprefix("@rpath/"):
                continue  # Provided by the system Swift runtime on iOS 15+.
            resolved = None
            for prefix, base in [("@rpath/", libs), ("@loader_path/", image.parent), ("@executable_path/", app)]:
                if dep.startswith(prefix):
                    resolved = (base / dep.removeprefix(prefix)).resolve()
                    break
            need(resolved and resolved.is_relative_to(app) and resolved.is_file(), f"{image.name}: unresolved {dep}")
        subprocess.run(["codesign", "--verify", "--strict", str(image)], check=True)
    entitlements = plistlib.loads(subprocess.check_output(["codesign", "-d", "--entitlements", ":-", str(app)], stderr=subprocess.DEVNULL))
    expected = plistlib.loads(Path("ios/app/entitlements.plist").read_bytes())
    need(entitlements == expected, "Signed app entitlements differ from source")
    print(f"Verified {info['CFBundleIdentifier']} build {info['CFBundleVersion']} ({info['TMLCommit']})")
