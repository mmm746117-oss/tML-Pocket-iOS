<div align="center">

<h1><img src="docs/branding/tml-pocket-launcher/current/readme-banner.svg" width="100%" alt="tML Pocket Launcher" /></h1>

**Play modded Terraria on Android.**

<img src="docs/branding/tml-pocket-launcher/current/pocket-launcher-192.png" width="80" height="80" alt="Launcher icon" />

[English](README.md) · [简体中文](README.zh-CN.md)

![Android 9+ · ARM64](https://img.shields.io/badge/Android-9%2B%20ARM64-375b49?style=flat-square&logo=android&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-604982?style=flat-square&logo=dotnet&logoColor=white)
![React + TypeScript](https://img.shields.io/badge/UI-React%20%2B%20TypeScript-385776?style=flat-square&logo=react&logoColor=white)

[![GitHub Release](https://img.shields.io/github/v/release/FireworkSky/tML-Pocket-Launcher?style=flat-square&color=ac5437)](https://github.com/FireworkSky/tML-Pocket-Launcher/releases/latest)
[![GitHub Stars](https://img.shields.io/github/stars/FireworkSky/tML-Pocket-Launcher?style=flat-square&color=9a673d)](https://github.com/FireworkSky/tML-Pocket-Launcher/stargazers)
[![License](https://img.shields.io/badge/license-GPL--3.0--only-545465?style=flat-square)](LICENSE)
[![Join the Discord community](https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fdiscord.com%2Fapi%2Fv10%2Finvites%2FEzChN5tDW%3Fwith_counts%3Dtrue&query=%24.approximate_member_count&label=Discord&suffix=%20members&logo=discord&logoColor=white&color=5865F2&style=flat-square)](https://discord.gg/EzChN5tDW)

[Download](https://fireworksky.github.io/tML-Pocket-Launcher/en.html#install) · [Quick start](#quick-start) · [Documentation](docs/README.md) · [Development](docs/development.md) · [Community and contact](#community-and-contact)

</div>

## iOS and iPadOS qualification

See the [candidate build and installation guide](BUILD_GUIDE.md), [version matrix](COMPATIBILITY.md) and [physical iPad checklist](TEST_MATRIX.md). Calamity gameplay on iPad remains unverified.

## Status

This experimental community project targets **Android 9 / API 28+ on arm64-v8a**. A physical Android device reached the main menu with Terraria `1.4.4.9` assets and tModLoader `2026.09.3.1`, with the embedded touch patch loaded. Other devices, releases, world play and multiplayer still need separate testing.

## Features

![Launcher home screen in English](website/assets/launcher-home-en.webp)

- Import Steam Terraria ZIPs and GOG Linux `.sh` installers, or convert an installed Terraria PE package through the launcher's own interface.
- Download official tML releases or import complete release ZIPs. Keep multiple versions installed and choose which one to launch.
- Keep separate characters, worlds, mods, control layouts, and launch settings in game instances.
- Create, restore, import, and export per-instance save backups, with optional backups before launch.
- Queue, pause, and resume official tML release downloads.
- SteamKit2 login, Steam Guard, entitlement verification and Terraria resource transport.
- Official GOG web authorization, version selection and Linux installer downloads.
- Read mod metadata without loading the game; search, enable, disable, check dependencies and manage mod packs.
- Browse tModLoader mods under Mods and Terraria worlds and resource packs under Resources. Filter Workshop items, view details and install supported downloads.
- Convert resources extracted from the installed Terraria PE APK to PC-sized textures and PC XNB/XACT storage formats.
- Use dual joysticks with the default control layout. After PE conversion, each instance can also use the imported PE control textures.
- Built-in Android adapters and experimental multiplayer hosting, with optional 120 FPS rendering and a draggable FPS readout in the touch controls.
- Landscape and portrait launcher layouts, themes, custom backgrounds, motion settings and launch logs.

Terraria downloaded through the launcher's Steam integration can launch offline. Imported Steam ZIPs require an online ownership check at each launch. Imported GOG resources can launch offline.

## Quick start

1. **Get a copy of Terraria.** Buy the PC edition on [Steam](https://store.steampowered.com/app/105600/Terraria/) or [GOG](https://www.gog.com/en/game/terraria), or buy and install the Android edition on your phone through [Google Play](https://play.google.com/store/apps/details?id=com.and.games505.TerrariaPaid). If you already own one of these editions, use that copy.
2. Install the [launcher APK](https://github.com/FireworkSky/tML-Pocket-Launcher/releases/latest) on an arm64 device running Android 9 or later. Open **Games → Add game** and choose the store where you bought Terraria. For the Google Play edition, select the Terraria PE detection option and follow the conversion prompts.
3. Choose Set Up Game and select a tModLoader version to download and install. Select another installed release if needed, import your mods, and launch the game.
4. Open Controls from Home to switch, create, import or export layouts. Choose Edit to move controls and change key mappings. You can also edit the layout in-game.

Development builds can download missing dependencies directly from the mod activation prompt and check for launcher updates under Settings → About. For features included in a published APK, see its [release notes](https://github.com/FireworkSky/tML-Pocket-Launcher/releases).

## Boundaries

Terraria PE conversion is available only in arm64 APKs built with a matching mobile conversion profile. A device run converted 14,468 required resources to about 704 MiB. Actual size depends on the source game version; allow at least 2 GiB of free space while conversion is running.

After converting Terraria PE on the Games page, open Controls → Control textures to choose the default artwork or the imported PE textures. Each instance remembers its choice across Steam, GOG and PE game sources. The layout preview updates immediately and the game uses the selection at its next launch.

Game instances share Terraria assets and installed tML release files. Workshop reuses an existing Steam session or attempts anonymous access. Individual item permissions may block downloads, and on-device Workshop transfers still need verification.

GOG imports require a single-file installer. After restarting the launcher, open Downloads to resume an interrupted official tModLoader release download. The experimental hosting patch loads automatically and supports hosting on tModLoader 2026.09.3.1 and 2026.10.3.1. The browser preview uses sample data.

## Build

The maintained scripts use Windows and PowerShell. Install .NET SDK 10, JDK 21 or a compatible Android Studio JBR, Android Platform 37, NDK `30.0.14904198 rc1`, CMake `3.22.1`, Git, Node.js 22+ with npm, and Python 3.10+ to compile touch drawing instructions. Configure local SDK/JDK paths.

```powershell
git clone --recurse-submodules https://github.com/FireworkSky/tML-Pocket-Launcher.git tML-Pocket-Launcher
Set-Location tML-Pocket-Launcher
.\scripts\build\prepare-game-references.ps1 -TmlRoot '<precompiled tModLoader installation>'
.\scripts\checks\verify.ps1 -Android -Assemble
```

Use precompiled tML `2026.09.3.1` / Terraria `1.4.4.9` references for the bundled mod and patches. References are staged only in ignored local build output. The debug APK is written to `android/app/build/outputs/apk/debug/app-arm64-v8a-debug.apk`.

Android Studio and command-line Debug and Release builds include the Terraria PE converter. Conversion uses the bundled texture dimensions and the locally installed PE assets. The launcher checks the selected tModLoader release for the shaders and textures required by the converted assets.

For the browser preview, run `npm ci` and `npm run dev` in `ui/launcher`, then visit `http://127.0.0.1:8769/preview.html`. Use `npm run check` and `npm run build` to validate types and generate production assets. See [development](docs/development.md) and [Android behavior and limitations](docs/android-launcher.md).

## Layout

| Directory         | Responsibility                                                        |
| ----------------- | --------------------------------------------------------------------- |
| `android/`        | Kotlin/Java application, native host and JNI                          |
| `managed/`        | C# host, compatibility, stores and bundled patches/mod                 |
| `ui/launcher/`    | Offline React/TypeScript UI                                           |
| `scripts/build/`  | Launcher asset preparation                                            |
| `scripts/checks/` | Structure, runtime, test and APK checks                               |
| `external/`       | Native submodules and Android MonoMod assemblies                      |
| `docs/`           | User, architecture, development and branding documentation            |

## Contributing

Read [CONTRIBUTING.md](CONTRIBUTING.md), [SECURITY.md](SECURITY.md) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). Report issues with device/version information and sanitized logs. Do not upload credentials or game resources.

## License

The original launcher code is licensed under the GNU General Public License v3.0 (`GPL-3.0-only`). [Full license](LICENSE)

Third-party components are subject to their respective terms. The supplied MobileJoystick source has no separate license file. Terraria assets and third-party marks belong to their respective owners. [Third-party notices](THIRD_PARTY_NOTICES.md)

## Third-party components and licenses

The tables list the main components and artwork used by the launcher. See the [third-party notices](THIRD_PARTY_NOTICES.md) for Android forks, bundled notices and additional dependencies.

### Runtime and resource loading

| Library or asset | Copyright / attribution | License | Official link |
| --- | --- | --- | --- |
| SDL 3.2.31 | Sam Lantinga | Zlib | [RotatingArtDev/SDL](https://github.com/RotatingArtDev/SDL/tree/8cddfc209463f76072304c0425024fed47c69361) |
| FNA3D | Ethan Lee | Zlib | [FNA-XNA/FNA3D](https://github.com/FNA-XNA/FNA3D) |
| FAudio | Ethan Lee, Luigi Auriemma, MonoGame Team | Zlib | [FNA-XNA/FAudio](https://github.com/FNA-XNA/FAudio) |
| Theorafile | Ethan Lee (Theorafile), Ryan C. Gordon (TheoraPlay) | Zlib | [FNA-XNA/Theorafile](https://github.com/FNA-XNA/Theorafile) |
| libogg / libtheora / libvorbis | Xiph.Org Foundation | BSD-3-Clause | [Xiph.Org](https://xiph.org/) |
| SteamKit2 3.5.0 | Ryan Stecker & SteamRE Team | LGPL-2.1¹ | [SteamRE/SteamKit](https://github.com/SteamRE/SteamKit/tree/3.5.0) |
| Apache Commons Compress 1.28.0 | The Apache Software Foundation | Apache-2.0 | [Apache Commons](https://commons.apache.org/proper/commons-compress/) |

¹ SteamKit2’s [NuGet metadata](https://www.nuget.org/packages/SteamKit2/3.5.0) declares `LGPL-2.1-only`. Its [bundled license text](ui/launcher/public/steamkit-license.txt) permits version 2.1 or later.

### Launcher interface

| Library or asset | Copyright / attribution | License | Official link |
| --- | --- | --- | --- |
| React / React DOM | Meta Platforms, Inc. and affiliates | MIT | [facebook/react](https://github.com/facebook/react) |
| Motion | Motion B.V. | MIT | [Motion](https://motion.dev/) |
| Radix UI | WorkOS | MIT | [Radix UI](https://www.radix-ui.com/) |
| Animate UI 2.4.5 | Elliot Sutton | MIT + Commons Clause | [Animate UI](https://animate-ui.com/docs) |
| Inspira UI · LiquidGlass | rahulv.dev | MIT | [unovue/inspira-ui](https://github.com/unovue/inspira-ui) |
| core-js | Denis Pushkarev, CoreJS Company | MIT | [zloirock/core-js](https://github.com/zloirock/core-js) |

## Community and contact

- [Join the Discord community](https://discord.gg/EzChN5tDW)
- [Join the tML Pocket Launcher QQ group (Group 1)](https://qm.qq.com/q/260HNI4rsU)
- [Join the tML Pocket Launcher QQ Channel](https://pd.qq.com/s/dl5d1o946h)
- [Follow @tMLPocketLauncher on YouTube](https://www.youtube.com/@tMLPocketLauncher)
- [Report a problem on GitHub Issues](https://github.com/FireworkSky/tML-Pocket-Launcher/issues)
