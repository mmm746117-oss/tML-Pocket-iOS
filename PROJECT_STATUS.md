# iPad tModLoader qualification

The target is sustained local Calamity gameplay on an iPad Air 5. No physical world session, Calamity load, save/reload or performance measurement has been recorded. Begin device testing with [the batched checklist](TEST_MATRIX.md).

## Build 34 interpreter runtime profile follow-up

The next device report confirms progress beyond the earlier formatting site: native inventory, companion discovery, source hashing and the tModLoader assembly read completed. Preparation reached 25% and `game-prepare-tml-patch`, then signal 10 was recorded in `Mono.Collections.Generic.Collection<T>..ctor` during `MetadataReader.ReadAssemblyReferences`, reached by the first `TryGetMethod`/`ModuleDefinition.GetType`. The exact shipped Cecil MVID and method token identify the `ICollection<T>` constructor, which calls array interface Count/CopyTo and allocates a generic array. No tModLoader rewrite or game entry had completed. The report does not identify which instruction failed, and interpreter frame addresses cannot supply the missing native-image mapping.

The old runtime fetch always overlaid the official interpreter runtime with a Release build configured with `dynamiccodecompiled=true`, even for `InterpMode=3`. At the pinned runtime commit, that build retains ARM64 dynamic-helper generation and virtual stub dispatch, while its cached interface dispatch implementation is compiled out. `DOTNET_UseCachedInterfaceDispatch=1` cannot enable it in that Release binary. Interpreting managed IL therefore does not turn the JIT-capable runtime into the interpreter-only build. This is a broader runtime configuration concern shared by the formatting and collection paths, not proof of the exact faulting helper. Sources: [feature selection](https://github.com/dotnet/runtime/blob/deae2e32bf0e018e09d64597b7c59b62b73bb3ce/src/coreclr/clrfeatures.cmake), [ARM64 dynamic helpers](https://github.com/dotnet/runtime/blob/deae2e32bf0e018e09d64597b7c59b62b73bb3ce/src/coreclr/vm/arm64/stubs.cpp), and [interpreter frame context](https://github.com/dotnet/runtime/blob/deae2e32bf0e018e09d64597b7c59b62b73bb3ce/src/coreclr/vm/frames.cpp).

The next candidate packages two complete profiles. No-JIT selects the unchanged, checksum-pinned official NuGet native runtime and matching BCL under `Frameworks/Interpreter` and `runtime/interpreter/bcl`; explicit JIT retains the existing overlay at the original paths. Selection occurs before runtime support libraries load. A missing profile or load failure cannot fall back across profiles, and a partially attempted startup requires a fresh guest process. Native search paths, the CoreLib contract and managed runtime-library resolution all use the selected profile. Interpreter diagnostics no longer probe/load the separate JIT library. Logs identify the selected flavor, and the managed startup check rejects an interpreter profile reporting dynamic code compilation.

Packaging creates per-profile manifests with source archive digests, native Mach-O UUIDs and all BCL hashes. The final IPA verifier checks those identities, hosting/dispatch exports, distinct CoreCLR/CoreLib pairs, nested dependency containment, install names, architecture/platform and signatures. The untouched official profile has 7 native and 181 BCL files; the JIT profile has 8 native and 181 BCL files. Staging rejects an incomplete overlay and clears stale files before rebuilding either profile.

New compatibility probes exercise constrained character formatting, generic array allocation, interface Count/CopyTo for reference and value arrays, and actual deferred Cecil metadata reads. Individual begin/end markers distinguish operations if native execution fails. They run in the existing system-test button and automatically before cold game patching; repeated UI messages are suppressed while every native checkpoint is retained. The original handler-free launcher guard remains intact.

Local validation passed native profile selection/failure-isolation and existing launch-handoff tests, the new compatibility assertions, synthetic patcher/recovery tests, and real Bootstrap preparation against nested and official packages. The official package still receives 56 patches, reuses its cache and retains its source and installation verifier. Both staged runtime profiles were compared against the pinned archives. Host tests and package inspection do not execute the affected iOS interpreter; Apple packaging and a fresh iPad launch remain separate gates.

## Build 33 interpreter formatting crash follow-up

The new device log confirms `game-prepare-library-inventory-ready`, then reaches patcher invocation. Its embedded CoreCLR report records signal 10 and the managed stack `DefaultInterpolatedStringHandler.AppendFormatted` → `IosPreparationFiles.LibraryFiles` → `IosNoJitPatcher.PrepareCachedAssemblies`. The only interpolation in that helper builds the reference-directory marker from two `Path.DirectorySeparatorChar` values. Local Release IL confirms two `AppendFormatted<System.Char>` calls at that site, with the same method token reported by the device. The report's top native frame is unsymbolized and all reported managed IL offsets are zero; it does not identify which append or native instruction failed. The later successful system-test session does not enter this game-preparation path.

The next candidate replaces interpolation throughout the three launcher assemblies (Host, Bootstrap and Ios) with ordinary string concatenation and explicit conversions. This covers the failing reference-directory marker, the same character-formatting pattern in dependency priority checks, and later staging names, hook identifiers, logging and error paths. Existing GUID, numeric, hexadecimal, null and culture behavior is preserved. Language-version changes are not used: the installed compiler still emits the handler for the failing expression with both C# 9 and C# 14.

The preparation integration test now checks the compiled assemblies for any reference to `DefaultInterpolatedStringHandler`. The Apple workflow repeats this check on the exact three DLLs inside the final IPA before upload. The existing nested-package and official-release tests exercise dependency filtering, fresh preparation, cached preparation, verifier preservation and source immutability. Native inventory/cache behavior and the patch transformations remain unchanged. These checks eliminate the identified launcher call path; the bundled runtime, imported game assemblies and gameplay still require device verification.

Local validation passed with no build warnings: the compiled launcher check, synthetic iOS patcher and recovery tests, all seven dependency-resolver regressions, and native-backed preparation of both the nested synthetic package and official v2025.12.3.0 package. The official package received 56 patches and reused its cache on the next pass. The new IPA check accepted a fixture containing the rebuilt launcher DLLs and rejected the same fixture when only its Ios DLL was replaced with the pre-fix build; a separate directory check also rejected the pre-fix launcher. Apple packaging and an iPad launch remain the next gates.

## Build 32 native library discovery follow-up

The user reports that Build 32 stayed at “Finding game support libraries… (0%)” and then exited. Its current launch log passes support-assembly reuse, patcher type/method lookup, callback construction and patcher invocation. The final checkpoint is `game-prepare-companions-relogic`; the managed progress message was also written. Hashing and Cecil reads or writes have not begun. The next lookup checks a few direct paths and recursively searches the imported `Libraries` tree for `ReLogic.dll`. The trace narrows the interval but does not identify a specific native fault, watchdog termination or memory limit. A separately supplied daily analytics summary predates this attempt and cannot establish its termination reason.

The next candidate captures the package's DLL inventory once through native filesystem code on the preparation worker. The managed patcher uses that snapshot for companion lookup and Cecil search directories; game dependency resolution retains the same snapshot for subsequent loading. Native traversal has explicit limits, skips reference directories and symlinks, returns errors separately from an empty tree, and produces deterministic ordering. Direct-location and exact-version resolution priorities remain intact, including PE-metadata rejection of reference assemblies. iOS callers require the snapshot instead of silently returning to managed recursive enumeration.

Preparation-cache replacement, staging cleanup and old-cache pruning also use native operations on iOS. Their scope is restricted to recognized cache/staging names under the supplied cache root. The patch transforms and cache identity remain unchanged. Text diagnostics now include a bounded copy of the latest available CoreCLR crash report, labeled with its timestamp and the possibility that it describes an earlier launch; Share Logs still attaches the complete report when available. No additional signal handler is installed.

Local validation passed the native inventory/cleanup tests, the synthetic patcher suite, seven resolver regressions, and the real preparation adapter linked to the production native implementation. The nested synthetic package received 10 patches and the official v2025.12.3.0 package received 56; both reused their cache on a second pass, retained the installation verifier and imported source, and loaded no imported assemblies into the runtime. Coverage includes native errors, nested ReLogic, a randomly named external dependency, UTF-8/newline paths, reference exclusion, and cleanup boundaries. The final IPA verifier also requires all native inventory/cache exports. Apple compilation and device behavior remain separate gates: tModLoader and mods may use runtime filesystem APIs later, and this bootstrap change does not qualify the entire interpreter or gameplay.

## Build 31 support-assembly handoff follow-up

The Build 31 device launch log confirms successful CoreCLR initialization, entry on the preparation worker, and validation of the selected game paths. Its last checkpoint is `game-prepare-support-assembly`; it does not reach `game-prepare-resolve-patcher`. No Cecil discovery, hashing, reading or patching is recorded in this attempt. The intervening code rediscovered the support assembly by enumerating loaded assemblies and reading their names, checked the compatibility directory, and initialized an optional stopwatch. The trace cannot identify which operation stalled or establish a specific runtime bug.

The next candidate passes the exact `MobileLauncher.Ios` assembly already loaded and initialized by the host through the prepared-session handoff to the bootstrap. It removes that redundant global assembly lookup and stopwatch startup, and records separate boundaries around compatibility-path lookup, patcher type/method resolution and callback construction. Companion preloading also requests only the needed assembly name: the runtime can reuse an existing identity, or the installed resolver supplies its prepared copy. Loading a second patched path directly could conflict with an already loaded identity.

Local validation passed the managed host build with no warnings, exact support-handle forwarding and failed-handoff recovery, and a new integration suite through the actual bootstrap reflection adapter and progress callback. Both a synthetic package and the checksum-verified official v2025.12.3.0 package completed cold and cached preparation on a worker. The official package received 56 patches; its installation-verifier instructions and imported source stayed unchanged. The test records real native checkpoint calls through a small host shim and confirms that preparation does not load game assemblies. Targeted companion resolution passed both already-loaded and new-override cases. Linux CI now runs this integration suite; the Apple build also runs it against the official release package.

These host results do not reproduce the iOS interpreter or prove the device stall is resolved. The next device launch must pass `game-prepare-resolve-patcher`, complete preparation, and reach game entry. World rendering, persistence and Calamity remain open gates.

## Build 30 launch preparation follow-up

The submitted iPadOS 26.6 launch log records successful CoreCLR initialization (`hr=0x00000000`, `host=1`), managed entry, and validation of the selected game paths. Its last checkpoint is `game-prepare-cecil`. The screenshot still says “Initializing CoreCLR” because the launch callback immediately entered synchronous assembly preparation on UIKit before the changed label could repaint. The log alone does not establish how long preparation ran or which Cecil operation stopped making progress. Older missing-package exceptions belong to earlier sessions.

The next candidate separates cold runtime initialization, game preparation, and game entry. Cold CoreCLR stays on UIKit. A dedicated worker with an 8 MiB native stack performs companion discovery, hashing, Cecil reads/patches/writes, and cache publication. It reports each phase to the visible overlay and durable launch log. The following UIKit invocation consumes the matching prepared session once without repeating preparation; graphics and game entry stay on UIKit. Errors reach the launcher with the underlying managed message. Runtime settings and package operations remain locked through the handoff.

Dependency resolution now checks exact direct candidates first and inspects PE metadata only for requested candidates. It no longer loads every DLL while building the library index. Exact-version and patched-library preference remain covered by regression tests. Cecil explicitly searches the runtime BCL directory, and a cache with a missing expected companion is rebuilt.

Local .NET 10 validation passed the managed host build without warnings, synthetic hook/patch/cache failure-recovery tests, five resolver regression groups, and the one-use preparation handoff tests. A native harness exercising the production host passed worker/main-thread restrictions, argument forwarding, runtime exclusion, execution-mode matching, managed failure reporting, and reentrant error callbacks. The checksum-verified official v2025.12.3.0 package prepared successfully with 56 patches; its installation-verifier instructions were unchanged and the second preparation reused the cache. Apple compilation, final IPA verification, and a device launch are separate gates. A device launch must confirm that the worker completes and reaches `game-invoke-entry`; no world or Calamity compatibility result is implied.

## Verified off device

- Linux and macOS ran synthetic tests against the shared converter. The Apple job also linked its arm64 iOS library and inspected the Mach-O platform, symbols and dependencies. [Linux run](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47895758216) · [Apple run](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47895757984)
- The managed launcher prepared the official v2025.12.3.0 assembly for the 1.4.4 line. Its release test compares the original and prepared installation-verifier instructions and tests reuse of the prepared assembly. The release targets Terraria 1.4.4.9. See [version evidence](COMPATIBILITY.md).
- The importer stages selected folders or resource archives, checks 14,263 expected XNB/XACT paths and headers, and publishes a successful import with a same-volume directory swap. Both launch entry points repeat the inventory and mod-dependency checks. Actual asset contents and ownership need independent validation.

## Open gates

1. Build 18 completed **Run All Tests** in No-JIT mode on the iPad Air 5. The JIT execution probe and native detour probe still need a separate fresh process with working JIT.
2. Establish a supported installation-verification path for the owned edition. The upstream desktop verifier has no qualified iOS path. Earlier code that forced a GOG result on iOS was removed.
3. Complete the Build 993 profile beyond the sound-effect importer. Compare converted resources with an owned matching desktop inventory, then exercise rendering, fonts, shaders and music.
4. Verify vanilla world interaction and persistence before qualifying gameplay mods, Calamity or performance. [Test matrix](TEST_MATRIX.md) · [Known issues](KNOWN_ISSUES.md)

## Build history

| Incident | Observed result |
| --- | --- |
| Four early Apple jobs with no steps | Runner acquisition failure. The workflow offers alternate macOS runners. |
| Apple converter run 4 | The Intel runner started. Vorbis configuration failed against the newer CMake policy. The workflow pins CMake 3.31.6. |
| Apple converter run 5 | macOS host tests passed and the iOS library linked. The lipo inspection used the wrong argument order. |
| [Apple converter run 6](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47892885681) | Host and iOS cross-link checks passed after the lipo correction. |
| [IPA run 2](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47895935024) | The unsigned distribution candidate was built and ad-hoc signed. The verifier compared a lexical macOS temporary path with its resolved /private/var path and rejected a bundled dependency. |
| [IPA run 3](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47947666519) | Portable tests passed. A newer candidate superseded the Apple job during packaging. |
| [IPA run 4](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47948459711) | Portable qualification, Swift SDK type-check, real-release preparation, packaging and final IPA verification passed. [Download build 4](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47948459711/artifacts/16117008550). |

Build 4 is `tMLPocket-iOS-4-1-52a44089.ipa`. The workflow built PR merge commit `52a44089` from source head `34db7130`. GitHub reports SHA-256 `08732c078ff47094b413b3f1e14d6b162914bd07b66c5a4721c52af3700c1f64` for the outer Actions artifact ZIP and an expiry of December 22, 2026. The final verifier inspected arm64 iOS Mach-O images, deployment targets, dependency resolution, signatures, signed entitlements and required bundle files. LiveContainer installation and device execution remain unverified.

## Build 993 resource and runtime investigation

Linux qualification on the user's owned resource streams decoded 866 of 866 FSB5 Vorbis banks. The first clip produced 242,176 mono frames at 44,100 Hz from a 27,616-byte bank. The codebook counts were 771 for CADA6A40, 91 for F13EE569 and 4 for 7D6D597B. The first production SoundEffect XNB was read back and its metadata and embedded PCM matched the native decoder. The independent FFmpeg Vorbis reference matched all 866 declared frame counts after reconstructing Ogg positions from Vorbis packet window sizes. The largest absolute 16-bit PCM difference across the corpus was two. No sampled FSB declared an explicit loop chunk.

The native UnityFS and serialized v21 reader unpacked the iOS 2019.4.15f1 bundle, decoded 2,213 texture paths and resolved 866 unique FSB5 banks through the mobile ResourceManager. This measures textures at the atlas/source level. Desktop sprite coverage, palette and frame parity, fonts, shaders and XACT playback remain open. The app still gates raw mobile publication.

CoreCLR startup and managed diagnosis now run off the UI thread. SDL, Metal and game execution stay on the main thread. The native checkpoint files record stages before blocking calls and available process memory. The test watchdog reports a stalled stage without retrying CoreCLR. Whether these changes resolve the observed iPad freeze is a device check.

## External file intake

The original iOS Games cards stored external files, including IPA, EXE and companion BIN files, in unique Documents/Imports directories. The dedicated Build 993 IPA audio importer described below now extracts the required resources directly. Native Windows installer extraction remains open.

## iOS import interaction regression follow-up

Restored three-row edition cards; existing iOS import buttons now route selected files by extension. A single ZIP or supported Linux SH still enters validated desktop import; other files and multi-file batches are stored without installation. Picker requests have a longer timeout, detect an abandoned picker, and reject attempts to present over another native sheet. Success messages distinguish storage from installation. Actual iPad interaction and compilation need verification.


## Host-side GOG preparation milestone

Added a private, local Python utility that uses the installed innoextract CLI to unpack a legitimately obtained Windows offline installer (EXE or ZIP wrapper with companion BINs), or package an existing desktop installation. It outputs an atomic Content ZIP after minimal XNB image validation. Native diagnostics now handle multi-file selection and distinguish storage from extraction. Synthetic Python tests are added to the existing host content-import gate. No native iOS Inno extraction, IPA conversion, real installer verification or gameplay qualification is claimed.

## Native atlas and host FNA qualification

- The high-resolution Build 993 atlases reconstructed 11,830 rectangular and 1,747 animated sprites and produced 1,466,242,588 bytes of premultiplied RGBA cumulatively, one sheet at a time. Five desktop font payloads serialized from the source metadata. Visual parity and FNA font loading remain unverified.
- The low-resolution profile parsed 13,577 records. All 1,746 reduced animations need different frame counts from the Android Unity 2021 formula. The audit leaves their reconstruction unqualified and uses the high-resolution set for mapping.
- Of the Android dimension reference's 13,594 image rows, 567 matched direct textures and 12,728 matched atlas dimensions. Of the remaining 299, 188 had no matching hash and 111 had a dimensions or sheet mismatch. This check excludes Android conversion aliases and overlays. See [COMPATIBILITY.md](COMPATIBILITY.md).
- The first actual SoundEffect XNB loaded through FNA from tML v2025.12.3.0 and reached the Playing state with FAudio's Linux dummy device. Reported duration was 5.491519 seconds. The music encoder now writes complete ADPCM blocks as decoded PCM arrives. A synthetic split-buffer regression test compares its output with whole-buffer ADPCM. The full XACT bank and iOS playback still require qualification.

## Build 10 device candidate

[Build 10](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48177230430) passed Linux portable tests, the iPhoneOS SDK type-check, managed release preparation, Swift host tests, the host GOG preparation suite and final IPA verification on the Intel macOS runner. [Apple converter qualification](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48177218978) separately passed macOS smoke tests and arm64 iOS linking and inspection.

- [Download tMLPocket-iOS-10-1-26dfa210.ipa](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48177230430/artifacts/16224194817). Extract the outer Actions ZIP, then import the IPA into LiveContainer.
- Build source head `2b041cf3a309d1b20e20b32ba453b9644ffb8c06`, PR merge SHA `26dfa2107d0c643f1b8cbd8c65f10608e5cb3e9e`.
- GitHub artifact ZIP SHA-256 `7669fd142325ec163806c70b7bf4334c2c38a59115375000fccdcc81565c869a`. Artifact expiry 06:43 on December 23, 2026 in Manila.
- IPA run 9 was superseded during the Apple stage when review found SDL registered the CoreCLR worker as the main thread. Build 10 places SDL registration on the UIKit thread and keeps managed qualification on a worker.
- Next evidence is a device Run All Tests JSON report or the preserved checkpoint log if startup stalls. Game content is optional for that qualification. No raw iOS installation, vanilla world or Calamity play has passed on device.

## Build 10 iPad startup evidence

The submitted diagnostics from an iPad on iPadOS 26.6 end at the native `coreclr-initialize` checkpoint. The current attempt has no recorded CoreCLR return or managed-host entry. The appended managed log includes interpreter sessions from an unspecified earlier time. The process's `CS_DEBUGGED` flag was set when the report was exported. That does not identify the startup attempt's selected mode.

The next candidate restores cold CoreCLR startup to the UIKit thread. The metadata and managed-only probes stay on a worker, while SDL and Metal stay on UIKit. It adds a separate native startup result, requested and effective interpreter modes, debug flag at preparation, CoreLib lookup stages and native return status. The root cause inside the runtime and the effect of the thread change still require device confirmation.

[Build 12](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48181466142) passed Linux portable qualification, the iPhoneOS SDK type-check, managed release preparation and final ARM64 IPA verification. It was built from source head `b625c12bb5e6a60b62ec3af785aa25dbf8fe6757` and PR merge SHA `0f595d2fea49ee84ddd0720e5188d7dd4168a33b`. [Download Build 12](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48181466142/artifacts/16229000536). The next device check is a fresh LiveContainer guest process with **No-JIT** selected before **Run All Tests**. Preserve the JSON or use Share Logs after restarting if startup stalls.

## Build 12 iPad bridge evidence

The No-JIT device log on iPadOS 26.6 reports `effective=3`, `main-thread=1` and `coreclr-initialize-return hr=0x00000000 host=1`. The managed entry point reached the native bridge probe. The combined bridge stage stopped before reporting a result. The next candidate publishes display metrics from UIKit before managed work and makes the native display getter a nonblocking read. Subcheckpoints distinguish the display call from the thermal and memory calls. The device result confirms the cold-start correction and leaves SDL, Metal and audio unqualified.

[Build 14](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48188827770) passed Linux portable qualification, the iPhoneOS SDK type-check, managed release preparation and final ARM64 IPA verification. Source head `0542615cca99feb4a7d011e0430d47f17349b419`, PR merge SHA `d67e81d0674a2365d77c0f397e64638076b9cbb3`. [Download Build 14](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48188827770/artifacts/16230333226). The nonblocking display snapshot passed a native host check for normalized dimensions, invalid update retention, and concurrent reads and writes. The iPad still needs to confirm that the native bridge probe returns.

## Build 14 iPad native bridge evidence

The No-JIT device run on iPadOS 26.6 reported success from `coreclr_initialize` and reached `native-bridge-complete`. Display, thermal, and process memory calls all returned. The run stopped before `prepared-hooks`, in the remaining managed result or logging code. The exact stalled operation is unconfirmed. The next candidate writes each probe outcome directly to the durable native checkpoint log and assembles the final report in Swift. Core and bridge, graphics and audio, and managed hooks run as separate phases, with hooks last.

[Build 16](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48192333875) passed Linux portable qualification, the iPhoneOS SDK type-check, macOS probe-log recovery tests and final ARM64 IPA verification. Source head `f5a539f06048aee6d54696617f97c1a2f3d4d516`, PR merge SHA `f3581342d3a934b2ebb80584c720463393363a93`. [Download Build 16](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48192333875/artifacts/16231849939).

## Build 16 iPad runtime and hook evidence

The iPadOS 26.6 test ran with requested and effective interpreter mode 3. CoreCLR startup and the managed host returned successfully. Display, thermal and memory calls passed, followed by SDL initialization, Metal device creation and teardown, and FAudio engine creation and release. The dynamic-code probe was skipped in interpreter mode. These results cover subsystem initialization. Asset playback, rendering a world and gameplay are still unverified.

The third managed invocation stopped at `prepared-hooks`, before `prepared-hook-register`. The old probe could stall at entry or in its global registry reset. The updated probe marks registration before touching the test slot, removes only its own delegates, and records binder and chain stages independently of unsupported-hook rejection. The system report saves baseline results before entering that phase. If it stalls again, use **Share Logs** to export the last checkpoint and latest report.

## Build 18 qualification candidate

[Build 18](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48197412596) passed Linux converter, managed hook and UI checks, iPhoneOS SDK type-checking, official release preparation with the verifier retained, and ARM64 IPA and Mach-O dependency checks. The Apple job reused the native build cache. The diagnostics code still emits Swift 6 migration warnings about capturing `FileManager` in concurrent work. Source head `5b98ac04c6d190e6690d106eea72b8f8e3af73b6`, PR merge SHA `d55c523ece208c3aa9378b312cbd7eb96517dd88`. [Download Build 18](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48197412596/artifacts/16235420836).

## Build 18 iPad test completed

The iPad Air 5 on iPadOS 26.6 finished the system test in about 0.32 seconds in interpreter mode 3. CoreCLR and the bridge passed, with device-level initialization of SDL, Metal and FAudio. The prepared hook registered, bound, chained two delegates, removed them and restored the original result. Unsupported hook diagnostics passed. Native MonoMod detours and JIT delegate execution were skipped in the selected mode. ZIP, converter synthetic fixtures and save directory I/O passed. The timing measures this probe set only.

The report listed tModLoader v2026.10.3.1 and no desktop Content. The upstream verifier at that tag declares Terraria 1.4.5.8. The compile-qualified v2025.12.3.0 declares Terraria 1.4.4.9. The catalog now lists the official qualification baseline first, including during GitHub catalog outages, and both launch entry points report catalog-verified mismatches before startup. An unknown local ZIP still needs target verification. The next gameplay prerequisites are a compatible owned resource set and supported upstream installation verification. [Release target source for v2026.10.3.1](https://github.com/tModLoader/tModLoader/blob/v2026.10.3.1/patches/tModLoader/Terraria/ModLoader/Engine/InstallVerifier.cs)

## Build 20 version and content candidate

[Build 20](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48200413468) passed portable qualification, iPhoneOS SDK type-checking, host release-target regressions, original-verifier preservation and final ARM64 IPA verification. The build reused the native dependency cache. Source head `2d22c754d9d2dc58086771c1e2c68ce09feee766`, PR merge SHA `58f9e1250dac2bfb60bc366ac00f11b7c1681dd8`. [Download Build 20](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48200413468/artifacts/16235632790).

The next device check is to install the catalog baseline with an owned complete Terraria 1.4.4.9 desktop Content set, then collect the first launch checkpoint or verifier error without mods enabled. Build 18 already established the No-JIT initialization baseline. For a mobile-only resource set, continue atlas coverage and the XACT and effect gates in [COMPATIBILITY.md](COMPATIBILITY.md) before attempting a raw import.

## Build 993 IPA audio preparation

The iOS Files picker can now route a Build 993 IPA or equivalent Payload ZIP into the native sound-effect converter. The worker keeps only the Unity archive, the audio stream and the version plist in application storage. It publishes completed partial output atomically in `Documents/Imports/TerrariaMobile` and keeps any previous result if preparation fails. The full installation inventory gate remains separate.

The actual owned IPA's Unity archive and audio stream matched the previously qualified fixtures byte for byte. On Linux the new native entry point converted 775 source sound effects and generated 98,629,626 bytes of PCM. Every XNB's reader tag, PCM format, alignment, and lengths passed. Native conversion took 2.39 seconds after archive extraction, and peak host process RSS was 70,480 KiB. In a separate invocation, cancelling while unpacking produced no completion report. These measurements are host evidence. An iPad still needs to verify the picker, extraction and conversion. Texture mapping, fonts, shaders, XACT music and upstream installation verification remain open.

[Build 22](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48204489345) passed portable qualification, iPhoneOS SDK type-checking, the host IPA filtering and build-profile regressions, official verifier preservation and final ARM64 IPA checks. The [standalone Apple converter run](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48204480577) also passed macOS synthetic tests and verified the ARM64 iOS conversion entry point. Source head `bd06d61f65213b40e0931c7e3fb474586576b8d7`, PR merge SHA `eab52d92049f57417253bfabb510379139d8faab`. [Download Build 22](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48204489345/artifacts/16238701954).

## Build 22 iPad result and artwork preparation

The device screenshot confirms the Files import and the completion status for all 775 sound effects. It also shows that the desktop Content gate remained closed. Game playback was outside that test.

The new artwork stage reuses the stored Build 993 source. Against the launcher's Android-derived reference of 13,392 required image paths, native host preparation produced 552 direct textures, 12,647 atlas textures and 58 named atlas aliases. There were 24 missing names and 111 unresolved dimensions or sheets. This run also exported five font XNBs. All generated images passed reader, length and reference dimension checks. Output names and reasons are recorded in `image-coverage.tsv`. The same reference lists 863 sound effects. The mobile output covers 764 of those reference names and adds 11 mobile-only names. These counts do not establish correctness against a matching desktop 1.4.4.9 installation.

The converter processes one atlas sheet at a time and releases clean mapped archive pages as soon as the sheet is decoded. On Linux, peak converter RSS for the same fixture fell from 761,244 to 196,124 KiB. The bounded run took 6.10 seconds after IPA extraction. All 13,257 image XNBs and five font XNBs were byte-identical before and after the memory change. The artwork output uses about 1.84 GB. Device artwork conversion, FNA font playback and render checks, exact desktop inventory, XACT music, effects, and a supported upstream iOS installation check remain open.

[Build 24](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48208444681) passed portable qualification, iPhoneOS SDK type-checking, host import and release-preparation regressions, and final ARM64 IPA checks. The [Apple converter qualification](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48208434184) verified the exported artwork entry point. Source head `dfecb31ab666ca068e27dcdd3ad3623021ac41f6`, PR merge SHA `e6f7e8ff197b6f99ac425cf6cdfb5f546551196b`. [Download Build 24](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/48208444681/artifacts/16239589938).

The next device check is **Prepare artwork and fonts** in the existing LiveContainer data container. The artwork report is expected to record 13,257 images and 135 reference gaps for the same IPA. The completed sound-effect import remains usable for this step.
