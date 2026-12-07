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

## Qualification branch — December 8, 2026

The 5a65ee0 build linked both the macOS and iOS converter. The host test passed and the job failed at the argument order for lipo. All four earlier jobs without steps reported runner acquisition failure in their check annotations; converter run #4 reached the source configure step and failed on legacy Vorbis CMake compatibility.

[Apple converter run #6](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47892885681) passed on the Intel runner after correcting the inspection command. It checked iOS arm64, Mach-O platform, symbol and dependency paths. The Linux build, managed host, Cecil tests and React production build also passed locally. Recursive submodule initialization, including MojoShader, succeeded. See [IMPLEMENTATION_MASTER.md](IMPLEMENTATION_MASTER.md) for device and ownership gates and [BUILD_GUIDE.md](BUILD_GUIDE.md) for the candidate workflow.
