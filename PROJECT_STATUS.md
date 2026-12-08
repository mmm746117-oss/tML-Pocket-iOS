# iPad tModLoader qualification

## Phase 1 — safe import and runtime baseline

- Upstream already provides a native document picker, staged desktop Content ZIP import, official tModLoader release download, and a native CoreCLR/Metal/MonoMod self-test. See [iOS documentation](docs/ios-poc.md).
- Installed App Store package inspection and native mobile conversion are unavailable. Do not attempt to bypass the iOS sandbox, store ownership, or DRM.
- The iOS mobile card now explains this limitation and exposes a picker for already converted, authorized Content ZIPs only. A minimal XNB image-header preflight rejects obvious incompatible imports before replacing existing content. This is not a full manifest, provenance, or gameplay validation.
- Host regression tests are run by the IPA build script; CI and device results remain pending.

## Phase 2 — converter feasibility (not implemented)

The Android converter depends on a Unity bundle and resource stream, a version-specific inventory/texture layout, XACT metadata, target tML effects, generated UI textures, and Android-specific extraction/JNI/build glue. Its native converter core may be portable but the iOS game resource layout and authorized access are unverified. First obtain a user-authorized resource-only fixture or its non-proprietary format metadata, then establish format/profile compatibility, port the native library separately from Android JNI, and qualify output against a matching reference. Never commit or distribute game assets.

## Device gate (no game files needed)

Open the iOS JIT sheet, run Runtime & Metal Self-Test, export the report with device, RAM and JIT mode. Try the supported No-JIT mode separately if JIT is inactive. After runtime qualification and compatible authorized assets, test vanilla launch, world creation, save/reload, then small mods and Calamity. No claim of a successful gameplay launch yet.

## Phase 2A — isolated Apple converter qualification

The converter's C++ implementation is shared with Android; the Apple target omits JNI and the ELF-only linker flag. An independent CMake project compiles and links the core on macOS and arm64 iOS using the existing pinned dependency definitions. The macOS executable tests synthetic ADPCM, LZX, XNB output and fail-closed behavior for missing conversion profiles. The iOS gate checks the resulting Mach-O architecture, platform and exported test entry point; it does not execute iOS code.

Run the workflow **Qualify Apple Mobile Converter**, or on a Mac run `bash ios/scripts/qualify-converter.sh`. No game assets are required. This is deliberately separate from the IPA build until the gate passes. Compilation, host execution and real device behavior are unverified until actual results arrive. Profile compatibility and authorized game asset acquisition are separate blockers.

## CI runner incident — December 8, 2026

Qualification runs #2 and #3 failed before runner acquisition; GitHub reported hosted macOS ARM64 capacity constraints. The qualification workflow now defaults to macos-15-intel, with alternate Intel/ARM64 labels selectable on manual dispatch. The script still cross-compiles for iOS arm64 and checks Mach-O architecture and platform. Intel host smoke tests do not replace physical iOS execution. No source compilation outcome has yet been established.

## CI run #4 — legacy CMake dependency

The Intel runner started successfully; CMake configuration failed at libvorbis's legacy minimum CMake policy. Qualification CI now pins CMake 3.31.6 in an isolated Python environment for both the host and iOS builds. No dependency source or target architecture changes. This addresses the observed configuration error; subsequent compilation and device compatibility remain unverified.


## External file intake

The iOS Games cards accept user-selected external files (including IPA, EXE and companion BIN files) through a separate multi-select Files picker. Files are copied as data into a unique Documents/Imports directory; they are not installed or executed, and the existing desktop Content import, preflight and store ownership rules are unchanged. Native conversion and Windows installer extraction remain unimplemented. Build and device testing pending.

## iOS import interaction regression follow-up

Restored three-row edition cards; existing iOS import buttons now route selected files by extension. A single ZIP or supported Linux SH still enters validated desktop import; other files and multi-file batches are stored without installation. Picker requests have a longer timeout, detect an abandoned picker, and reject attempts to present over another native sheet. Success messages distinguish storage from installation. Actual iPad interaction and compilation need verification.


## Host-side GOG preparation milestone

Added a private, local Python utility that uses the installed innoextract CLI to unpack a legitimately obtained Windows offline installer (EXE or ZIP wrapper with companion BINs), or package an existing desktop installation. It outputs an atomic Content ZIP after minimal XNB image validation. Native diagnostics now handle multi-file selection and distinguish storage from extraction. Synthetic Python tests are added to the existing host content-import gate. No native iOS Inno extraction, IPA conversion, real installer verification or gameplay qualification is claimed.
