# Building and installing an iPad qualification candidate

**Without a Mac.** Open the fork's Actions tab, select **Build iOS qualification IPA**, choose the qualification branch and an available macOS runner. Keep the compile references enabled. Leave publication off for qualification. Download the versioned IPA artifact from the successful run and extract the outer Actions ZIP in Files. The IPA itself stays intact.

**On the iPad.** Back up existing worlds and characters before testing. In LiveContainer, create or select a dedicated guest container, tap the add/import control and select the candidate IPA. Launch it and record the OS and LiveContainer versions. The guest's iOS JIT sheet contains **Run All Tests**; save the resulting JSON using the share sheet. Each report also lives in the guest's Documents/Diagnostics directory.

Use LiveContainer's documented JIT support for your OS and signing setup. A separate supported developer attachment may be necessary for the running guest. Start a fresh guest process after changing runtime mode. If JIT is unavailable, run in interpreter mode and retain that result as its own qualification. A device reporting the debug flag needs an execution test as well. [LiveContainer installation and JIT documentation](https://github.com/LiveContainer/LiveContainer#usage)

**Game files.** In Games, expand the tModLoader release catalog and select the iOS qualification baseline, v2025.12.3.0. Under **Desktop Terraria**, choose **Import Steam ZIP** or **Import GOG / local ZIP** for your purchased edition. Use your complete Windows Terraria 1.4.4.9 installation ZIP, including `Terraria.exe` and `Content`. Nested installation folders are detected automatically; the executable is preserved and checked as a file without running it. A Content-only import does not provide the executable required by installation verification. The native diagnostics sheet also has an import button. You can import the official tModLoader release ZIP manually, which leaves its catalog tag unverified. Use Files import for trusted .tmod packages. Keep the original files. Upstream executable verification and a physical game session are still required after Content validation. [Official qualification release](https://github.com/tModLoader/tModLoader/releases/tag/v2025.12.3.0) · [Compatibility](COMPATIBILITY.md) · [Test matrix](TEST_MATRIX.md)

## Touch and keyboard in No-JIT mode

Tap menu entries or inventory items directly. Dragging moves the pointer with the finger. The native overlay keeps short presses available until the game reads its input, including at slower interpreter frame rates. In a world, use the movement stick and action buttons together; **Pad** toggles the movement/action pad and **Inv** opens the inventory.

Select a text field, such as a character or world name, before typing. **KB** in the upper right opens or dismisses the iPad keyboard. Text uses tModLoader's existing SDL/FNA input path. Automatic keyboard requests still follow the game's text-entry focus. Test typing, Backspace, dismissal and reopening on the device; a successful IPA build alone does not establish keyboard behavior in a LiveContainer session.

The input update uses the existing installation and saves. It does not require reimporting the desktop Terraria ZIP or the mobile IPA resources. Use the touch and keyboard rows in [TEST_MATRIX.md](TEST_MATRIX.md) to record the physical result.

## Managing imported Terraria resources

**Games → Terraria** shows the desktop import source, selected Content path, and Windows executable found beside it. A versioned `Terraria_v1.4.4.9.exe` copy can be selected by tModLoader's verifier after an earlier successful verification. The presence indicators are discovery results; complete resource checks and the original upstream executable hashes are verified during launch.

The **Mobile IPA resources** card has **Remove mobile IPA resources**. The desktop card has **Remove desktop resources**. Both require confirmation and are unavailable while importing, testing, or launching. Removal affects only the selected import directory. Saves, worlds, characters, mods, settings, tModLoader, the other import, and original source ZIP/IPA files are retained. Incomplete imports can also be removed. Removing desktop resources requires another import before playing; removing mobile preparation does not require a desktop reimport.

An update does not require another resource import when the installed files are still present. The preflight accepts the original and corrected filename capitalization used by tModLoader for assets such as `Gore_240.xnb`, `Projectile_179.xnb`, `Projectile_618.xnb`, and `Tiles_650.xnb`. It still rejects missing files, invalid headers or sizes, symbolic links, and ambiguous duplicate names. Diagnostics include the selected paths and a specific reason for each resource failure. The original ZIP is never modified.

**Linux qualification.** Check out the repository with recursive submodules. Use CMake 3.31.6, a C++20 compiler, zlib development headers, .NET SDK from global.json and Node 22 with npm.

```sh
cmake -S ios/qualification -B build/portable -DCMAKE_BUILD_TYPE=Release
cmake --build build/portable --parallel 4
ctest --test-dir build/portable --output-on-failure
dotnet run --project managed/MobileLauncher.Ios.Tests -c Release
npm --prefix ui/launcher ci
npm --prefix ui/launcher run build -- --mode ios
```

**Apple build.** The converter-only workflow runs synthetic fixtures on macOS and checks the linked iOS library with lipo, vtool, nm and otool. On a Mac run `bash ios/scripts/qualify-converter.sh`. The IPA workflow builds the React UI, installs compile references, builds the app and verifies its final archive, architectures, load commands and signature. Full build commands are in [.github/workflows/ios-build.yml](.github/workflows/ios-build.yml). The ad-hoc signature and declared entitlements are build evidence; the guest's effective signing and permissions require device verification.

## Private Build 993 resource qualification

On iPad, tap **Import IPA** on Home and select your Terraria Mobile 1.4.4.9 IPA for Build 993. The importer also accepts a ZIP that retains the original `Payload` layout. It prepares sound effects, artwork, fonts, and music locally. **Resume IPA import** uses the original streams saved by older builds. **Cancel import** discards staging and preserves previously prepared files.

The output stays in `Documents/Imports/TerrariaMobile`. Find image and font XNBs and coverage in `artwork/`. Check `music/music.json` for the numbered music cues or missing tracks. `game-files/content.json` lists any remaining reference gaps. Once all reference files pass preflight, `game-files/Content` contains links to those assets. This preparation remains separate from the selected desktop installation in `Documents/games/terraria`; desktop launch discovery does not search the mobile preparation directory. Gameplay still requires supported installation verification and a qualified device launch. Keep these files private.

Place owned `data.unity3d` and `resources.resource` into a disposable working directory outside the repository. Use the host converter build above. The Unity inspector writes unpacked scratch files to that directory. Keep the original exports separately.

```sh
build/portable/converter_smoke --inspect-owned-ios /path/to/private-scratch
build/portable/converter_smoke --prepare-ios-sounds /path/to/private-scratch /path/to/fresh-private-output
build/portable/converter_smoke --prepare-ios-music /path/to/private-scratch /path/to/fresh-private-music
python3 tools/qualify_fsb5.py build/portable/converter/libterraria_converter.so /path/to/private-scratch/resources.resource --first-xnb /path/to/private-scratch/first.xnb > audio-report.json
```

Use `.dylib` for the library on macOS. Keep the generated XNB and the expanded resource file private. For an interrupted device qualification, the guest's `Documents/Diagnostics` directory contains the current partial report and `qualification-runtime.log`. A launch attempt writes `launch-runtime.log`. In **iOS JIT & Diagnostics**, **Share Logs** exports both checkpoint logs and the most recent test JSON. Reopen the LiveContainer guest first if it exited during the test.

To exercise the generated first XNB through the official release's FNA reader and FAudio on a Linux host with the pinned .NET SDK, run:

```sh
bash tools/qualify-fna-sound.sh tModLoader.zip /path/to/private-scratch/first.xnb 242176 44100
```

To reproduce the artwork pass in an empty private output directory, generate the same reference layout as the IPA build.

```sh
python3 ios/scripts/make-content-inventory.py /path/to/private-scratch/required.txt /path/to/private-scratch/artwork.tsv
build/portable/converter_smoke --prepare-ios-art /path/to/private-scratch /path/to/private-scratch/artwork.tsv /path/to/fresh-private-artwork
```

The host test uses SDL's dummy audio device. To include the repository's Android reference image dimensions in the iOS source audit, append `android/app/src/main/res/raw/pe_texture_layout.tsv` to the `--inspect-owned-ios` command. Its counts describe paths and dimensions in that reference list. Compare against an owned matching desktop release before using the list as a complete compatibility gate.

To compare the complete Build 993 stream with FFmpeg's native Vorbis decoder, install host FFmpeg and libvorbis, then run:

```sh
python3 tools/compare_fsb5_ffmpeg.py \
  build/portable/converter/libterraria_converter.so \
  /path/to/private-scratch/resources.resource \
  build/portable/_deps/mobile_vgmstream-src/src/coding/libs/vorbis_codebooks_fsb.h --all
```

The comparison reads only the pinned dependency's setup tables and the locally supplied resource stream. Its output contains frame counts, setup IDs and PCM differences.
