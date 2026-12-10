# Version evidence

| Component | Qualification input | Status |
| --- | --- | --- |
| Terraria | Windows desktop 1.4.4.9 | Build 38 preserves the imported executable and Content; the next candidate applies upstream Windows executable hash verification |
| tModLoader | v2025.12.3.0, upstream Terraria target 1.4.4.9 | Build 38 reaches its entry point and fails at the unsupported iOS installation-verifier platform check; main menu and gameplay remain unverified |
| tModLoader | v2026.10.3.1, upstream Terraria target 1.4.5.8 | Observed in the Build 18 report; incompatible with the current 1.4.4.9 Content checks |
| CoreCLR | ios-arm64 runtime pack 11.0.0, optional pinned matching JIT overlay | No-JIT mode 3 initialized on iPad Air 5 with prepared managed hooks. Native JIT detours are unverified |
| Calamity | Public 1.4.4 source build.txt declares 2.2.2 and modReferences = CalamityModMusic | Metadata only; install mutually compatible .tmod artifacts and test together |
| Raw mobile conversion | Terraria Mobile 1.4.4.9 Build 993, UnityFS v7 and serialized v21 | The owned IPA yielded 13,392 image XNBs, five font XNBs, 775 sound effects and 91 music tracks on Linux. Full rendering and iPad gameplay remain unverified. |
| Desktop preflight | pocket-desktop-inventory-v1, generated from the existing conversion metadata | All 14,164 reference paths passed header validation in the assembled mobile resource set. Matching this inventory does not establish full desktop parity or ownership. |

The Android README pairs 1.4.4.9 assets with tML 2026.09.3.1. The latter release targets the 1.4.5 line and its verifier identifies Terraria 1.4.5.8. Use the 1.4.4 candidate above for the initial Calamity qualification. No Calamity build is certified playable on iPad.

[Selected release](https://github.com/tModLoader/tModLoader/releases/tag/v2025.12.3.0) · [Selected verifier](https://github.com/tModLoader/tModLoader/blob/v2025.12.3.0/patches/tModLoader/Terraria/ModLoader/Engine/InstallVerifier.cs) · [Later verifier](https://github.com/tModLoader/tModLoader/blob/v2026.09.3.1/patches/tModLoader/Terraria/ModLoader/Engine/InstallVerifier.cs) · [Calamity declaration](https://github.com/CalamityTeam/CalamityModPublic/blob/1.4.4/build.txt)

## Imported Windows installation verification on iOS

The iOS compatibility adaptation uses the selected tModLoader release's Windows verification data, independently of the iPad's operating system. For the pinned v2025.12.3.0 release, upstream `CheckGoG` accepts either of these MD5 values for Terraria 1.4.4.9:

| Upstream Windows profile | Expected executable MD5 |
| --- | --- |
| GOG | `efccd835e6b54697e05e8a4b72d935cd` |
| Steam | `4530e0acfa4c789f462addb77b405ccb` |

These values are retained from the imported release, not substituted by the launcher. The `GoG` enum in tModLoader identifies the existing offline verification route here; it does not report where the user purchased the game. The original hashing and rejection code remains active. The supported layout is `Terraria.exe` next to the imported `Content` directory; nested ZIP folders are normalized during import. As upstream does, a successfully verified executable is copied to `Terraria_v1.4.4.9.exe`, which takes precedence and is verified again on later launches. A wrong or modified selected executable fails verification even if its PE header is valid. Neither executable is executed or loaded as a managed assembly by the verifier.

This adaptation does not establish asset parity or gameplay compatibility. The existing full Content inventory check still runs before launch, and a physical iPad test must confirm progress past installation verification. Keep the existing Windows ZIP unchanged. [Upstream verification source](https://github.com/tModLoader/tModLoader/blob/v2025.12.3.0/patches/tModLoader/Terraria/ModLoader/Engine/InstallVerifier.cs)

For a legally exported resource-only folder, run `python3 ios/scripts/inspect-resource-folder.py FOLDER --platform ios --version VERSION` on Linux, Windows or macOS. The JSON contains recognized file-type counts, stream sizes and bounded UnityFS headers without asset bytes or source paths. Supply the reported game version from the owned game. Asset container version, product version, source platform and texture compatibility are distinct. An unknown header requires format analysis before a converter profile can be selected.

With access to both an owned matching desktop Content folder and a converted folder, run the command below on Windows, Linux or macOS. Select stable, offline copies. The report lists missing, extra and byte-different XNB and XACT resources using relative paths, including effects files present in the reference. It compares all matching resource extensions in the supplied reference, independently of the launcher's baseline. A byte difference can reflect a different encoding. Rendering, audio playback and ownership require separate evidence. Exit codes are 0 for a byte match, 1 for differences and 2 for an input error.

```sh
python3 tools/compare_terraria_content.py OwnedContent ConvertedContent > comparison.json
python3 tools/compare_terraria_content.py OwnedContent TerrariaMobile --prepared-mobile > mobile-comparison.json
```

The launcher artwork stage covers the narrower 13,392-path preflight inventory. The owned Build 993 test produced 552 direct images, 12,647 atlas images, 69 named aliases and 124 images with layout adjustments. The layout changes use the mobile pixels, including resizing the affected power-of-two sprites to their reference dimensions. An owned 1.4.4.9 desktop comparison and actual rendering tests are still needed for visual parity.

The Android-derived audio reference includes 64 later custom sounds and 35 slots outside the pinned release's legacy arrays. The 1.4.4.9 preflight excludes those paths using the official releases' sound registrations and array limits. The selected tModLoader release constructs its legacy audio engine from `TerrariaMusic.xgs`, `Sound Bank.xsb` and `Wave Bank.xwb`. The importer generates those files from the mobile audio. [Terraria 1.4.5 release notes](https://forums.terraria.org/index.php?threads/terraria-1-4-5-bigger-boulder-available-now.145773/) · [Selected audio constructor](https://github.com/tModLoader/tModLoader/blob/v2025.12.3.0/patches/tModLoader/Terraria/Audio/LegacyAudioSystem.cs.patch)

The official v2025.12.3.0 archive includes `PixelShader.xnb`, `ScreenShader.xnb` and `TileShader.xnb` in its own Content directory. The iOS managed bridge uses that directory for tModLoader's overrides. Loading these effects in the iPad runtime remains unverified.

The owned Build 993 music test resolved all 91 generated cues through the pinned FAudio library on Linux. Three representative tracks streamed using SDL dummy audio. Actual mix levels and iPad playback still need to be checked.
