import UIKit
import Darwin

enum SystemQualification {
    static func run(state: IosLauncherState, mode: Int32) throws -> (URL, String) {
        let fm = FileManager.default
        let start = Date()
        var rows = [[String: Any]]()
        func check(_ name: String, _ body: () throws -> Bool) {
            let clock = ProcessInfo.processInfo.systemUptime
            let passed = (try? body()) == true
            rows.append(["name": name, "status": passed ? "PASS" : "FAIL",
                         "milliseconds": (ProcessInfo.processInfo.systemUptime - clock) * 1000])
        }
        let scratch = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try fm.createDirectory(at: scratch, withIntermediateDirectories: false)
        defer { try? fm.removeItem(at: scratch) }
        check("Converter synthetic fixtures") {
            tml_converter_synthetic_smoke(scratch.appendingPathComponent("converter").path) == 0
        }
        check("ZIP extraction") {
            guard let archive = Bundle.main.url(forResource: "qualification", withExtension: "zip") else { return false }
            let dest = scratch.appendingPathComponent("zip")
            try ZipExtractor.extract(zipURL: archive, to: dest)
            return try Data(contentsOf: dest.appendingPathComponent("probe.txt")) == Data("tML Pocket".utf8)
        }
        check("Save directory write and read") {
            let file = state.userdataDir.appendingPathComponent(".probe-" + UUID().uuidString)
            defer { try? fm.removeItem(at: file) }
            let bytes = Data("tML Pocket".utf8)
            try bytes.write(to: file, options: .withoutOverwriting)
            return try Data(contentsOf: file) == bytes
        }
        if let content = state.findTerrariaContent() {
            check("Desktop resource inventory") {
                try ContentInventory.validate(at: content, paths: ContentInventory.bundledPaths())
                return true
            }
        } else {
            rows.append(["name": "Desktop resource inventory", "status": "BLOCKED", "reason": "No baseline resource set detected"])
        }
        let managedFile = state.cacheDir.appendingPathComponent("qualification-managed.json")
        if fm.fileExists(atPath: managedFile.path) { try fm.removeItem(at: managedFile) }
        check("CoreCLR managed self-test") {
            tml_ios_run_selftest(Bundle.main.bundlePath, state.docsDir.path, state.cacheDir.path, mode) == 0
        }
        var runtime = "unknown"
        if let data = try? Data(contentsOf: managedFile),
           let managed = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
           let probes = managed["results"] as? [[String: String]] {
            rows.append(contentsOf: probes)
            runtime = managed["runtime"] as? String ?? runtime
        } else {
            rows.append(["name": "Managed probe report", "status": "FAIL"])
        }
        rows.append(["name": "Raw iOS resource conversion", "status": "UNSUPPORTED"])
        rows.append(["name": "World interaction, audio playback, save/reload and Calamity", "status": "REQUIRES DEVICE VERIFICATION"])
        var system = utsname()
        uname(&system)
        let model = withUnsafeBytes(of: &system.machine) { String(decoding: $0.prefix(while: { $0 != 0 }), as: UTF8.self) }
        let free = try fm.attributesOfFileSystem(forPath: state.docsDir.path)[.systemFreeSize] as? NSNumber
        let report: [String: Any] = [
            "schema": 1, "started": ISO8601DateFormatter().string(from: start),
            "seconds": -start.timeIntervalSinceNow, "hardware": model, "os": UIDevice.current.systemVersion,
            "build": Bundle.main.object(forInfoDictionaryKey: "CFBundleVersion") ?? "unknown",
            "commit": Bundle.main.object(forInfoDictionaryKey: "TMLCommit") ?? "unknown",
            "runtimeSource": (try? String(contentsOf: Bundle.main.bundleURL.appendingPathComponent("runtime/runtime-source.txt"), encoding: .utf8).trimmingCharacters(in: .whitespacesAndNewlines)) ?? "unknown",
            "runtime": runtime, "tmlVersion": state.installedTmlVersion() ?? "missing",
            "inventoryProfileTested": ContentInventory.profile, "jitDebugFlag": tml_ios_is_jit_enabled() != 0,
            "requestedInterpMode": mode, "physicalMemoryBytes": tml_ios_physical_memory_bytes(),
            "availableProcessMemoryBytes": tml_ios_available_memory_bytes(),
            "processFootprintKiB": tml_pocket_bridge_recent_process_pss_kib(), "freeStorageBytes": free as Any? ?? NSNull(),
            "mods": state.listMods().map { ["name": $0["id"] ?? "", "version": $0["version"] ?? "unknown"] },
            "results": rows
        ]
        let folder = state.docsDir.appendingPathComponent("Diagnostics", isDirectory: true)
        try fm.createDirectory(at: folder, withIntermediateDirectories: true)
        let url = folder.appendingPathComponent("system-" + UUID().uuidString + ".json")
        try JSONSerialization.data(withJSONObject: report, options: [.prettyPrinted, .sortedKeys]).write(to: url, options: .atomic)
        return (url, rows.map { "\($0["status"] ?? "?")  \($0["name"] ?? "?")" }.joined(separator: "\n"))
    }
}
