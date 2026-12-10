# Native iPad qualification

The release target is sustained local Calamity play on the M1 iPad Air 5. The evidence collected so far covers host compilation, synthetic resource conversion and cross-linking for iOS. No physical game session has been recorded.

| Area | Implemented entry point | Evidence still needed |
| --- | --- | --- |
| Build | Separate Linux, Apple converter and IPA workflows | Install the exact candidate in LiveContainer |
| Desktop resources | Files picker, ZIP/GOG resource extraction, folder staging, inventory scan and atomic directory swap | Reference comparison with an owned matching installation |
| Raw mobile assets | Shared C++ parser and converter; iOS diagnostic entry point | Authorized iOS source profile and reference outputs for every resource class |
| Runtime | CoreCLR, managed resolution, Metal, SDL, FAudio and hook probes | Physical execution in each runtime mode; valid ownership verification |
| Launcher | Native diagnostics, mod header reading, mod selection and profiles | Dependency resolution, recovery and touch qualification in a world |
| Gameplay | Vanilla then incremental mod ladder | World creation, combat, bosses, saves, persistence and sustained frame times |

Use [BUILD_GUIDE.md](BUILD_GUIDE.md) to obtain a candidate. Use [TEST_MATRIX.md](TEST_MATRIX.md) to qualify it. [COMPATIBILITY.md](COMPATIBILITY.md) records the version evidence and [ROADMAP.md](ROADMAP.md) orders the remaining work.
