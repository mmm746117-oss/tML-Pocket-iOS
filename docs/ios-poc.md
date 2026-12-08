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
3. Tap **Run Runtime & Metal Self-Test**.
4. Verify every stage prints `[PASS]`:
   - `Native bridge` (display pixels + thermal state)
   - `MonoMod IosSystem hook` (`baseline=21 -> hooked=121 -> restored=21`)
   - `SDL2-compat/SDL3 init` (`video=uikit, audio=coreaudio`)
   - `FNA3D loaded` + `FNA3D Metal device created`
   - `FAudio loaded`
5. If **MonoMod** or **CoreCLR** crashes or fails on your iOS version/chip:
   - Re-open the app, switch **`W^X: RWX (0)`** <-> **`W^X: Dual-Map (1)`**, and re-run Self-Test.
   - You can also test **`Interpreter (No JIT)`** to isolate JIT vs. runtime issues.
6. Tap the **Share** icon (top right) or **Copy Logs to Clipboard** and send the full report back!

### Stage 2: Booting tModLoader
1. Supply your legally owned **tModLoader** release and **Terraria `Content`** folder in either of two ways:
   - **In-app:** Tap **Import tModLoader .zip** and **Import Terraria Content .zip**.
   - **Apple Files app:** Open **Files -> On My iPhone -> tML Pocket -> games/** and place:
     - `games/tmodloader/tModLoader.dll` (and its `Libraries/` folder)
     - `games/terraria/Content/Images/` (and the rest of `Content/`)
2. Tap the **Refresh** button (top right) until both show `READY`.
3. Tap **Launch tModLoader**.
4. If it crashes or stalls during load, re-open the app and tap **Share** — the exported report automatically appends the tail of `userdata/dotnet-runtime.log`.

---

## Known Limits
- **A15+ Lossy Metal Texture Compression & Jetsam Fixes:** On Apple A15+ GPUs (`MTLGPUFamilyApple8`), `TML_IOS_COMPRESS_TEXTURES=1` enables lossy Metal compression for sampled 2D RGBA8 textures (`>= 16384` px) with automatic lossless fallback; `ios_coreclr.cpp` auto-enables it when available RAM is `< 2500 MiB` or `TML_IOS_PERF_PRESET`/`TML_PERF_PRESET` is `low-end` / `Low-RAM`. UIKit's `SynchronizationContext` is cleared around tML entry to prevent `Task.Yield()` stalls, `MemoryTracking` desktop `Process` probes are guarded/no-oped, and `Main.mapTarget` chunks are disposed on `clearMap` and shrunk at world edges.
- **Standalone No-JIT Mode (`DOTNET_InterpMode != 0`):** On first launch in interpreter mode, `IosNoJitPatcher` rewrites and caches `tModLoader.dll` (plus `ReLogic.dll` and `MonoMod.RuntimeDetour.dll` if present) under `<cacheRoot>/ios-nojit/<sha256>/` so repeat launches are instant without JIT or MonoMod bootstrap detours. No-JIT mode skips eager `StartForceLoad` reflection scans, converts `ErrorReporting.FatalExit` into recoverable exceptions instead of killing the app, no-ops `FirstChanceExceptionHandler` and unsupported screenshot capture, enables `SDL_TOUCH_MOUSE_EVENTS=1` for direct menu/inventory taps, and attaches a lightweight native UIKit touch controls overlay (left movement stick, right Jump + twin-stick Aim/Use, Hook, Heal, Smart Cursor, hotbar `<`/`>`, `Inv`, `KB`, and a 1-tap `Pad` toggle for controller/KBM users). `MonoModHooks.Add` dispatches to `ManagedHookSlot` for prepared targets and rejects unprepared targets cleanly (allowing tML to disable only that mod), `MonoModHooks.Modify` logs a warning and no-ops, `MonoMod.RuntimeDetour` constructors call `GC.SuppressFinalize` before throwing `PlatformNotSupportedException`, and `ModLoader.Unload` clears active slots. Bundled JIT patches (`MobileLauncher.Patches.dll` / `MobileLauncher.Gameplay.dll`) and mods requiring arbitrary runtime detours or IL edits still require JIT mode.
- Steam/GOG store downloaders and Steam Workshop integration are not yet wired on iOS (supply official tModLoader via the built-in GitHub release downloader or ZIP import, Terraria `Content` via ZIP import / Apple Files, and mods via `.tmod` import / Apple Files).
- Touch controls & performance/fullscreen patches (`MobileLauncher.Patches.dll` / `MobileLauncher.Gameplay.dll`) are bundled automatically when CI fetches official tML compile-only references (JIT mode); UIKit touch controls render procedurally without requiring Android Terraria APK sprite extraction.
- On devices without `com.apple.developer.kernel.increased-memory-limit` (e.g. free Apple ID sideloading), iOS Jetsam may cap RAM around ~1.4–2.5 GB; use **`Perf: Low-RAM`** and **`Scale: 80%` / `65%`** in the **`iOS JIT`** sheet (or Settings -> Managed Memory / Render Resolution) when testing modded setups.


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
