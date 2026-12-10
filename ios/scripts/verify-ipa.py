"""Verify the final IPA using Xcode's tools. Run on macOS after packaging."""
import hashlib
import json
import plistlib
import re
import struct
import subprocess
import sys
import tempfile
import uuid
import zipfile
from pathlib import Path


def run(*args):
    return subprocess.check_output(args, text=True).strip()


def need(condition, message):
    if not condition:
        raise SystemExit(message)


def macho_identity(path):
    data = path.read_bytes()
    need(len(data) >= 32 and struct.unpack_from("<I", data)[0] == 0xFEEDFACF,
         "Expected a 64-bit Mach-O: " + str(path))
    offset = 32
    identifier = None
    install_name = None
    for _ in range(struct.unpack_from("<I", data, 16)[0]):
        command, size = struct.unpack_from("<II", data, offset)
        need(size >= 8 and offset + size <= len(data), "Invalid Mach-O load command: " + str(path))
        if command == 0x1B:
            identifier = str(uuid.UUID(bytes=data[offset + 8:offset + 24]))
        elif command == 0xD:
            name_offset = struct.unpack_from("<I", data, offset + 8)[0]
            install_name = data[offset + name_offset:offset + size].split(b"\0", 1)[0].decode()
        offset += size
    return identifier, install_name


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
                 "runtime/interpreter/bcl/System.Private.CoreLib.dll",
                 "pocket-desktop-inventory-v1.txt", "pocket-reference-artwork.tsv"):
        need((app / name).stat().st_size > 0, f"Missing {name}")
    runtime_images = {}
    profiles = {}
    for flavor, native_dir, runtime_dir in (
        ("jit", libs, app / "runtime"),
        ("interpreter", libs / "Interpreter", app / "runtime/interpreter"),
    ):
        manifest = json.loads((runtime_dir / "runtime-profile.json").read_text())
        need(manifest.get("schemaVersion") == 1 and manifest.get("flavor") == flavor,
             "Incorrect runtime profile manifest: " + flavor)
        overlay_kind = manifest.get("jitOverlayKind", "mixed" if flavor == "jit" else None)
        need(overlay_kind in ("mixed", "jit-only") if flavor == "jit" else overlay_kind is None,
             "Invalid JIT overlay kind: " + flavor)
        expected_source = ("JIT-only overlay " if overlay_kind == "jit-only" else "JIT overlay ") if flavor == "jit" else "NuGet interpreter "
        need((runtime_dir / "runtime-source.txt").read_text().strip() ==
             expected_source + manifest["runtimeVersion"], "Incorrect runtime provenance: " + flavor)
        need(bool(manifest.get("jitOverlaySha256")) == (flavor == "jit"),
             "Runtime overlay was applied to the wrong profile: " + flavor)
        native = manifest["native"]
        bcl = manifest["bcl"]
        required_native = {
            "libcoreclr.dylib", "libclrjit.dylib", "libSystem.Native.dylib",
            "libSystem.Globalization.Native.dylib", "libSystem.IO.Compression.Native.dylib",
            "libSystem.Net.Security.Native.dylib", "libSystem.Security.Cryptography.Native.Apple.dylib",
        }
        if overlay_kind == "mixed":
            required_native.add("libclrinterpreter.dylib")
        if overlay_kind == "jit-only":
            need("libclrinterpreter.dylib" not in native and not (native_dir / "libclrinterpreter.dylib").exists(),
                 "JIT-only candidate contains a separate interpreter")
        need(required_native <= set(native), "Incomplete runtime native profile: " + flavor)
        if flavor == "interpreter":
            need(set(native) == {path.name for path in native_dir.glob("*.dylib")},
                 "Unexpected interpreter native file")
            need("libclrinterpreter.dylib" not in native,
                 "The official interpreter profile must use its built-in interpreter")
        need("System.Private.CoreLib.dll" in bcl and len(bcl) > 1,
             "Incomplete runtime BCL profile: " + flavor)
        need(set(bcl) == {path.name for path in (runtime_dir / "bcl").glob("*.dll")},
             "Runtime BCL file set differs from the staged profile: " + flavor)
        for name, expected in bcl.items():
            need(Path(name).name == name and name.endswith(".dll"), "Invalid BCL manifest name")
            need(hashlib.sha256((runtime_dir / "bcl" / name).read_bytes()).hexdigest() == expected,
                 "Runtime BCL hash mismatch: " + flavor + "/" + name)
        for name, expected in native.items():
            need(Path(name).name == name and name.endswith(".dylib"), "Invalid native manifest name")
            image = native_dir / name
            need(image.is_file(), "Missing runtime native file: " + flavor + "/" + name)
            need(macho_identity(image)[0] == expected["uuid"],
                 "Runtime native UUID mismatch: " + flavor + "/" + name)
            runtime_images[image] = native_dir
        coreclr_symbols = run("xcrun", "nm", "-U", str(native_dir / "libcoreclr.dylib"))
        required_symbols = ("_coreclr_initialize", "_coreclr_execute_assembly") + (
            ("_CID_ResolveWorker", "_RhpInitialInterfaceDispatch") if flavor == "interpreter" else ("_VSD_ResolveWorker",)
        )
        for symbol in required_symbols:
            need(re.search(r"\b" + re.escape(symbol) + r"$", coreclr_symbols, re.MULTILINE),
                 "Runtime profile is missing " + symbol + ": " + flavor)
        profiles[flavor] = manifest
        print("Verified " + flavor + " runtime profile: native UUIDs, BCL hashes, and dispatch implementation")
    need(profiles["jit"]["runtimeVersion"] == profiles["interpreter"]["runtimeVersion"] and
         profiles["jit"]["nugetSha512"] == profiles["interpreter"]["nugetSha512"],
         "Runtime profiles use different base packages")
    need(profiles["jit"]["native"]["libcoreclr.dylib"]["uuid"] !=
         profiles["interpreter"]["native"]["libcoreclr.dylib"]["uuid"],
         "Both runtime profiles contain the same CoreCLR")
    need(profiles["jit"]["bcl"]["System.Private.CoreLib.dll"] !=
         profiles["interpreter"]["bcl"]["System.Private.CoreLib.dll"],
         "Both runtime profiles contain the same CoreLib")
    exports = run("xcrun", "nm", "-gU", str(libs / "libmain.dylib"))
    for symbol in ("tml_ios_library_inventory_create", "tml_ios_library_inventory_count",
                   "tml_ios_library_inventory_path", "tml_ios_library_inventory_error",
                   "tml_ios_library_inventory_destroy", "tml_ios_remove_preparation_cache",
                   "tml_ios_prune_preparation_caches"):
        need(re.search(r"\b_" + re.escape(symbol) + r"$", exports, re.MULTILINE),
             f"Missing managed preparation export: {symbol}")
    for symbol in ("tml_ios_set_nojit_touch_scene", "tml_ios_begin_touch_frame", "tml_ios_toggle_keyboard"):
        need(re.search(r"\b_" + re.escape(symbol) + r"$", exports, re.MULTILINE),
             f"Missing native input export: {symbol}")
    sdl_exports = run("xcrun", "nm", "-gU", str(libs / "libSDL3.dylib"))
    for symbol in ("TML_SDL_BeginTouchFrame", "TML_SDL_SendFallbackCharacter", "tml_ios_sdl_text_input_focused",
                   "tml_ios_sdl_set_text_input_focused"):
        need(re.search(r"\b_" + re.escape(symbol) + r"$", sdl_exports, re.MULTILINE),
             f"Missing SDL input implementation: {symbol}")
    print("Verified packaged native touch frame and software keyboard exports")
    for image in [app / info["CFBundleExecutable"], *sorted(libs.rglob("*.dylib"))]:
        need(run("xcrun", "lipo", str(image), "-archs") == "arm64", f"Unexpected architecture in {image.name}")
        platform = run("xcrun", "vtool", "-show-build", str(image))
        need(re.search(r"platform\s+IOS\b", platform), f"Unexpected platform in {image.name}")
        minos = re.search(r"minos\s+([\d.]+)", platform)
        need(minos and tuple(map(int, minos[1].split("."))) <= (15, 0, 0), f"Deployment mismatch in {image.name}")
        _, install_name = macho_identity(image)
        if image.suffix == ".dylib":
            need(install_name == "@rpath/" + image.relative_to(libs).as_posix(),
                 "Unexpected install name in " + str(image.relative_to(app)))
        for line in run("otool", "-L", str(image)).splitlines()[1:]:
            dep = line.strip().split(" (compatibility version")[0]
            if dep == install_name:
                continue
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
            if image in runtime_images:
                need(dep.startswith("@loader_path/") and resolved.parent == runtime_images[image],
                     "Runtime dependency crosses profile directories: " + str(image.relative_to(app)) + " -> " + dep)
        subprocess.run(["codesign", "--verify", "--strict", str(image)], check=True)
    entitlements = plistlib.loads(subprocess.check_output(["codesign", "-d", "--entitlements", ":-", str(app)], stderr=subprocess.DEVNULL))
    expected = plistlib.loads(Path("ios/app/entitlements.plist").read_bytes())
    need(entitlements == expected, "Signed app entitlements differ from source")
    print(f"Verified {info['CFBundleIdentifier']} build {info['CFBundleVersion']} ({info['TMLCommit']})")
