# Physical qualification batch

Record the IPA filename and SHA, iPad hardware and OS, LiveContainer version, runtime mode, resource source/version, tML version, exact mod versions and test duration. Mark each row PASS, FAIL, SKIPPED, BLOCKED, UNSUPPORTED or REQUIRES DEVICE VERIFICATION. Stop at a failed prerequisite and retain the report and first error.

| Order | Device check | Required evidence |
| --- | --- | --- |
| 1 | Start candidate with a new guest container. Open iOS JIT and tap Run All Tests. Repeat in a freshly restarted process for each available mode. | Save JSON; compare requested mode, debug flag, managed results, converter, filesystem, ZIP, Metal and audio probes |
| 1a | On the mobile-only path, import the owned Build 993 IPA once from Files | Record the displayed count and verify a partial report in `Documents/Imports/TerrariaMobile`. Expect 775 sound effects for the qualified source. Keep desktop Content and saves intact |
| 2 | Select owned matching Content and the official tML release. Cancel a repeat import, then import an incomplete copy. | Inventory diagnostic; prior installation and saves still usable; no new import marked successful |
| 3 | Exercise Windows installation verification with the existing complete Terraria 1.4.4.9 ZIP and tML v2025.12.3.0, then restart the guest and launch again | First launch rebuilds prepared assemblies and logs `Verifying imported Windows Terraria executable without execution`; record the result beyond `InstallVerifier.Startup`. Second launch reuses the prepared cache and verifies the versioned executable backup. Record exact release and first failure; block gameplay rows if verification fails |
| 3a | In No-JIT mode, tap menu entries directly with short taps and drags at the selected render scale; open character or world naming, tap KB, type, delete, dismiss and reopen the keyboard | Each tap selects beneath the finger without a second tap; dragging follows the finger. The software keyboard appears and each letter/Backspace is delivered once to the selected field. Repeat after background/foreground and with a hardware keyboard or mouse if available |
| 4 | Create a character and small world; move, aim and use an item simultaneously, mine, place blocks, fight, craft, equip, interact with NPCs and use the map | Visible world interaction, correct lighting and audible effects/music |
| 5 | Save, exit, reload, background and foreground, restart the app and reload again | Same character, inventory, placed landmark and world state |
| 6 | Test movement, aiming, hotbar, inventory, jump, heal, mana, grapple, mount, map, quick buff and mod-specific input. Switch touch, keyboard/mouse and controller as available. | Note missing actions, touch conflicts and latency |
| 6a | Hold the native movement stick while tapping Jump or Use; drag to aim, release all fingers, open inventory, and background while holding a control | Simultaneous controls work; no click, movement or key remains held after release, cancellation or scene changes. Record any missing action separately from menu touch success |
| 7 | Increment through content-only, simple recipes, UI, world generation, prepared and native hook test mods, then Magic Storage | Record a visible in-game result for each mod and verify hook removal where applicable |
| 8 | Enable matching Calamity and its required music dependency; create a new world | Verify biome generation, recipes, enemies, projectiles, interfaces, music and persistence |
| 9 | Early, middle and later encounters on owned test worlds; then uninterrupted play | Captures, frame-time distribution, memory, thermal status, session length, failures and reload results |
| 10 | Repeat with larger worlds as memory allows | Record world size, loading time, peak footprint, frame pacing and failures separately |

Do not send game files or credentials with reports. Device rows remain open until evidence is collected.
