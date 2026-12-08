# tML Pocket iOS (Milestone 2)

This is the iOS (`arm64`, iOS 15+) port of **tML Pocket Launcher** for running **tModLoader** on iPhone and iPad using:

- **.NET 11.0.0 CoreCLR (`ios-arm64`)** (`libcoreclr.dylib` + `libclrjit.dylib` RyuJIT, plus true standalone on-device No-JIT interpreter mode via `Mono.Cecil` pre-patching)
- **MonoMod 1.4 (`IosSystem`)** backed by signed W^X-safe native helpers in `libmain.dylib` (no `/tmp` dylib drops)
- **SDL3 + `sdl2-compat` + FNA3D (native Metal via SDL_GPU + MojoShader MSL, with opt-in A15+ lossy Metal texture compression & UIKit keyboard responder fix) + FAudio (CoreAudio)**
- **Full React `ui/launcher` in `WKWebView`** bridged to `window.LauncherNative` (official GitHub tModLoader release downloader, mod & modpack manager, built-in patch toggles, local file browser, settings) + floating **`iOS JIT ●/○`** pill opening the native Diagnostics, Self-Test, Document Picker ZIP/`.tmod` importer, and 1-tap log export sheet

---

## 1. Building the `.ipa` on GitHub Actions (No Mac Required)

1. Push the branch containing `ios/`, `managed/MobileLauncher.Ios/`, and `.github/workflows/ios-build.yml` to GitHub.
2. Open **Actions -> Build iOS PoC IPA -> Run workflow**.
3. Wait for the `macos-15` job to finish (~6–10 minutes on first run; faster once the `.NET 11.0.0` runtime cache warms).
4. Download the **`tMLPocket-ios-poc-ipa`** artifact and unzip it to get **`tMLPocket-ios-unsigned.ipa`**.

---

## 2. Sideloading & Enabling JIT (Friend Testing Instructions)

### Option A: SideStore / AltStore + StikDebug (Recommended for stock iOS 17–26)
1. Sideload `tMLPocket-ios-unsigned.ipa` using **SideStore**, **AltStore**, or **LiveContainer**.
2. Install **StikDebug** (or **StikJIT**) + **LocalDevVPN** with your device's `.mobiledevicepairing` file.
3. Turn on LocalDevVPN, open **StikDebug**, and launch **tML Pocket** with JIT attached.
4. Confirm the top banner inside tML Pocket turns green: **`JIT: ACTIVE (CS_DEBUGGED)`**.

### Option B: TrollStore / Jailbreak
1. Install `tMLPocket-ios-unsigned.ipa` directly in TrollStore (the ad-hoc bundle already includes `get-task-allow` and `com.apple.developer.kernel.increased-memory-limit`).
2. Enable JIT for `tML Pocket` (or launch via TrollStore JIT enabler).

---

## 3. Two-Stage Test Checklist (Send Logs Back!)

### Stage 1: Runtime & Metal Self-Test (No Game Files Needed)
1. Launch **tML Pocket** with JIT enabled.
2. Note the **RAM Budget** line (e.g. `Available / Physical GB`) and confirm `JIT: ACTIVE`.
3. Tap **Run All Tests**, then save the JSON report. A skipped native hook in the default Cecil mode is recorded separately. Metal device creation and FAudio engine creation each have their own result.
4. Follow the [qualification build guide](../BUILD_GUIDE.md) for the selected tML release, resource import and LiveContainer settings. Use the [device test matrix](../TEST_MATRIX.md) to record world interaction and save persistence.

## Known limits

The ownership and raw iOS conversion gates are open. The [version matrix](../COMPATIBILITY.md) identifies the candidate configuration. See [platform limitations](../PLATFORM_LIMITATIONS.md) for runtime hooks and [known issues](../KNOWN_ISSUES.md) for troubleshooting.
## GOG Windows offline installer preparation (local computer)

This is a host-side extraction utility, not an on-device Windows installer runtime. On a trusted Windows, Linux or macOS computer, install Python 3 and a compatible version of [innoextract](https://constexpr.org/innoextract/), then run from the repository root:

```sh
python3 ios/scripts/prepare_terraria_content.py "/path/to/setup_terraria.exe" Terraria-Content.zip
```

Keep all companion BIN files alongside the EXE. A ZIP containing a single setup EXE and its companion BIN files is also supported; the utility extracts only those files before invoking innoextract. Unknown Inno Setup versions and checksum failures are rejected. If your installer is newer than the extractor supports, install your purchased game normally on Windows and use the installed directory instead:

```sh
python3 ios/scripts/prepare_terraria_content.py "/path/to/Terraria" Terraria-Content.zip
```

Transfer the generated ZIP privately to your iPad, then use Games > GOG > Import EXE / SH / ZIP. Only desktop Content files are included; the utility neither executes the installer nor uploads game files. It checks XNB image headers, not the exact Terraria version or complete tModLoader asset requirements. Use the Terraria version required by your installed tML release (the original project qualified 1.4.4.9). Raw IPA conversion and native iOS Inno Setup extraction remain separate unfinished work.
