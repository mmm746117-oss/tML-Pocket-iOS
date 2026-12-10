# Force JIT cold-start qualification

The previous mixed .NET 11.0.0 overlay stalls or faults inside coreclr_initialize on an authorized iPad process (SIGBUS in the recorded crash). It is not a proven game or asset issue. This experiment removes the interpreter component and custom CMake linkage modification from the JIT runtime build, using the same pinned dotnet/runtime v11.0.0 source (deae2e32bf0e018e09d64597b7c59b62b73bb3ce). The official interpreter profile is kept unchanged.

The qualification/native-ios PR builds the JIT-only overlay on a separate macOS runner and packages it into a distinctly named IPA artifact. It never replaces the shared ios-latest release. Manual builds can opt in using jit_only. The legacy mixed profile remains available for comparison. No changes are made to iOS entitlements, W^X configuration, or debug authorization checks.

Device acceptance: start a fresh guest through an authorized JIT-capable host, select Force JIT, and run the system test. Check the JIT-only overlay source and jit-overlay-kind=jit-only in Share Logs, successful coreclr_initialize return, managed runtime code-compiled=true, managed bridge/graphics/hooks tests, then launch tModLoader and exercise Calamity. If startup still fails, preserve the new cold-start trace and timestamp-matched crash report; do not classify the candidate as fixed. A CI build only qualifies packaging and host regressions, not iPad execution.

## Build 54 device result

The clean JIT-only overlay compiled and packaged successfully. On iPadOS 26.6 with the process debug flag set, the runtime still failed during coreclr_initialize with signal 10 (SIGBUS). The sampled fault PC was outside the recorded native runtime image executable ranges, while its LR was inside CoreCLR. The interpreter profile previously initialized successfully. This rules out mixed interpreter linkage as a sufficient explanation, but does not prove an executable-memory protection failure.

The next diagnostic candidate records loaded runtime image UUIDs and current/max mapping permissions for sampled PC and LR. CI preserves matching native symbols and DWARF files for offline symbolication without changing native feature flags or memory permissions. Do not treat this candidate as a JIT crash fix until device qualification succeeds.
