# Known issues and troubleshooting

| Symptom | Evidence and next diagnostic |
| --- | --- |
| No installed Terraria app found | Use the Files picker with owned exported resources. Raw App Store app inspection is unavailable. |
| Content import rejected | Read the missing/invalid path list and compare the selected edition and release. A partial export or raw Unity assets cannot satisfy the desktop inventory. |
| Old installation disappeared on a historical build | Preserve any games/.backup-* directories before changing the installation. Earlier versions used anonymous backups. New imports swap the live and staged directories atomically. |
| UnknownVerificationOS | The upstream desktop installation verifier has no qualified iOS path. Record the edition and release; do not classify resource presence as proof of ownership. |
| Missing modDependency / unsupported IL modification | Check the exact .tmod release and dependency set. Use a test profile; a skipped mechanic invalidates the gameplay qualification. |
| Runtime reports initialization failure | Export the JSON report. Record runtime selection, JIT probe status, build and process memory; restart fully before changing runtime mode. |
| Runner never acquired | Inspect the Actions check annotation. Retry on a listed alternative host when available. Source edits do not resolve capacity incidents. |
| Files picker does not appear in LiveContainer | Review the guest's Fix File Picker setting in LiveContainer and retry. |
| A test or launcher stops advancing | After restarting the guest, use the diagnostics sheet's Share Logs or copy the partial JSON and runtime checkpoint logs from Documents/Diagnostics. A watchdog report may identify a blocked phase. |
| Build 10 stops at `coreclr-initialize` | Use the updated candidate in a fresh LiveContainer process. Select No-JIT, run the system tests, and retain the current `qualification-runtime.log` if it stalls. The return checkpoint distinguishes a managed failure from a cold-start failure. |
| Build 12 stops at `native-bridge` | The device returned successfully from cold CoreCLR startup. Retest with the candidate that publishes display metrics ahead of the worker probe and records separate display, thermal and memory stages. |
| Build 14 stops after `native-bridge-complete` | CoreCLR and all three bridge calls completed. The updated qualification records each result in the native log and runs the graphics and audio probes before the hook phase. |
| Build 16 stops at `prepared-hooks` | CoreCLR, the managed bridge, SDL, Metal, and FAudio initialized on the iPad in interpreter mode. The updated probe scopes its changes to the test slot and checkpoints registration, binder entry, delegate calls, and cleanup. A completed baseline report can be shared if the hook phase stalls. |
| tModLoader v2026.10.3.1 selected with the 1.4.4.9 resource profile | This release requires Terraria 1.4.5.8. For the first 1.4.4.9 launch qualification, select v2025.12.3.0 in the iOS catalog or import its official ZIP. |
