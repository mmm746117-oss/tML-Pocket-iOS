# Version evidence

| Component | Qualification input | Status |
| --- | --- | --- |
| Terraria | Desktop 1.4.4.9 | Candidate associated with the selected 1.4.4 tML source; owned reference assets still needed |
| tModLoader | v2025.12.3.0, upstream Terraria target 1.4.4.9 | iOS catalog qualification baseline; game launch unverified |
| tModLoader | v2026.10.3.1, upstream Terraria target 1.4.5.8 | Observed in the Build 18 report; incompatible with the current 1.4.4.9 Content checks |
| CoreCLR | ios-arm64 runtime pack 11.0.0, optional pinned matching JIT overlay | No-JIT mode 3 initialized on iPad Air 5 with prepared managed hooks. Native JIT detours are unverified |
| Calamity | Public 1.4.4 source build.txt declares 2.2.2 and modReferences = CalamityModMusic | Metadata only; install mutually compatible .tmod artifacts and test together |
| Raw mobile conversion | Terraria Mobile 1.4.4.9 Build 993, UnityFS v7 and serialized v21 | iPad import prepared 775 source sound effects. Host artwork preparation produced 13,257 image and five font XNBs. Complete desktop parity, FNA loading, effects and XACT music remain unqualified |
| Desktop preflight | pocket-desktop-inventory-v1, generated from the existing conversion metadata | 14,263 paths including images, sounds, fonts and three XACT files. Checks signatures and declared XNB lengths. Full decoding, target-specific effects, version/provenance and ownership remain distinct checks. |

The Android README pairs 1.4.4.9 assets with tML 2026.09.3.1. The latter release targets the 1.4.5 line and its verifier identifies Terraria 1.4.5.8. Use the 1.4.4 candidate above for the initial Calamity qualification. No Calamity build is certified playable on iPad.

[Selected release](https://github.com/tModLoader/tModLoader/releases/tag/v2025.12.3.0) · [Selected verifier](https://github.com/tModLoader/tModLoader/blob/v2025.12.3.0/patches/tModLoader/Terraria/ModLoader/Engine/InstallVerifier.cs) · [Later verifier](https://github.com/tModLoader/tModLoader/blob/v2026.09.3.1/patches/tModLoader/Terraria/ModLoader/Engine/InstallVerifier.cs) · [Calamity declaration](https://github.com/CalamityTeam/CalamityModPublic/blob/1.4.4/build.txt)

For a legally exported resource-only folder, run `python3 ios/scripts/inspect-resource-folder.py FOLDER --platform ios --version VERSION` on Linux, Windows or macOS. The JSON contains recognized file-type counts, stream sizes and bounded UnityFS headers without asset bytes or source paths. Supply the reported game version from the owned game. Asset container version, product version, source platform and texture compatibility are distinct. An unknown header requires format analysis before a converter profile can be selected.

With access to both an owned matching desktop Content folder and a converted folder, run the command below on Windows, Linux or macOS. Select stable, offline copies. The report lists missing, extra and byte-different XNB and XACT resources using relative paths, including effects files present in the reference. It compares all matching resource extensions in the supplied reference, independently of the launcher's baseline. A byte difference can reflect a different encoding. Rendering, audio playback and ownership require separate evidence. Exit codes are 0 for a byte match, 1 for differences and 2 for an input error.

```sh
python3 tools/compare_terraria_content.py OwnedContent ConvertedContent > comparison.json
python3 tools/compare_terraria_content.py OwnedContent TerrariaMobile --prepared-mobile > mobile-comparison.json
```

Build 993 high-resolution atlas reconstruction and desktop filename mapping are separate. The Android reference dimension list accounts for 13,594 image rows. Native direct and atlas matches account for 13,295 rows before aliases or substitutions. A supported iOS import profile still needs the unresolved images, target effects, an owned 1.4.4.9 reference inventory and the XACT bank in the actual runtime.

The launcher artwork stage uses the narrower 13,392-path preflight inventory, excluding the existing reference overlays. It writes 13,257 images whose names and dimensions match, including 58 named atlas aliases. It lists the 135 remaining reference paths in its coverage report. An owned 1.4.4.9 comparison is still needed to distinguish mobile omissions from differences in the later reference version.

The Android-derived audio reference includes `custom/deadcells_*` and `custom/pal_*` paths. Re-Logic introduced those crossovers in Terraria 1.4.5. Missing later-version reference entries cannot establish a missing 1.4.4.9 resource. The selected tModLoader release still constructs its legacy audio engine from `TerrariaMusic.xgs`, `Sound Bank.xsb` and `Wave Bank.xwb`. The supplied IPA has no such files. [Terraria 1.4.5 release notes](https://forums.terraria.org/index.php?threads/terraria-1-4-5-bigger-boulder-available-now.145773/) · [Selected audio constructor](https://github.com/tModLoader/tModLoader/blob/v2025.12.3.0/patches/tModLoader/Terraria/Audio/LegacyAudioSystem.cs.patch)

The iOS music importer builds those three files from the selected IPA when all 91 numbered source tracks are present. It generates its own control files and uses the IPA's audio. Synthetic fixtures passed FAudio tests on Linux with SDL dummy audio for cue lookup, volume variables, streaming ADPCM and PCM looping. Full Build 993 music conversion, mix levels and iPad playback still need to be checked.
