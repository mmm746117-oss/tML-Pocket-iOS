# iPad tModLoader qualification

The target is sustained local Calamity gameplay on an iPad Air 5. No physical world session, Calamity load, save/reload or performance measurement has been recorded. Begin device testing with [the batched checklist](TEST_MATRIX.md).

## Verified off device

- Linux and macOS ran synthetic tests against the shared converter. The Apple job also linked its arm64 iOS library and inspected the Mach-O platform, symbols and dependencies. [Linux run](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47895758216) · [Apple run](https://github.com/mmm746117-oss/tML-Pocket-iOS/actions/runs/47895757984)
- The managed launcher prepared the official v2025.12.3.0 assembly for the 1.4.4 line. Its release test compares the original and prepared installation-verifier instructions and tests reuse of the prepared assembly. The release targets Terraria 1.4.4.9. See [version evidence](COMPATIBILITY.md).
- The importer stages selected folders or resource archives, checks 14,263 expected XNB/XACT paths and headers, and publishes a successful import with a same-volume directory swap. Both launch entry points repeat the inventory and mod-dependency checks. Actual asset contents and ownership need independent validation.

## Open gates

1. Run **Run Complete System Test** from the guest's iOS JIT sheet on the physical iPad. Export the result for each available runtime mode in a fresh process. Game files are optional for the initial report.
2. Establish a supported installation-verification path for the owned edition. The upstream desktop verifier has no qualified iOS path. Earlier code that forced a GOG result on iOS was removed.
3. Supply the format inventory from an authorized export before selecting a raw iOS conversion profile. Compare converted resources with owned desktop reference files, then exercise decoding, rendering and audio. The shipping converter entry point runs synthetic fixtures only.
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
