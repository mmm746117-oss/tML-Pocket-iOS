import UIKit
import Darwin

enum SystemQualification {
    static func run(state: IosLauncherState, mode: Int32, progress: @escaping (String) -> Void,
                    completion: @escaping (Result<(URL, String), Error>) -> Void) {
        let fm = FileManager.default
        let started = Date()
        var system = utsname()
        uname(&system)
        let model = withUnsafeBytes(of: &system.machine) { String(decoding: $0.prefix(while: { $0 != 0 }), as: UTF8.self) }
        let bundle = Bundle.main
        let diagnostics = state.docsDir.appendingPathComponent("Diagnostics", isDirectory: true)
        let runID = UUID().uuidString
        let url = diagnostics.appendingPathComponent("system-\(runID).json")
        let checkpoint = diagnostics.appendingPathComponent("qualification-runtime.log")
        let report: [String: Any] = [
            "schema": 2, "started": ISO8601DateFormatter().string(from: started), "hardware": model,
            "os": UIDevice.current.systemVersion, "build": bundle.object(forInfoDictionaryKey: "CFBundleVersion") ?? "unknown",
            "commit": bundle.object(forInfoDictionaryKey: "TMLCommit") ?? "unknown",
            "runtimeSource": (try? String(contentsOf: bundle.bundleURL.appendingPathComponent("runtime/runtime-source.txt"), encoding: .utf8)
                .trimmingCharacters(in: .whitespacesAndNewlines)) ?? "unknown",
            "tmlVersion": state.installedTmlVersion() ?? "missing",
            "inventoryProfileTested": ContentInventory.profile, "requestedInterpMode": mode,
            "physicalMemoryBytes": tml_ios_physical_memory_bytes(),
            "mods": state.listMods().map { ["name": $0["id"] ?? "", "version": $0["version"] ?? "unknown"] }
        ]
        DispatchQueue.global(qos: .userInitiated).async {
            var rows = [[String: Any]]()
            var runtime = "unknown"
            func write(_ phase: String) throws {
                var data = report
                data["phase"] = phase
                data["seconds"] = -started.timeIntervalSinceNow
                data["results"] = rows
                data["runtime"] = runtime
                data["jitDebugFlag"] = tml_ios_is_jit_enabled() != 0
                data["availableProcessMemoryBytes"] = tml_ios_available_memory_bytes()
                data["processFootprintKiB"] = tml_pocket_bridge_recent_process_pss_kib()
                data["freeStorageBytes"] = (try? fm.attributesOfFileSystem(forPath: state.docsDir.path)[.systemFreeSize]) ?? NSNull()
                data["runtimeCheckpoints"] = (try? String(contentsOf: checkpoint, encoding: .utf8)) ?? ""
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
            @discardableResult
            func result(_ filename: String, name: String, rc: Int32, seconds: Double) -> Bool {
                let path = state.cacheDir.appendingPathComponent(filename)
                let bytes = try? Data(contentsOf: path)
                let managed = bytes.flatMap { (try? JSONSerialization.jsonObject(with: $0)) as? [String: Any] }
                let probes = managed?["results"] as? [[String: String]]
                let passed = rc == 0 && probes?.isEmpty == false
                rows.append(["name": name, "status": passed ? "PASS" : "FAIL",
                             "exitCode": rc, "milliseconds": seconds * 1000])
                if let probes = probes { rows.append(contentsOf: probes) }
                runtime = managed?["runtime"] as? String ?? runtime
                return passed
            }
            func finish() throws -> (URL, String) {
                rows.append(["name": "Raw iOS resource conversion", "status": "UNSUPPORTED"])
                rows.append(["name": "World interaction, audio playback, save/reload and Calamity", "status": "REQUIRES DEVICE VERIFICATION"])
                try write("Complete")
                return (url, rows.map { "\($0["status"] ?? "?")  \($0["name"] ?? "?")" }.joined(separator: "\n"))
            }
            func runtimeProbe(graphics: Int32) -> (Int32, Double) {
                let now = ProcessInfo.processInfo.systemUptime
                let rc = tml_ios_run_selftest(bundle.bundlePath, state.docsDir.path, state.cacheDir.path, mode, graphics)
                return (rc, ProcessInfo.processInfo.systemUptime - now)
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
                pending["runtimeCheckpoints"] = (try? String(contentsOf: checkpoint, encoding: .utf8)) ?? ""
                if let data = try? JSONSerialization.data(withJSONObject: pending, options: [.prettyPrinted, .sortedKeys]) {
                    try? data.write(to: watchdogFile, options: .atomic)
                }
                DispatchQueue.main.async { progress("\(phase) is still running. If it stays here, restart the guest and share Diagnostics.") }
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
                if let content = state.findTerrariaContent() {
                    try check("Desktop resource inventory") {
                        try ContentInventory.validate(at: content, paths: ContentInventory.bundledPaths())
                        return true
                    }
                } else {
                    rows.append(["name": "Desktop resource inventory", "status": "BLOCKED", "reason": "No baseline resource set detected"])
                }

                let headlessFile = "qualification-headless.json"
                let graphicsFile = "qualification-graphics.json"
                for name in [headlessFile, graphicsFile] { try? fm.removeItem(at: state.cacheDir.appendingPathComponent(name)) }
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

                try stage("CoreCLR and managed probes")
                let (rc, elapsed) = runtimeProbe(graphics: 0)
                if !result(headlessFile, name: "CoreCLR and managed probes", rc: rc, seconds: elapsed) {
                    rows.append(["name": "SDL, Metal and FAudio probes", "status": "SKIPPED", "reason": "Managed phase failed"])
                    watchdog.cancel()
                    let report = try finish()
                    DispatchQueue.main.async { completion(.success(report)) }
                    return
                }
                try stage("SDL, Metal and FAudio probes")
                DispatchQueue.main.async {
                    let (graphicsRC, graphicsSeconds) = runtimeProbe(graphics: 1)
                    result(graphicsFile, name: "SDL, Metal and FAudio probes", rc: graphicsRC, seconds: graphicsSeconds)
                    watchdog.cancel()
                    do { completion(.success(try finish())) }
                    catch { completion(.failure(error)) }
                }
            } catch {
                watchdog.cancel()
                DispatchQueue.main.async { completion(.failure(error)) }
            }
        }
    }
}
