import UIKit
import Darwin

enum SystemQualification {
    private enum RuntimePhase: Int32 {
        case core, graphics, hooks

        var title: String {
            switch self {
            case .core: return "CoreCLR and managed bridge probes"
            case .graphics: return "SDL, Metal and FAudio probes"
            case .hooks: return "Managed hook probes"
            }
        }
    }

    static func run(state: IosLauncherState, mode: Int32, progress: @escaping (String) -> Void,
                    completion: @escaping (Result<(URL, String), Error>) -> Void) {
        let started = Date()
        var system = utsname()
        uname(&system)
        let model = withUnsafeBytes(of: &system.machine) { String(decoding: $0.prefix(while: { $0 != 0 }), as: UTF8.self) }
        let bundle = Bundle.main
        let diagnostics = state.docsDir.appendingPathComponent("Diagnostics", isDirectory: true)
        let runID = UUID().uuidString
        let url = diagnostics.appendingPathComponent("system-\(runID).json")
        let checkpoint = diagnostics.appendingPathComponent("qualification-runtime.log")
        let installedTml = state.installedTmlVersion()
        // The native host now honors the requested profile or fails before loading it.
        let effectiveMode = mode
        let runtimeSourcePath = effectiveMode == 0 ? "runtime/runtime-source.txt" : "runtime/interpreter/runtime-source.txt"
        let report: [String: Any] = [
            "schema": 2, "started": ISO8601DateFormatter().string(from: started), "hardware": model,
            "os": UIDevice.current.systemVersion, "build": bundle.object(forInfoDictionaryKey: "CFBundleVersion") ?? "unknown",
            "commit": bundle.object(forInfoDictionaryKey: "TMLCommit") ?? "unknown",
            "runtimeSource": (try? String(contentsOf: bundle.bundleURL.appendingPathComponent(runtimeSourcePath), encoding: .utf8)
                .trimmingCharacters(in: .whitespacesAndNewlines)) ?? "unknown",
            "runtimeFlavor": effectiveMode == 0 ? "jit" : "interpreter",
            "tmlVersion": installedTml ?? "missing",
            "tmlTargetTerrariaVersion": installedTml.flatMap(TmlReleaseProfile.terrariaVersion(for:)) ?? "unknown",
            "qualificationTmlTag": TmlReleaseProfile.baselineTag,
            "inventoryProfileTested": ContentInventory.profile, "requestedInterpMode": mode,
            "physicalMemoryBytes": tml_ios_physical_memory_bytes(),
            "mods": state.listMods().map { ["name": $0["id"] ?? "", "version": $0["version"] ?? "unknown"] }
        ]
        DispatchQueue.global(qos: .userInitiated).async {
            let fm = FileManager.default
            var rows = [[String: Any]]()
            var baselineResultsRecorded = false
            func checkpointLog() -> String {
                (try? String(contentsOf: checkpoint, encoding: .utf8)) ?? ""
            }
            func write(_ phase: String) throws {
                let log = checkpointLog()
                let (runtime, probes) = QualificationLog.read(log, since: started)
                var data = report
                data["phase"] = phase
                data["baselineResultsRecorded"] = baselineResultsRecorded
                data["seconds"] = -started.timeIntervalSinceNow
                data["results"] = rows + probes.map { $0 as [String: Any] }
                data["runtime"] = runtime ?? "unknown"
                data["jitDebugFlag"] = tml_ios_is_jit_enabled() != 0
                data["availableProcessMemoryBytes"] = tml_ios_available_memory_bytes()
                data["processFootprintKiB"] = tml_pocket_bridge_recent_process_pss_kib()
                data["freeStorageBytes"] = (try? fm.attributesOfFileSystem(forPath: state.docsDir.path)[.systemFreeSize]) ?? NSNull()
                data["runtimeCheckpoints"] = log
                try JSONSerialization.data(withJSONObject: data, options: [.prettyPrinted, .sortedKeys]).write(to: url, options: .atomic)
            }
            func stage(_ value: String) throws {
                try write(value)
                DispatchQueue.main.async { progress(value) }
            }
            func check(_ name: String, _ body: () throws -> Bool) throws {
                try stage(name)
                let clock = ProcessInfo.processInfo.systemUptime
                let passed = (try? body()) == true
                rows.append(["name": name, "status": passed ? "PASS" : "FAIL",
                             "milliseconds": (ProcessInfo.processInfo.systemUptime - clock) * 1000])
            }
            func finish() throws -> (URL, String) {
                rows.append(["name": "Raw iOS resource conversion", "status": "UNSUPPORTED"])
                rows.append(["name": "World interaction, audio playback, save/reload and Calamity", "status": "REQUIRES DEVICE VERIFICATION"])
                try write("Complete")
                let (_, probes) = QualificationLog.read(checkpointLog(), since: started)
                return (url, (rows + probes.map { $0 as [String: Any] }).map {
                    "\($0["status"] ?? "?")  \($0["name"] ?? "?")"
                }.joined(separator: "\n"))
            }
            func runProbe(_ phase: RuntimePhase) throws -> Bool {
                try stage(phase.title)
                let previousCount = QualificationLog.read(checkpointLog(), since: started).probes.count
                let now = ProcessInfo.processInfo.systemUptime
                let run = {
                    tml_ios_run_selftest(bundle.bundlePath, state.docsDir.path, state.cacheDir.path, mode, phase.rawValue)
                }
                let rc = phase == .graphics ? DispatchQueue.main.sync(execute: run) : run()
                let newProbes = QualificationLog.read(checkpointLog(), since: started).probes.dropFirst(previousCount)
                let passed = rc == 0 && !newProbes.isEmpty && newProbes.allSatisfy { $0["status"] != "FAIL" }
                rows.append(["name": phase.title, "status": passed ? "PASS" : "FAIL",
                             "exitCode": rc, "milliseconds": (ProcessInfo.processInfo.systemUptime - now) * 1000])
                // Negative codes are native host failures. A completed managed
                // probe can fail while later independent probes still run.
                return rc >= 0
            }

            let watchdogFile = diagnostics.appendingPathComponent("watchdog-\(runID).json")
            let watchdog = DispatchSource.makeTimerSource(queue: DispatchQueue.global(qos: .utility))
            // The watchdog reports a stalled phase independently of the UI and never
            // cancels an in-process CoreCLR or Metal call.
            watchdog.schedule(deadline: .now() + 30, repeating: .seconds(10))
            watchdog.setEventHandler {
                guard let saved = try? Data(contentsOf: url),
                      var pending = try? JSONSerialization.jsonObject(with: saved) as? [String: Any],
                      let phase = pending["phase"] as? String, phase != "Complete" else { return }
                let phaseDate = (try? url.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate
                let stageDate = (try? checkpoint.resourceValues(forKeys: [.contentModificationDateKey]))?.contentModificationDate
                let last = max(phaseDate ?? started, stageDate ?? started)
                guard Date().timeIntervalSince(last) >= 30 else { return }
                pending["waitingSeconds"] = Date().timeIntervalSince(last)
                let log = checkpointLog()
                let (runtime, probes) = QualificationLog.read(log, since: started)
                let previous = pending["results"] as? [[String: Any]] ?? []
                pending["results"] = previous.filter { $0["source"] as? String != "runtime" } + probes.map { $0 as [String: Any] }
                if phase == RuntimePhase.hooks.title {
                    var results = pending["results"] as? [[String: Any]] ?? []
                    results.append(["name": phase, "status": "BLOCKED", "reason": "Runtime call has yet to return"])
                    pending["results"] = results
                }
                if let runtime = runtime { pending["runtime"] = runtime }
                pending["runtimeCheckpoints"] = log
                if let data = try? JSONSerialization.data(withJSONObject: pending, options: [.prettyPrinted, .sortedKeys]) {
                    try? data.write(to: watchdogFile, options: .atomic)
                }
                DispatchQueue.main.async { progress("\(phase) is still running. Use Share Logs to export the last checkpoint.") }
            }
            watchdog.resume()
            do {
                try fm.createDirectory(at: diagnostics, withIntermediateDirectories: true)
                let scratch = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString)
                try fm.createDirectory(at: scratch, withIntermediateDirectories: false)
                defer { try? fm.removeItem(at: scratch) }

                try check("Converter synthetic fixtures") {
                    tml_converter_synthetic_smoke(scratch.appendingPathComponent("converter").path) == 0
                }
                try check("ZIP extraction") {
                    guard let archive = bundle.url(forResource: "qualification", withExtension: "zip") else { return false }
                    let dest = scratch.appendingPathComponent("zip")
                    try ZipExtractor.extract(zipURL: archive, to: dest)
                    return try Data(contentsOf: dest.appendingPathComponent("probe.txt")) == Data("tML Pocket".utf8)
                }
                try check("Save directory write and read") {
                    let file = state.userdataDir.appendingPathComponent(".probe-" + UUID().uuidString)
                    defer { try? fm.removeItem(at: file) }
                    let bytes = Data("tML Pocket".utf8)
                    try bytes.write(to: file, options: .withoutOverwriting)
                    return try Data(contentsOf: file) == bytes
                }
                if let tag = installedTml, let issue = TmlReleaseProfile.incompatibility(for: tag) {
                    rows.append(["name": "tModLoader release target", "status": "UNSUPPORTED", "reason": issue])
                } else if let tag = installedTml, TmlReleaseProfile.terrariaVersion(for: tag) != nil {
                    rows.append(["name": "tModLoader release target", "status": "PASS"])
                } else {
                    rows.append(["name": "tModLoader release target", "status": "BLOCKED",
                                 "reason": "No verified release tag. Use the catalog's qualification baseline."])
                }
                if let content = state.findTerrariaContent() {
                    try check("Desktop resource inventory") {
                        try ContentInventory.validate(at: content, paths: ContentInventory.bundledPaths())
                        return true
                    }
                } else {
                    rows.append(["name": "Desktop resource inventory", "status": "BLOCKED", "reason": "No baseline resource set detected"])
                }

                try stage("CoreCLR native startup")
                let bootStarted = ProcessInfo.processInfo.systemUptime
                let bootRC = DispatchQueue.main.sync {
                    AppDelegate.publishNativeDisplaySize()
                    return tml_ios_prepare_runtime(bundle.bundlePath, state.docsDir.path, state.cacheDir.path, mode, 1)
                }
                rows.append(["name": "CoreCLR native startup", "status": bootRC == 0 ? "PASS" : "FAIL",
                             "exitCode": bootRC, "milliseconds": (ProcessInfo.processInfo.systemUptime - bootStarted) * 1000])
                if bootRC != 0 {
                    rows.append(["name": "Managed, graphics, and audio probes", "status": "SKIPPED",
                                 "reason": String(cString: tml_ios_last_error())])
                    watchdog.cancel()
                    let report = try finish()
                    DispatchQueue.main.async { completion(.success(report)) }
                    return
                }

                var hostHealthy = true
                for phase in [RuntimePhase.core, .graphics] {
                    if hostHealthy {
                        hostHealthy = try runProbe(phase)
                    } else {
                        rows.append(["name": phase.title, "status": "SKIPPED", "reason": "Native host call failed"])
                    }
                }
                baselineResultsRecorded = true
                if hostHealthy {
                    // runProbe publishes the completed baseline in the report before running hooks.
                    _ = try runProbe(.hooks)
                } else {
                    rows.append(["name": RuntimePhase.hooks.title, "status": "SKIPPED", "reason": "Native host call failed"])
                }
                watchdog.cancel()
                let report = try finish()
                DispatchQueue.main.async { completion(.success(report)) }
            } catch {
                watchdog.cancel()
                DispatchQueue.main.async { completion(.failure(error)) }
            }
        }
    }
}
