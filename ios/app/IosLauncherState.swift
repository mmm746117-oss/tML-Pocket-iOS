import Foundation
import UIKit

/// Shared state, storage, mod/patch/release management, and CoreCLR launch coordination
/// backing both the Milestone 2 React WKWebView launcher and the native Diagnostics sheet.
final class IosLauncherState {
    static let shared = IosLauncherState()

    struct CachedRelease {
        let id: String
        let tag: String
        let name: String
        let preview: Bool
        let size: Int64
        let downloadURL: String

        var catalogItem: [String: Any] {
            var item: [String: Any] = ["id": id, "tag": tag, "name": name, "preview": preview, "size": size]
            if let target = TmlReleaseProfile.terrariaVersion(for: tag) { item["terrariaVersion"] = target }
            if TmlReleaseProfile.canonicalTag(tag) == TmlReleaseProfile.baselineTag {
                item["qualificationBaseline"] = true
            }
            return item
        }
    }

    private static let baselineRelease = CachedRelease(id: "ios-qualification-baseline",
        tag: TmlReleaseProfile.baselineTag, name: "tModLoader \(TmlReleaseProfile.baselineTag)",
        preview: false, size: 0, downloadURL: TmlReleaseProfile.downloadURL)

    let docsDir: URL
    let cacheDir: URL
    let gamesDir: URL
    let tmlDir: URL
    let terrariaDir: URL
    let userdataDir: URL
    let modsDir: URL
    let modPacksDir: URL
    let settingsFile: URL

    private var resourceStore: TerrariaResourceStore {
        TerrariaResourceStore(documentsDirectory: docsDir)
    }

    private let stateQueue = DispatchQueue(label: "app.com.tmlpocket.ios.launcher.state")
    private var modCache: [URL: (size: Int, modified: Date, metadata: TmodHeader?)] = [:]
    private var logLines: [String] = []
    private var preferences: [String: Any] = [:]
    private var releaseCache: [String: CachedRelease] = [:]
    private var activeDownloadTask: URLSessionDownloadTask?
    private var downloadProgressObservation: NSKeyValueObservation?
    private var cancellationRequested = false
    private var cancelFlag: Bool {
        get { stateQueue.sync { cancellationRequested } }
        set { stateQueue.sync { cancellationRequested = newValue } }
    }

    // Live operation state mirrored into NativeSnapshot.
    var busy = false
    var operation = "state"
    var statusMessage = "Ready"
    var progressPercent = -1
    var lastError: String?
    var launchStage: String?
    var onSnapshotChanged: (() -> Void)?
    var onLogAppended: ((String) -> Void)?

    private init() {
        let fm = FileManager.default
        self.docsDir = fm.urls(for: .documentDirectory, in: .userDomainMask)[0]
        self.cacheDir = fm.urls(for: .cachesDirectory, in: .userDomainMask)[0]
        self.gamesDir = docsDir.appendingPathComponent("games", isDirectory: true)
        self.tmlDir = gamesDir.appendingPathComponent("tmodloader", isDirectory: true)
        self.terrariaDir = gamesDir.appendingPathComponent("terraria", isDirectory: true)
        self.userdataDir = docsDir.appendingPathComponent("userdata", isDirectory: true)
        self.modsDir = userdataDir.appendingPathComponent("Mods", isDirectory: true)
        self.modPacksDir = userdataDir.appendingPathComponent("ModPacks", isDirectory: true)
        self.settingsFile = docsDir.appendingPathComponent("launcher-settings.json")

        try? fm.createDirectory(at: tmlDir, withIntermediateDirectories: true)
        try? fm.createDirectory(at: terrariaDir.appendingPathComponent("Content", isDirectory: true), withIntermediateDirectories: true)
        try? fm.createDirectory(at: modsDir, withIntermediateDirectories: true)
        try? fm.createDirectory(at: modPacksDir, withIntermediateDirectories: true)

        // Clean up any abandoned import/backup staging folders from an interrupted run.
        if let stale = try? fm.contentsOfDirectory(at: gamesDir, includingPropertiesForKeys: nil) {
            for item in stale where item.lastPathComponent.hasPrefix(".import-") {
                try? fm.removeItem(at: item)
            }
        }

        loadPreferences()
    }

    func prepareRuntime(mode: Int32, completion: @escaping (String?) -> Void) {
        // Give UIKit a frame to display the startup label before entering the native host.
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.05) {
            AppDelegate.publishNativeDisplaySize()
            let rc = tml_ios_prepare_runtime(Bundle.main.bundlePath, self.docsDir.path, self.cacheDir.path, mode, 0)
            let error = String(cString: tml_ios_last_error())
            let message = rc == 0 ? nil : error.isEmpty ? "CoreCLR initialization failed (\(rc)). See Diagnostics." : error
            completion(message)
        }
    }

    func prepareGame(assembly: URL, content: URL, mode: Int32,
                     progress: @escaping (String, String, Int) -> Void,
                     completion: @escaping (String?) -> Void) {
        prepareRuntime(mode: mode) { failure in
            if let failure = failure {
                completion(failure)
                return
            }
            progress("Preparing tModLoader", "Checking prepared game assemblies…", -1)
            let bundlePath = Bundle.main.bundlePath
            let docsPath = self.docsDir.path
            let cachePath = self.cacheDir.path
            let preparationThread = Thread {
                autoreleasepool {
                    // CoreCLR is already initialized. Only filesystem/managed preparation
                    // runs here; SDL registration and the game entry point remain on UIKit.
                    let rc = tml_ios_prepare_game(bundlePath, docsPath, cachePath,
                                                  assembly.path, content.path, mode)
                    let error = String(cString: tml_ios_last_error())
                    let failure = rc == 0 ? nil : error.isEmpty
                        ? "Game assembly preparation failed (\(rc)). See Diagnostics."
                        : error
                    DispatchQueue.main.async {
                        if let failure = failure {
                            completion(failure)
                            return
                        }
                        progress("Launching tModLoader", "Starting game graphics…", -1)
                        // Let UIKit paint the final preparation state before game entry.
                        DispatchQueue.main.asyncAfter(deadline: .now() + 0.05) {
                            completion(nil)
                        }
                    }
                }
            }
            // This thread enters CoreCLR from native code; the runtime's default
            // managed-thread stack setting cannot enlarge a preexisting GCD stack.
            preparationThread.name = "tML game preparation"
            preparationThread.qualityOfService = .userInitiated
            preparationThread.stackSize = 8 * 1024 * 1024
            preparationThread.start()
        }
    }

    // MARK: - Logging

    func appendLog(_ line: String) {
        stateQueue.sync {
            logLines.append(line)
            if logLines.count > 500 {
                logLines.removeFirst(logLines.count - 500)
            }
        }
        DispatchQueue.main.async { [weak self] in
            self?.onLogAppended?(line)
        }
    }

    func currentLogLines() -> [String] {
        return stateQueue.sync { logLines }
    }

    private var runtimeCrashDirectory: URL {
        docsDir.appendingPathComponent("Diagnostics/CoreCLR", isDirectory: true)
    }

    func latestRuntimeCrashReport() -> URL? {
        let keys: [URLResourceKey] = [.isRegularFileKey, .isSymbolicLinkKey, .contentModificationDateKey]
        // CoreCLR stores reports below a hidden .dotnet directory.
        guard let files = FileManager.default.enumerator(at: runtimeCrashDirectory,
                includingPropertiesForKeys: keys) else { return nil }
        var latest: (url: URL, modified: Date)?
        for case let path as URL in files where path.lastPathComponent.hasSuffix(".crashreport.json") {
            guard let values = try? path.resourceValues(forKeys: Set(keys)),
                  values.isRegularFile == true, values.isSymbolicLink != true,
                  let modified = values.contentModificationDate else { continue }
            if latest.map({ modified > $0.modified }) ?? true {
                latest = (path, modified)
            }
        }
        return latest?.url
    }

    func fullDiagnosticReport() -> String {
        let build = (Bundle.main.infoDictionary?["CFBundleVersion"] as? String) ?? "?"
        let debugged = tml_ios_is_jit_enabled() != 0 ? "set" : "clear"
        let availGB = Double(tml_ios_available_memory_bytes()) / (1024.0 * 1024.0 * 1024.0)
        let physGB = Double(tml_ios_physical_memory_bytes()) / (1024.0 * 1024.0 * 1024.0)
        let usedMB = Double(tml_pocket_bridge_recent_process_pss_kib()) / 1024.0
        var out = String(
            format: "Device: %@ (iOS %@)\nBuild: #%@\nProcess debug flag (CS_DEBUGGED): %@\nRAM: %.2f GB avail / %.2f GB phys (App: %.0f MB)\n",
            UIDevice.current.model,
            UIDevice.current.systemVersion,
            build,
            debugged,
            availGB,
            physGB,
            usedMB
        )
        let content = findTerrariaContent()
        out += "\n--- TERRARIA RESOURCES ---\n"
        out += "Desktop import: \(terrariaDir.path)\n"
        out += "Desktop source: \(readPreferences()["terrariaSource"] as? String ?? "unknown")\n"
        out += "Selected Content: \(content?.path ?? "not detected")\n"
        out += "Windows executable: \(findTerrariaExecutable(content: content)?.path ?? "not found beside Content")\n"
        out += "Mobile IPA preparation: \(preparedMobileDir.path)\n"
        out += "Mobile IPA resources present: \(resourceStore.hasResources(.mobileIPA)); not selected for desktop launch\n"
        out += "Executable presence does not certify version or ownership; tModLoader verifies file contents at launch.\n"
        out += "\n--- LAUNCHER LOG ---\n"
        out += currentLogLines().joined(separator: "\n")
        let runtimeLog = userdataDir.appendingPathComponent("dotnet-runtime.log")
        if let fileText = try? String(contentsOf: runtimeLog, encoding: .utf8), !fileText.isEmpty {
            out += "\n\n--- dotnet-runtime.log (previous and current sessions) ---\n" + String(fileText.suffix(12000))
        }
        for name in ["qualification-runtime.log", "launch-runtime.log", "coreclr-jit-startup.log", "coreclr-interpreter-startup.log"] {
            let path = docsDir.appendingPathComponent("Diagnostics").appendingPathComponent(name)
            if let stages = try? String(contentsOf: path, encoding: .utf8), !stages.isEmpty {
                let limit = name == "coreclr-jit-startup.log" ? 96000 : (name == "launch-runtime.log" ? 16000 : 8000)
                out += "\n\n--- " + name + " ---\n"
                if name == "coreclr-jit-startup.log", stages.count > limit {
                    out += String(stages.prefix(8000)) + "\n[Middle of image list omitted]\n" + String(stages.suffix(limit - 8000))
                } else {
                    out += String(stages.suffix(limit))
                }
            }
        }
        out += "\n\n--- Latest available CoreCLR crash report ---\n"
        if let report = latestRuntimeCrashReport() {
            out += "File: \(report.lastPathComponent)\n"
            if let modified = try? report.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate {
                out += "Modified: \(ISO8601DateFormatter().string(from: modified))\n"
            }
            out += "This report may describe an earlier launch; compare its timestamp with the launch log.\n"
            do {
                let handle = try FileHandle(forReadingFrom: report)
                defer { try? handle.close() }
                // Keep a text-only export useful when the separate JSON attachment
                // is omitted, without reading an arbitrarily large crash file.
                let limit = 64 * 1024
                let data = try handle.read(upToCount: limit + 1) ?? Data()
                out += String(decoding: data.prefix(limit), as: UTF8.self)
                if data.count > limit {
                    out += "\n[Report truncated at 64 KiB. Share Logs also attaches the complete JSON file.]\n"
                }
            } catch {
                out += "Could not read the report: \(error.localizedDescription)\n"
            }
        } else {
            out += "No CoreCLR crash report was found. The checkpoint log alone does not identify why the process exited.\n"
        }
        return out
    }

    // MARK: - Preferences

    private func defaultPreferences() -> [String: Any] {
        let availBytes = tml_ios_available_memory_bytes()
        let constrained = availBytes > 0 && availBytes < UInt64(2500) * 1024 * 1024
        return [
            "theme": "system",
            "renderResolutionPercent": constrained ? 80 : 100,
            "fixed1080p": false,
            "managedMemoryMode": constrained ? "aggressive" : "balanced",
            "managedHeapLimitMiB": 0,
            "controlTextureSource": "drawn",
            "iosRuntimeMode": "auto",
            "iosPerfPreset": constrained ? "low-end" : "recommended",
            "noticeAccepted": true,
            "enabledPatches": ["mobile-perf"]
        ]
    }

    private func loadPreferences() {
        var merged = defaultPreferences()
        if let data = try? Data(contentsOf: settingsFile),
           let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] {
            for (k, v) in obj {
                merged[k] = v
            }
        }
        preferences = merged
    }

    private func persistPreferences() {
        if let data = try? JSONSerialization.data(withJSONObject: preferences, options: [.prettyPrinted]) {
            try? data.write(to: settingsFile, options: .atomic)
        }
    }

    func readPreferences() -> [String: Any] {
        return stateQueue.sync { preferences }
    }

    func updatePreferences(_ patch: [String: Any]) {
        stateQueue.sync {
            for (k, v) in patch {
                if v is NSNull {
                    preferences.removeValue(forKey: k)
                } else {
                    preferences[k] = v
                }
            }
            persistPreferences()
        }
        notifySnapshotChanged()
    }

    var noticeAccepted: Bool {
        get { (readPreferences()["noticeAccepted"] as? Bool) ?? true }
        set { updatePreferences(["noticeAccepted": newValue]) }
    }

    var iosRuntimeMode: String {
        get { (readPreferences()["iosRuntimeMode"] as? String) ?? "auto" }
        set { updatePreferences(["iosRuntimeMode": newValue]) }
    }



    var iosPerfPreset: String {
        get { (readPreferences()["iosPerfPreset"] as? String) ?? "recommended" }
        set { updatePreferences(["iosPerfPreset": newValue]) }
    }

    // MARK: - Game Package Discovery

    func findTmlAssembly() -> URL? {
        let fm = FileManager.default
        let direct = tmlDir.appendingPathComponent("tModLoader.dll")
        if fm.fileExists(atPath: direct.path) { return direct }
        if let items = try? fm.contentsOfDirectory(at: tmlDir, includingPropertiesForKeys: nil) {
            for item in items {
                let nested = item.appendingPathComponent("tModLoader.dll")
                if fm.fileExists(atPath: nested.path) { return nested }
            }
        }
        return nil
    }

    func installedTmlVersion() -> String? {
        guard findTmlAssembly() != nil else { return nil }
        let versionFile = tmlDir.appendingPathComponent(".version")
        if let raw = try? String(contentsOf: versionFile, encoding: .utf8) {
            let text = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            if !text.isEmpty {
                return text
            }
        }
        return "Local release (version unknown)"
    }

    private func hasImagesContent(at candidate: URL) -> Bool {
        return ContentInventory.hasHeaders(ContentInventory.anchors, under: candidate)
    }

    func findTerrariaContent() -> URL? {
        let fm = FileManager.default
        let fastCandidates = [
            terrariaDir.appendingPathComponent("Content", isDirectory: true),
            terrariaDir
        ]
        for candidate in fastCandidates {
            if hasImagesContent(at: candidate) {
                return candidate
            }
        }
        let baseComponents = terrariaDir.standardizedFileURL.pathComponents.count
        if let enumerator = fm.enumerator(
            at: terrariaDir,
            includingPropertiesForKeys: [.isDirectoryKey],
            options: [.skipsHiddenFiles]
        ) {
            for case let url as URL in enumerator {
                let depth = url.standardizedFileURL.pathComponents.count - baseComponents
                if depth > 4 {
                    enumerator.skipDescendants()
                    continue
                }
                if url.lastPathComponent.lowercased() == "images" {
                    let vals = try? url.resourceValues(forKeys: [.isDirectoryKey])
                    if vals?.isDirectory == true,
                       hasImagesContent(at: url.deletingLastPathComponent()) {
                        return url.deletingLastPathComponent()
                    }
                }
            }
        }
        return nil
    }

    /// Match the verifier's preference for its versioned copy, then the original
    /// Windows executable beside the selected Content directory. Never load it.
    private func findTerrariaExecutable(content: URL?) -> URL? {
        let directory = content?.deletingLastPathComponent() ?? terrariaDir
        let names = ["Terraria_v\(TmlReleaseProfile.baselineTerraria).exe", "Terraria.exe"]
        return names.lazy.map { directory.appendingPathComponent($0) }.first { file in
            guard let values = try? file.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey]) else { return false }
            return values.isRegularFile == true && values.isSymbolicLink != true
        }
    }

    func logTerrariaSelection(content: URL) {
        let source = readPreferences()["terrariaSource"] as? String ?? "unknown"
        appendLog("[Resources] Desktop source=\(source); Content=\(content.path)")
        if let executable = findTerrariaExecutable(content: content) {
            appendLog("[Resources] Windows executable found: \(executable.path). File verification occurs during tModLoader startup; the executable is never run.")
        } else {
            appendLog("[Resources] Windows executable missing beside selected Content: \(content.deletingLastPathComponent().path)")
        }
        appendLog("[Resources] Mobile IPA preparation is separate and is not selected for this launch.")
    }

    private func resourceSnapshot(content: URL?) -> [String: Any] {
        let executable = findTerrariaExecutable(content: content)
        return [
            "desktopPresent": resourceStore.hasResources(.desktop),
            "desktopPath": terrariaDir.path,
            "desktopContentDetected": content != nil,
            "desktopContentPath": jsonNullable(content?.path),
            "desktopExecutablePresent": executable != nil,
            "desktopExecutablePath": jsonNullable(executable?.path),
            "desktopSource": jsonNullable(readPreferences()["terrariaSource"] as? String),
            "mobilePresent": resourceStore.hasResources(.mobileIPA),
            "mobilePath": preparedMobileDir.path
        ]
    }

    // MARK: - Mods & ModPacks

    private var enabledModsFile: URL { modsDir.appendingPathComponent("enabled.json") }

    func readEnabledModIds() -> Set<String> {
        guard let data = try? Data(contentsOf: enabledModsFile),
              let arr = try? JSONSerialization.jsonObject(with: data) as? [String] else {
            return []
        }
        return Set(arr)
    }

    private func writeEnabledModIds(_ ids: Set<String>) throws {
        let sorted = ids.sorted()
        let data = try JSONSerialization.data(withJSONObject: sorted, options: [.prettyPrinted])
        try FileManager.default.createDirectory(at: modsDir, withIntermediateDirectories: true)
        try data.write(to: enabledModsFile, options: .atomic)
    }

    private func modMetadata(_ url: URL, _ size: Int, _ modified: Date) -> TmodHeader? {
        if let cached = stateQueue.sync(execute: { modCache[url] }),
           cached.size == size && cached.modified == modified { return cached.metadata }
        let metadata = try? TmodHeader(url)
        stateQueue.sync { modCache[url] = (size, modified, metadata) }
        return metadata
    }

    func listMods() -> [[String: Any]] {
        let keys: Set<URLResourceKey> = [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey, .contentModificationDateKey]
        let items = (try? FileManager.default.contentsOfDirectory(at: modsDir, includingPropertiesForKeys: Array(keys))) ?? []
        let enabled = readEnabledModIds()
        var result = [[String: Any]]()
        for url in items where url.pathExtension.lowercased() == "tmod" {
            guard let vals = try? url.resourceValues(forKeys: keys), vals.isRegularFile == true, vals.isSymbolicLink != true else { continue }
            let filename = url.deletingPathExtension().lastPathComponent
            let size = vals.fileSize ?? 0, date = vals.contentModificationDate ?? .distantPast
            let meta = modMetadata(url, size, date)
            let id = meta?.name ?? filename
            var row: [String: Any] = ["id": id, "file": url.lastPathComponent, "title": meta?.title ?? filename,
                "version": meta?.version ?? "unknown", "loaderVersion": meta?.loaderVersion ?? "unknown",
                "author": meta?.author ?? "", "description": "", "deps": meta?.dependencies ?? [],
                "optionalDeps": meta?.optionalDependencies ?? [], "side": meta?.side ?? 0,
                "enabled": enabled.contains(id), "size": size, "changed": Int64(date.timeIntervalSince1970 * 1000)]
            if meta == nil { row["error"] = "Unrecognized mod metadata" }
            result.append(row)
        }
        let groups = Dictionary(grouping: result, by: { $0["id"] as? String ?? "" })
        for index in result.indices {
            let id = result[index]["id"] as? String ?? ""
            if groups[id]?.count != 1 { result[index]["error"] = "Multiple files declare the same mod name" }
            var dependencies = [[String: Any]]()
            for key in ["deps", "optionalDeps"] {
                for reference in result[index][key] as? [String] ?? [] {
                    let parts = reference.components(separatedBy: "@")
                    let name = parts[0].trimmingCharacters(in: .whitespaces)
                    let minimum = parts.count == 2 ? parts[1].trimmingCharacters(in: .whitespaces) : ""
                    let matches = groups[name] ?? []
                    let installed = matches.count == 1 && matches[0]["error"] == nil ? matches[0]["version"] as? String : nil
                    var status = enabled.contains(name) ? "enabled" : "disabled"
                    if installed == nil { status = "missing" }
                    else if !minimum.isEmpty, let version = TmodHeader.versionParts(installed ?? ""),
                            let needed = TmodHeader.versionParts(minimum), version.lexicographicallyPrecedes(needed) { status = "outdated" }
                    if parts.count > 2 || (!minimum.isEmpty && TmodHeader.versionParts(minimum) == nil) {
                        result[index]["error"] = "Unsupported dependency version in " + reference
                    }
                    dependencies.append(["name": name, "title": name, "requiredVersion": minimum, "installedVersion": installed ?? "",
                                         "optional": key == "optionalDeps", "status": status])
                }
            }
            result[index]["dependencies"] = dependencies
        }
        return result.sorted { ($0["id"] as? String ?? "") < ($1["id"] as? String ?? "") }
    }

    private func resolvedModSet(_ requested: Set<String>) throws -> Set<String> {
        let groups = Dictionary(grouping: listMods(), by: { $0["id"] as? String ?? "" })
        var queue = Array(requested), resolved = Set<String>()
        while let id = queue.popLast() {
            if !resolved.insert(id).inserted { continue }
            guard let rows = groups[id], rows.count == 1, rows[0]["error"] == nil else {
                throw ZipExtractor.ZipError.ioError("Missing, duplicate or invalid mod: " + id)
            }
            for dep in rows[0]["dependencies"] as? [[String: Any]] ?? [] where dep["optional"] as? Bool == false {
                let name = dep["name"] as? String ?? "unknown"
                if ["missing", "outdated"].contains(dep["status"] as? String ?? "") {
                    throw ZipExtractor.ZipError.ioError("\(id) requires \(name) \(dep["requiredVersion"] as? String ?? ""). Install a compatible version first.")
                }
                queue.append(name)
            }
        }
        return resolved
    }

    func countInstalledMods() -> Int {
        guard let items = try? FileManager.default.contentsOfDirectory(at: modsDir, includingPropertiesForKeys: nil) else {
            return 0
        }
        return items.filter { $0.pathExtension.lowercased() == "tmod" }.count
    }

    func checkEnabledModDependencies() throws {
        let enabled = readEnabledModIds()
        let missing = try resolvedModSet(enabled).subtracting(enabled)
        if !missing.isEmpty { throw ZipExtractor.ZipError.ioError("Enable required mods: " + missing.sorted().joined(separator: ", ")) }
    }

    func setModsEnabled(ids: [String], enabled: Bool) throws {
        let current = readEnabledModIds()
        if enabled {
            try writeEnabledModIds(current.union(resolvedModSet(Set(ids))))
        } else {
            try writeEnabledModIds(current.subtracting(ids))
        }
        notifySnapshotChanged()
    }

    func deleteMod(id: String) throws {
        let matches = listMods().filter { $0["id"] as? String == id }
        guard matches.count == 1, let filename = matches[0]["file"] as? String else {
            throw ZipExtractor.ZipError.ioError("Missing or ambiguous mod file")
        }
        let file = modsDir.appendingPathComponent(filename)
        var current = readEnabledModIds()
        current.remove(id)
        if try resolvedModSet(current).contains(id) { throw ZipExtractor.ZipError.ioError("Another enabled mod requires " + id) }
        try FileManager.default.removeItem(at: file)
        try writeEnabledModIds(current)
        notifySnapshotChanged()
    }

    func listModPacks() -> [[String: Any]] {
        let fm = FileManager.default
        guard let items = try? fm.contentsOfDirectory(at: modPacksDir, includingPropertiesForKeys: nil) else {
            return []
        }
        var packs: [[String: Any]] = []
        for url in items where url.pathExtension.lowercased() == "json" {
            let name = url.deletingPathExtension().lastPathComponent
            if let data = try? Data(contentsOf: url),
               let arr = try? JSONSerialization.jsonObject(with: data) as? [String] {
                packs.append(["name": name, "mods": arr])
            }
        }
        packs.sort { (($0["name"] as? String) ?? "") < (($1["name"] as? String) ?? "") }
        return packs
    }

    func saveModPack(name: String) throws -> [String: Any] {
        let clean = name.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: "/", with: "_")
            .replacingOccurrences(of: "..", with: "_")
        guard !clean.isEmpty else {
            throw NSError(domain: "tMLPocket", code: 1, userInfo: [NSLocalizedDescriptionKey: "Invalid pack name"])
        }
        let mods = readEnabledModIds().sorted()
        let data = try JSONSerialization.data(withJSONObject: mods, options: [.prettyPrinted])
        try FileManager.default.createDirectory(at: modPacksDir, withIntermediateDirectories: true)
        try data.write(to: modPacksDir.appendingPathComponent("\(clean).json"), options: .atomic)
        notifySnapshotChanged()
        return ["name": clean, "mods": mods]
    }

    func applyModPack(name: String) throws {
        let clean = (name as NSString).lastPathComponent
        let file = modPacksDir.appendingPathComponent("\(clean).json")
        let data = try Data(contentsOf: file)
        guard let arr = try JSONSerialization.jsonObject(with: data) as? [String] else {
            throw NSError(domain: "tMLPocket", code: 2, userInfo: [NSLocalizedDescriptionKey: "Invalid modpack JSON"])
        }
        try writeEnabledModIds(resolvedModSet(Set(arr)))
        notifySnapshotChanged()
    }

    func deleteModPack(name: String) throws {
        let clean = (name as NSString).lastPathComponent
        let file = modPacksDir.appendingPathComponent("\(clean).json")
        if FileManager.default.fileExists(atPath: file.path) {
            try FileManager.default.removeItem(at: file)
        }
        notifySnapshotChanged()
    }

    // MARK: - Built-in Patches

    func enabledPatchIds() -> Set<String> {
        let arr = (readPreferences()["enabledPatches"] as? [String]) ?? ["mobile-perf"]
        return Set(arr)
    }

    func listPatches() -> [[String: Any]] {
        let enabled = enabledPatchIds()
        let tmlVer = installedTmlVersion() ?? ""
        return [
            [
                "id": "mobile-perf",
                "name": "Mobile Performance Suite",
                "description": "Enables verified mobile optimizations (dust/gore/visual culling, tile batching, SIMD lighting, hot-loop pooling, thermal step-down) configurable in userdata/PerfConfig.json.",
                "version": "0.2.0",
                "targetVersion": tmlVer,
                "launchArguments": [String](),
                "builtin": true,
                "required": false,
                "enabled": enabled.contains("mobile-perf")
            ],
            [
                "id": "mobile-framerate",
                "name": "High Frame Rate Uncap",
                "description": "Allows tModLoader frame pacing above 60 FPS on ProMotion (120 Hz) iOS displays.",
                "version": "0.1.0",
                "targetVersion": tmlVer,
                "launchArguments": [String](),
                "builtin": true,
                "required": false,
                "enabled": enabled.contains("mobile-framerate")
            ]
        ]
    }

    func togglePatch(id: String, enabled: Bool) {
        var current = enabledPatchIds()
        if enabled {
            current.insert(id)
        } else {
            current.remove(id)
        }
        updatePreferences(["enabledPatches": Array(current).sorted()])
    }

    // MARK: - Snapshot for React ui/launcher

    func systemMemoryInfo() -> [String: Any] {
        let mib: UInt64 = 1024 * 1024
        let totalBytes = tml_ios_physical_memory_bytes()
        let availBytes = tml_ios_available_memory_bytes()
        let totalMiB = Int(totalBytes / mib)
        let availableMiB = Int(availBytes / mib)
        let usedMiB = max(0, Int(tml_pocket_bridge_recent_process_pss_kib()) / 1024)
        let maxLimitMiB = max(0, min(availableMiB, 8192))
        let defaultLimitMiB = min(maxLimitMiB, max(512, (availableMiB * 55) / 100))
        return [
            "totalMiB": totalMiB,
            "availableMiB": availableMiB,
            "availableMemoryKnown": availBytes > 0,
            "usedMiB": usedMiB,
            "defaultLimitMiB": defaultLimitMiB,
            "maxLimitMiB": maxLimitMiB
        ]
    }

    func buildSnapshot() -> [String: Any] {
        let tmlVer = installedTmlVersion()
        let versionIssue = tmlVer.flatMap(TmlReleaseProfile.incompatibility(for:))
        let content = findTerrariaContent()
        let hasContent = content != nil
        let ready = (tmlVer != nil) && hasContent && versionIssue == nil
        let savedSource = (readPreferences()["terrariaSource"] as? String) ?? "gog"

        var installedVersions: [[String: Any]] = []
        if let ver = tmlVer {
            installedVersions.append([
                "id": "default",
                "version": ver,
                "active": true,
                "available": true
            ])
        }

        var installedTerraria: [[String: Any]] = []
        if hasContent {
            installedTerraria.append([
                "source": savedSource,
                "version": "Resource inventory detected",
                "active": true,
                "hasPeTextures": false
            ])
        }

        let instances: [[String: Any]] = [[
            "id": "default",
            "name": "Default",
            "active": true,
            "versionId": tmlVer != nil ? "default" : ""
        ]]

        let errorVal: Any = jsonNullable(lastError)
        let stageVal: Any = jsonNullable(launchStage)
        let terrariaVal: Any = jsonNullable(hasContent ? "Resource inventory detected" : nil)
        let terrariaSourceVal: Any = jsonNullable(hasContent ? savedSource : nil)
        let tmlVal: Any = jsonNullable(tmlVer)
        let artwork = mobilePreparationReport("artwork/artwork.json")
        let music = mobilePreparationReport("music/music.json")
        let mobileContent = mobilePreparationReport("game-files/content.json")
        let mobileImages = ["directImages", "atlasImages", "namedAtlasAliases", "adaptedImages"].reduce(0) {
            $0 + (artwork[$1] as? Int ?? 0)
        }

        let localeId = Locale.preferredLanguages.first ?? "en"
        return [
            "protocol": 1,
            "systemLocale": localeId,
            "releaseSource": "GitHub",
            "busy": busy,
            "launchBlocked": busy,
            "tmlVersionIssue": jsonNullable(versionIssue),
            "qualificationTmlTag": TmlReleaseProfile.baselineTag,
            "qualificationTerrariaVersion": TmlReleaseProfile.baselineTerraria,
            "mobileSoundEffects": mobileSoundEffectCount(),
            "mobileImages": mobileImages,
            "mobileArtworkPrepared": hasCurrentMobileArtwork(artwork),
            "mobileUnresolvedImages": artwork["unresolvedImages"] as? Int ?? 0,
            "mobileMusicChecked": music["expectedTracks"] is Int,
            "mobileMusicTracks": music["preparedTracks"] as? Int ?? 0,
            "mobileMissingMusicTracks": music["missingTrackCount"] as? Int ?? 0,
            "mobileContentPrepared": (mobileContent["missingCount"] as? Int) == 0 &&
                FileManager.default.fileExists(atPath: preparedMobileDir.appendingPathComponent("game-files/Content").path),
            "mobileContentChecked": mobileContent["referenceCount"] is Int,
            "iosResources": resourceSnapshot(content: content),
            "launchMessage": statusMessage,
            "message": statusMessage,
            "progress": progressPercent,
            "error": errorVal,
            "retry": false,
            "operation": operation,
            "downloadCanPause": false,
            "launchStage": stageVal,
            "ready": ready,
            "storageGranted": true,
            "runtime": true,
            "terraria": terrariaVal,
            "terrariaSource": terrariaSourceVal,
            "installedTerraria": installedTerraria,
            "tml": tmlVal,
            "installedVersions": installedVersions,
            "instances": instances,
            "activeInstance": "default",
            "mods": listMods(),
            "packs": listModPacks(),
            "patches": listPatches(),
            "renderers": [[
                "identity": "metal-native",
                "packageName": "app.com.tmlpocket.ios",
                "packageVersion": "1.0",
                "rendererId": "native",
                "displayName": "Metal (SDL_GPU)",
                "description": "Native iOS Metal renderer via FNA3D SDL_GPU + MojoShader MSL.",
                "backend": "metal"
            ]],
            "preferences": readPreferences(),
            "systemMemory": systemMemoryInfo(),
            "appVersion": "0.1.0-ios",
            "discordPresenceAvailable": false
        ]
    }

    private func jsonNullable(_ value: String?) -> Any {
        if let value = value {
            return value
        }
        return NSNull()
    }

    func notifySnapshotChanged() {
        DispatchQueue.main.async { [weak self] in
            self?.onSnapshotChanged?()
        }
    }

    // MARK: - Local File Browser (files.roots / files.list / import)

    func fileRoots() -> [String: Any] {
        return [
            "granted": true,
            "restricted": "",
            "roots": [
                ["id": "storage", "label": "tML Pocket (Files)", "path": docsDir.path],
                ["id": "games", "label": "games/", "path": gamesDir.path],
                ["id": "mods", "label": "userdata/Mods", "path": modsDir.path]
            ]
        ]
    }

    private func resolveRootURL(_ rootId: String) -> URL {
        switch rootId {
        case "games": return gamesDir
        case "mods": return modsDir
        default: return docsDir
        }
    }

    func resolveFileURL(rootId: String, relativePath: String) -> URL? {
        let base = resolveRootURL(rootId).standardizedFileURL.resolvingSymlinksInPath()
        let clean = relativePath.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        if clean.contains("..") { return nil }
        let target = clean.isEmpty ? base : base.appendingPathComponent(clean).standardizedFileURL.resolvingSymlinksInPath()
        if target.path == base.path || target.path.hasPrefix(base.path + "/") {
            return target
        }
        return nil
    }

    func listFiles(rootId: String, relativePath: String, query: String, sort: String, offset: Int, limit: Int) -> [String: Any] {
        guard let dirURL = resolveFileURL(rootId: rootId, relativePath: relativePath) else {
            return ["entries": [[String: Any]](), "total": 0, "hasMore": false]
        }
        let fm = FileManager.default
        guard let urls = try? fm.contentsOfDirectory(
            at: dirURL,
            includingPropertiesForKeys: [.isDirectoryKey, .fileSizeKey, .contentModificationDateKey],
            options: [.skipsHiddenFiles]
        ) else {
            return ["entries": [[String: Any]](), "total": 0, "hasMore": false]
        }

        let base = resolveRootURL(rootId).standardizedFileURL.resolvingSymlinksInPath().path
        let q = query.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()

        var entries: [[String: Any]] = []
        for url in urls {
            let name = url.lastPathComponent
            if !q.isEmpty && !name.lowercased().contains(q) {
                continue
            }
            let vals = try? url.resourceValues(forKeys: [.isDirectoryKey, .fileSizeKey, .contentModificationDateKey])
            let isDir = vals?.isDirectory ?? false
            let size = vals?.fileSize ?? 0
            let modified = Int64((vals?.contentModificationDate?.timeIntervalSince1970 ?? 0) * 1000.0)
            var rel = url.standardizedFileURL.path
            if rel.hasPrefix(base + "/") {
                rel = String(rel.dropFirst(base.count + 1))
            }
            entries.append([
                "name": name,
                "path": rel,
                "directory": isDir,
                "size": size,
                "modified": modified
            ])
        }

        entries.sort { a, b in
            let ad = (a["directory"] as? Bool) ?? false
            let bd = (b["directory"] as? Bool) ?? false
            if ad != bd { return ad }
            if sort == "modified" {
                return ((a["modified"] as? Int64) ?? 0) > ((b["modified"] as? Int64) ?? 0)
            }
            if sort == "size" {
                return ((a["size"] as? Int) ?? 0) > ((b["size"] as? Int) ?? 0)
            }
            return ((a["name"] as? String) ?? "").localizedStandardCompare((b["name"] as? String) ?? "") == .orderedAscending
        }

        let total = entries.count
        let start = min(max(0, offset), total)
        let end = min(total, start + max(1, limit))
        let page = Array(entries[start..<end])
        return ["entries": page, "total": total, "hasMore": end < total]
    }

    func withReadableFile(_ url: URL, body: (URL) throws -> Void) throws {
        let scoped = url.startAccessingSecurityScopedResource()
        defer {
            if scoped {
                url.stopAccessingSecurityScopedResource()
            }
        }
        var coordError: NSError?
        var bodyError: Error?
        let coordinator = NSFileCoordinator()
        coordinator.coordinate(readingItemAt: url, options: [], error: &coordError) { readableURL in
            do {
                try body(readableURL)
            } catch {
                bodyError = error
            }
        }
        if let bodyError = bodyError { throw bodyError }
        if let coordError = coordError { throw coordError }
    }

    func cleanupTempFiles(_ urls: [URL]) {
        let fm = FileManager.default
        let tmpPath = fm.temporaryDirectory.resolvingSymlinksInPath().standardizedFileURL.path
        for url in urls {
            let path = url.resolvingSymlinksInPath().standardizedFileURL.path
            if path.hasPrefix(tmpPath + "/") {
                try? fm.removeItem(at: url)
            }
        }
    }

    static func isExternalTerrariaImport(kind: String, urls: [URL]) -> Bool {
        if isMobileTerrariaIpaImport(kind: kind, urls: urls) { return false }
        if kind == "terraria-external" { return true }
        guard ["terraria", "terraria-steam", "terraria-gog", "terraria-mobile-content"].contains(kind) else { return false }
        guard urls.count == 1, let url = urls.first else { return true }
        if url.hasDirectoryPath || (try? url.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true { return false }
        let ext = url.pathExtension.lowercased()
        return ext != "zip" && !(ext == "sh" && kind != "terraria-mobile-content")
    }

    static func isMobileTerrariaIpaImport(kind: String, urls: [URL]) -> Bool {
        kind == "terraria-mobile-ipa" ||
            (kind == "terraria-mobile-content" && urls.count == 1 && urls.first?.pathExtension.lowercased() == "ipa")
    }

    func importLocalFiles(kind: String, urls: [URL], progress: @escaping (String, Int) -> Void) throws {
        cancelFlag = false
        if kind == "terraria-mobile-resume" {
            try prepareSavedMobileTerraria(progress: progress)
            notifySnapshotChanged()
            return
        }
        guard !urls.isEmpty else { return }
        let fm = FileManager.default

        if Self.isMobileTerrariaIpaImport(kind: kind, urls: urls) {
            guard urls.count == 1, let url = urls.first, ["ipa", "zip"].contains(url.pathExtension.lowercased()) else {
                throw ZipExtractor.ZipError.invalidArchive("Choose one Terraria IPA or an equivalent ZIP with Payload intact.")
            }
            try prepareMobileTerraria(url, progress: progress)
            notifySnapshotChanged()
            return
        }

        if Self.isExternalTerrariaImport(kind: kind, urls: urls) {
            try storeExternalTerrariaFiles(urls, progress: progress)
            notifySnapshotChanged()
            return
        }

        switch kind {
        case "tml":
            let url = urls[0]
            try extractArchive(url, to: tmlDir, mode: .tmodloader, label: "tModLoader", progress: progress)
        case "terraria-steam", "terraria-gog", "terraria", "terraria-mobile-content":
            let url = urls[0]
            if kind == "terraria-mobile-content", url.pathExtension.lowercased() != "zip",
               (try? url.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) != true {
                throw NSError(domain: "tMLPocket", code: 4, userInfo: [NSLocalizedDescriptionKey: "Choose a compatible Terraria Content folder or ZIP."])
            }
            let sourceTag = kind == "terraria-mobile-content" ? "android" : (kind == "terraria-steam" ? "steam" : "gog")
            let label = (kind == "terraria-gog") ? "Terraria (GOG)" : "Terraria Content"
            try extractArchive(url, to: terrariaDir, mode: .terrariaContent, label: label, progress: progress)
            updatePreferences(["terrariaSource": sourceTag])
        case "texture":
            let packsDir = userdataDir.appendingPathComponent("ResourcePacks", isDirectory: true)
            try fm.createDirectory(at: packsDir, withIntermediateDirectories: true)
            var importedCount = 0
            for url in urls where url.pathExtension.lowercased() == "zip" {
                try withReadableFile(url) { readableURL in
                    let dest = packsDir.appendingPathComponent(readableURL.lastPathComponent)
                    try self.publishFile(readableURL, to: dest)
                }
                importedCount += 1
            }
            if importedCount == 0 {
                throw NSError(domain: "tMLPocket", code: 4, userInfo: [NSLocalizedDescriptionKey: "Select a .zip resource pack file."])
            }
        case "mod":
            try fm.createDirectory(at: modsDir, withIntermediateDirectories: true)
            var importedCount = 0
            for url in urls {
                let ext = url.pathExtension.lowercased()
                guard ext == "tmod" || ext == "json" else { continue }
                try withReadableFile(url) { readableURL in
                    if ext == "tmod" { _ = try TmodHeader(readableURL) }
                    let dest = modsDir.appendingPathComponent(readableURL.lastPathComponent)
                    try self.publishFile(readableURL, to: dest)
                }
                importedCount += 1
            }
            if importedCount == 0 {
                throw NSError(domain: "tMLPocket", code: 4, userInfo: [NSLocalizedDescriptionKey: "Select .tmod or .json mod files."])
            }
        case "pack":
            try fm.createDirectory(at: modPacksDir, withIntermediateDirectories: true)
            var importedCount = 0
            for url in urls where url.pathExtension.lowercased() == "json" {
                try withReadableFile(url) { readableURL in
                    let dest = modPacksDir.appendingPathComponent(readableURL.lastPathComponent)
                    try self.publishFile(readableURL, to: dest)
                }
                importedCount += 1
            }
            if importedCount == 0 {
                throw NSError(domain: "tMLPocket", code: 4, userInfo: [NSLocalizedDescriptionKey: "Select a .json modpack file."])
            }
        default:
            throw NSError(domain: "tMLPocket", code: 3, userInfo: [NSLocalizedDescriptionKey: "Unsupported import kind on iOS: \(kind)"])
        }
        notifySnapshotChanged()
    }

    private var preparedMobileDir: URL {
        resourceStore.directory(for: .mobileIPA)
    }

    /// Reserve the shared operation state before dispatching filesystem work so
    /// imports, qualification and launch cannot race a resource removal.
    func removeTerrariaResources(_ target: TerrariaResourceStore.Target,
                                completion: @escaping (Result<TerrariaResourceStore.RemovalResult, Error>) -> Void) {
        dispatchPrecondition(condition: .onQueue(.main))
        guard !busy else {
            completion(.failure(ZipExtractor.ZipError.ioError("Wait for the current operation to finish.")))
            return
        }
        let label = target == .desktop ? "Desktop Terraria resources" : "Mobile IPA resources"
        busy = true
        cancelFlag = false
        operation = "resources.remove"
        statusMessage = "Removing \(label.lowercased())…"
        progressPercent = -1
        lastError = nil
        launchStage = nil
        notifySnapshotChanged()
        let store = resourceStore
        DispatchQueue.global(qos: .userInitiated).async {
            let result = Result { try store.remove(target, cancelled: { self.cancelFlag }) }
            DispatchQueue.main.async {
                self.finishOperation(error: nil)
                switch result {
                case .success(let removal):
                    self.statusMessage = removal.removed ? "\(label) removed" : "No \(label.lowercased()) to remove"
                    self.lastError = removal.cleanupWarning
                    self.appendLog("[Resources] \(self.statusMessage). Location: \(store.directory(for: target).path). Saves, mods, settings and other installations retained.")
                    if let warning = removal.cleanupWarning { self.appendLog("[Resources] \(warning)") }
                case .failure(let error):
                    self.statusMessage = "Resource removal failed"
                    self.lastError = error.localizedDescription
                    self.appendLog("[Resources] \(error.localizedDescription)")
                }
                self.notifySnapshotChanged()
                completion(result)
            }
        }
    }

    private func mobileSoundEffectCount() -> Int {
        mobilePreparationReport("preparation.json")["soundEffects"] as? Int ?? 0
    }

    private func mobilePreparationReport(_ path: String) -> [String: Any] {
        let report = preparedMobileDir.appendingPathComponent(path)
        guard let data = try? Data(contentsOf: report),
              let payload = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return [:] }
        return payload
    }

    private func hasCurrentMobileArtwork(_ report: [String: Any]) -> Bool {
        (report["artworkRevision"] as? Int) == 2 && (report["fonts"] as? Int ?? 0) > 0
    }

    private func prepareSavedMobileTerraria(progress: @escaping (String, Int) -> Void) throws {
        guard mobileSoundEffectCount() > 0 else {
            throw ZipExtractor.ZipError.invalidArchive("Import the Build 993 IPA first.")
        }
        let needsArtwork = !hasCurrentMobileArtwork(mobilePreparationReport("artwork/artwork.json"))
        let needsMusic = mobilePreparationReport("music/music.json").isEmpty
        let needsContent = mobilePreparationReport("game-files/content.json").isEmpty
        guard needsArtwork || needsMusic || needsContent else { return }
        let fm = FileManager.default
        let savedSource = preparedMobileDir.appendingPathComponent("source", isDirectory: true)

        let staging = try makeMobileStaging()
        defer { try? fm.removeItem(at: staging) }
        if needsArtwork || needsMusic {
            try MobileTerrariaProfile.validateInfo(at: savedSource.appendingPathComponent("Info.plist"))
            try copySavedMobileResource("data.unity3d", from: savedSource, to: staging)
        }
        let music = staging.appendingPathComponent("music", isDirectory: true)
        if needsMusic {
            try copySavedMobileResource("resources.resource", from: savedSource, to: staging)
            try MobileTerrariaPreparation.prepare(sources: staging, output: music, stage: .music, cancelled: { self.cancelFlag }) { message, percent in
                progress(message, needsArtwork ? percent * 45 / 100 : percent * 95 / 100)
            }
            try removeMobileUnpackFiles(at: staging)
        }
        let artwork = staging.appendingPathComponent("artwork", isDirectory: true)
        if needsArtwork {
            try convertMobileArtwork(sources: staging, output: artwork) { message, percent in
                progress(message, needsMusic ? 45 + percent / 2 : percent * 95 / 100)
            }
        }
        let savedArtwork = preparedMobileDir.appendingPathComponent("artwork", isDirectory: true)
        let savedMusic = preparedMobileDir.appendingPathComponent("music", isDirectory: true)
        let gameFiles = try stageMobileContent(in: staging, artwork: needsArtwork ? artwork : savedArtwork,
            music: needsMusic ? music : savedMusic,
            sounds: preparedMobileDir.appendingPathComponent("sound-effects", isDirectory: true), progress: progress)
        guard !cancelFlag else { throw ZipExtractor.ZipError.cancelled }
        if needsMusic {
            try replaceMobilePreparation(music, at: savedMusic)
        }
        if needsArtwork {
            try replaceMobilePreparation(artwork, at: savedArtwork)
        }
        try replaceMobilePreparation(gameFiles, at: preparedMobileDir.appendingPathComponent("game-files", isDirectory: true))
        finishMobilePreparation(progress: progress)
    }

    private func copySavedMobileResource(_ name: String, from source: URL, to staging: URL) throws {
        let file = source.appendingPathComponent(name)
        let properties = try? file.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey])
        guard properties?.isRegularFile == true, properties?.isSymbolicLink != true,
              let size = properties?.fileSize, (1...256 * 1024 * 1024).contains(size) else {
            throw ZipExtractor.ZipError.invalidArchive("Stored mobile resource \(name) is unavailable. Import the IPA again.")
        }
        try FileManager.default.copyItem(at: file, to: staging.appendingPathComponent(name))
    }

    private func convertMobileArtwork(sources: URL, output: URL, progress: @escaping (String, Int) -> Void) throws {
        guard let layout = Bundle.main.url(forResource: "pocket-reference-artwork", withExtension: "tsv") else {
            throw ZipExtractor.ZipError.ioError("Artwork reference inventory is missing")
        }
        try MobileTerrariaPreparation.prepare(sources: sources, output: output, stage: .artwork(layout: layout),
            cancelled: { self.cancelFlag }, progress: progress)
    }

    private func makeMobileStaging() throws -> URL {
        let fm = FileManager.default
        let imports = preparedMobileDir.deletingLastPathComponent()
        try fm.createDirectory(at: imports, withIntermediateDirectories: true)
        let prefix = ".partial-terraria-mobile-"
        for old in (try? fm.contentsOfDirectory(at: imports, includingPropertiesForKeys: nil)) ?? [] {
            let name = old.lastPathComponent
            if name.hasPrefix(prefix), UUID(uuidString: String(name.dropFirst(prefix.count))) != nil {
                try? fm.removeItem(at: old)
            }
        }
        let staging = imports.appendingPathComponent(prefix + UUID().uuidString, isDirectory: true)
        try fm.createDirectory(at: staging, withIntermediateDirectories: false)
        return staging
    }

    private func prepareMobileTerraria(_ archive: URL, progress: @escaping (String, Int) -> Void) throws {
        let fm = FileManager.default
        let staging = try makeMobileStaging()
        let sources = staging.appendingPathComponent("source", isDirectory: true)
        defer { try? fm.removeItem(at: staging) }

        try withReadableFile(archive) { readable in
            try ZipExtractor.extract(zipURL: readable, to: sources, mode: .terrariaMobileIpa,
                                     cancelled: { self.cancelFlag }) { done, total in
                progress("Reading Terraria IPA", 10 * done / max(1, total))
            }
        }
        guard !cancelFlag else { throw ZipExtractor.ZipError.cancelled }
        try MobileTerrariaProfile.validateInfo(at: sources.appendingPathComponent("Info.plist"))
        try MobileTerrariaPreparation.prepare(sources: sources, output: staging, stage: .sounds, cancelled: { self.cancelFlag }) { message, percent in
            progress(message, 10 + percent * 20 / 100)
        }
        try removeMobileUnpackFiles(at: sources)
        let music = staging.appendingPathComponent("music", isDirectory: true)
        try MobileTerrariaPreparation.prepare(sources: sources, output: music, stage: .music, cancelled: { self.cancelFlag }) { message, percent in
            progress(message, 30 + percent * 30 / 100)
        }
        try removeMobileUnpackFiles(at: sources)
        let artwork = staging.appendingPathComponent("artwork", isDirectory: true)
        try convertMobileArtwork(sources: sources, output: artwork) { message, percent in
            progress(message, 60 + percent * 35 / 100)
        }
        try removeMobileUnpackFiles(at: sources)
        _ = try stageMobileContent(in: staging, artwork: artwork, music: music,
            sounds: staging.appendingPathComponent("sound-effects", isDirectory: true), progress: progress)
        guard !cancelFlag else { throw ZipExtractor.ZipError.cancelled }

        try replaceMobilePreparation(staging, at: preparedMobileDir)
        finishMobilePreparation(progress: progress)
    }

    private func finishMobilePreparation(progress: (String, Int) -> Void) {
        let music = mobilePreparationReport("music/music.json")
        let prepared = music["preparedTracks"] as? Int ?? 0
        let missing = music["missingTrackCount"] as? Int ?? 0
        appendLog("[Import] Prepared \(mobileSoundEffectCount()) sound effects and \(prepared) music tracks. \(missing) music tracks unavailable. See Imports/TerrariaMobile for music and artwork coverage.")
        let content = mobilePreparationReport("game-files/content.json")
        if let gaps = content["missingCount"] as? Int {
            appendLog("[Import] \(gaps) mobile reference gaps. See Imports/TerrariaMobile/game-files/content.json.")
        }
        progress("Mobile resource preparation complete", 100)
    }

    private func stageMobileContent(in staging: URL, artwork: URL, music: URL, sounds: URL,
                                    progress: (String, Int) -> Void) throws -> URL {
        let files = staging.appendingPathComponent("game-files", isDirectory: true)
        progress("Checking Terraria game files", 96)
        try ContentInventory.stagePreparedMobile(artwork: artwork, music: music, sounds: sounds, at: files,
            paths: ContentInventory.bundledPaths(), cancelled: { self.cancelFlag })
        return files
    }

    private func removeMobileUnpackFiles(at sources: URL) throws {
        let fm = FileManager.default
        try fm.removeItem(at: sources.appendingPathComponent("unity-unpacked"))
        try fm.removeItem(at: sources.appendingPathComponent("unity-index"))
    }

    private func replaceMobilePreparation(_ staging: URL, at destination: URL) throws {
        let fm = FileManager.default
        if fm.fileExists(atPath: destination.path) {
            guard renameatx_np(AT_FDCWD, staging.path, AT_FDCWD, destination.path, UInt32(RENAME_SWAP)) == 0 else {
                throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
            }
        } else {
            try fm.moveItem(at: staging, to: destination)
        }
    }

    private func publishFile(_ source: URL, to destination: URL) throws {
        let fm = FileManager.default
        let staging = destination.deletingLastPathComponent().appendingPathComponent(".import-" + UUID().uuidString)
        defer { try? fm.removeItem(at: staging) }
        try fm.copyItem(at: source, to: staging)
        guard rename(staging.path, destination.path) == 0 else {
            throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
        }
    }

    private func storeExternalTerrariaFiles(_ urls: [URL], progress: @escaping (String, Int) -> Void) throws {
        let fm = FileManager.default
        let imports = docsDir.appendingPathComponent("Imports", isDirectory: true)
        try fm.createDirectory(at: imports, withIntermediateDirectories: true)
        let id = UUID().uuidString
        let staging = imports.appendingPathComponent(".partial-" + id, isDirectory: true)
        let destination = imports.appendingPathComponent(id, isDirectory: true)
        try fm.createDirectory(at: staging, withIntermediateDirectories: false)
        defer { try? fm.removeItem(at: staging) }
        for (index, url) in urls.enumerated() {
            if cancelFlag { throw ZipExtractor.ZipError.cancelled }
            let name = url.lastPathComponent
            progress("Copying " + name + " to Imports...", index * 100 / urls.count)
            try withReadableFile(url) { readable in
                let values = try readable.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey])
                guard values.isRegularFile == true, values.isSymbolicLink != true else {
                    throw ZipExtractor.ZipError.invalidArchive("Select a regular file, not a folder or symbolic link.")
                }
                // Keep installer companions together; do not silently overwrite same-name files.
                let target = staging.appendingPathComponent(name)
                guard !fm.fileExists(atPath: target.path) else {
                    throw ZipExtractor.ZipError.ioError("Duplicate filename: " + name)
                }
                try fm.copyItem(at: readable, to: target)
            }
        }
        if cancelFlag { throw ZipExtractor.ZipError.cancelled }
        try fm.moveItem(at: staging, to: destination)
        appendLog("[Import] Saved external files in Imports/" + id + ". Not installed; format conversion and compatibility are unverified.")
        progress("Files saved to Imports. Not installed.", 100)
    }

    private func extractArchive(
        _ archiveURL: URL,
        to dest: URL,
        mode: ZipExtractor.ExtractMode,
        label: String,
        releaseTag: String? = nil,
        progress: @escaping (String, Int) -> Void
    ) throws {
        let fm = FileManager.default
        try fm.createDirectory(at: gamesDir, withIntermediateDirectories: true)
        let staging = gamesDir.appendingPathComponent(".import-\(UUID().uuidString)", isDirectory: true)
        defer {
            if fm.fileExists(atPath: staging.path) {
                try? fm.removeItem(at: staging)
            }
        }

        progress("Reading \(label)...", 0)
        try withReadableFile(archiveURL) { readableURL in
            if case .terrariaContent = mode,
               try readableURL.resourceValues(forKeys: [.isDirectoryKey]).isDirectory == true {
                try ContentInventory.stageFolder(readableURL, at: staging.appendingPathComponent("Content"),
                                                 cancelled: { self.cancelFlag }, progress: progress)
                return
            }
            try ZipExtractor.extract(
                zipURL: readableURL,
                to: staging,
                mode: mode,
                cancelled: { [weak self] in self?.cancelFlag ?? false }
            ) { done, total in
                let pct = total > 0 ? (done * 100) / total : 0
                progress("Extracting \(label): \(done) / \(total)", pct)
            }
        }

        if cancelFlag { throw ZipExtractor.ZipError.cancelled }
        if case .terrariaContent = mode {
            let content = staging.appendingPathComponent("Content", isDirectory: true)
            appendLog("[Import] Desktop import destination: \(dest.path)")
            let executable = staging.appendingPathComponent("Terraria.exe")
            if fm.fileExists(atPath: executable.path) {
                appendLog("[Import] Desktop Terraria.exe found in the staged import.")
                let handle = try FileHandle(forReadingFrom: executable)
                defer { try? handle.close() }
                guard let header = try handle.read(upToCount: 64), header.count == 64,
                      header[0] == 77, header[1] == 90 else {
                    throw ZipExtractor.ZipError.invalidArchive("Invalid Terraria.exe DOS header")
                }
                let offset = (0..<4).reduce(UInt64(0)) { $0 | (UInt64(header[60 + $1]) << (8 * $1)) }
                let length = try handle.seekToEnd()
                guard offset >= 64, offset <= length, length - offset >= 24 else {
                    throw ZipExtractor.ZipError.invalidArchive("Invalid Terraria.exe PE offset")
                }
                try handle.seek(toOffset: offset)
                guard let signature = try handle.read(upToCount: 4), signature == Data([80, 69, 0, 0]) else {
                    throw ZipExtractor.ZipError.invalidArchive("Invalid Terraria.exe PE signature")
                }
                appendLog("[Import] Terraria.exe PE format validated without execution; game version and authenticity not certified.")
            } else {
                appendLog("[Import] Desktop Terraria.exe missing; installation verification may fail.")
            }
            progress("Checking resource inventory...", -1)
            try ContentInventory.validate(at: content, paths: ContentInventory.bundledPaths(), cancelled: { self.cancelFlag })
            appendLog("[Import] Desktop Content inventory passed; destination: \(dest.path)")
        } else if case .tmodloader = mode {
            for name in ["tModLoader.dll", "tModLoader.deps.json", "tModLoader.runtimeconfig.json"] {
                let url = staging.appendingPathComponent(name)
                guard let attrs = try? url.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey]),
                      attrs.isRegularFile == true, (attrs.fileSize ?? 0) > 0 else {
                    throw ZipExtractor.ZipError.invalidArchive("Missing tModLoader release file: " + name)
                }
            }
            // Publish the tag with its assembly and never trust metadata supplied by a local ZIP.
            try (releaseTag ?? "Local ZIP").write(to: staging.appendingPathComponent(".version"),
                                                   atomically: true, encoding: .utf8)
        }

        if cancelFlag { throw ZipExtractor.ZipError.cancelled }
        if fm.fileExists(atPath: dest.path) {
            // Both directories are on the same volume. After the swap staging contains
            // the old installation, which can be safely cleaned up even after restart.
            guard renameatx_np(AT_FDCWD, staging.path, AT_FDCWD, dest.path, UInt32(RENAME_SWAP)) == 0 else {
                throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
            }
        } else {
            try fm.moveItem(at: staging, to: dest)
        }
        if case .terrariaContent = mode {
            appendLog("[Import] Desktop installation published at \(dest.path)")
        }
    }

    // MARK: - Official tModLoader GitHub Releases

    func fetchGitHubReleases(page: Int, completion: @escaping (Result<[String: Any], Error>) -> Void) {
        let pageNum = max(1, page)
        let baseline = Self.baselineRelease.catalogItem
        guard let url = URL(string: "https://api.github.com/repos/tModLoader/tModLoader/releases?per_page=15&page=\(pageNum)") else {
            completion(.failure(NSError(domain: "tMLPocket", code: 10, userInfo: [NSLocalizedDescriptionKey: "Invalid GitHub URL"])))
            return
        }
        var req = URLRequest(url: url, timeoutInterval: 20)
        req.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        req.setValue("tML-Pocket-iOS/0.1", forHTTPHeaderField: "User-Agent")

        URLSession.shared.dataTask(with: req) { [weak self] data, response, error in
            guard error == nil, (response as? HTTPURLResponse)?.statusCode == 200, let data = data,
                  let rawList = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]] else {
                if pageNum == 1 {
                    completion(.success(["source": "github", "pinnedOnly": true, "releases": [baseline], "hasMore": false]))
                } else {
                    completion(.failure(error ?? NSError(domain: "tMLPocket", code: 11,
                        userInfo: [NSLocalizedDescriptionKey: "Unable to load the next GitHub release page"])))
                }
                return
            }

            var items = pageNum == 1 ? [baseline] : []
            for rel in rawList {
                guard let numId = rel["id"] as? Int64 ?? (rel["id"] as? Int).map({ Int64($0) }),
                      let tag = rel["tag_name"] as? String,
                      TmlReleaseProfile.canonicalTag(tag) != TmlReleaseProfile.baselineTag,
                      let assets = rel["assets"] as? [[String: Any]] else {
                    continue
                }
                guard let zipAsset = assets.first(where: { ($0["name"] as? String) == "tModLoader.zip" }),
                      let dlUrl = zipAsset["browser_download_url"] as? String else {
                    continue
                }
                let size = (zipAsset["size"] as? Int64) ?? Int64((zipAsset["size"] as? Int) ?? 0)
                let name = (rel["name"] as? String) ?? tag
                let preview = (rel["prerelease"] as? Bool) ?? false
                let key = String(numId)
                let cached = CachedRelease(id: key, tag: tag, name: name, preview: preview, size: size, downloadURL: dlUrl)
                self?.stateQueue.sync {
                    self?.releaseCache[key] = cached
                }
                items.append(cached.catalogItem)
            }

            completion(.success([
                "source": "github",
                "pinnedOnly": false,
                "releases": items,
                "hasMore": rawList.count >= 15
            ]))
        }.resume()
    }

    func downloadRelease(id: String, completion: @escaping (Result<Bool, Error>) -> Void) {
        let baseline = Self.baselineRelease
        let cached = id == baseline.id ? baseline : stateQueue.sync { releaseCache[id] }
        guard let rel = cached, let url = URL(string: rel.downloadURL) else {
            completion(.failure(NSError(domain: "tMLPocket", code: 12, userInfo: [NSLocalizedDescriptionKey: "Release metadata missing; refresh releases list first."])))
            return
        }

        cancelFlag = false
        busy = true
        operation = "download"
        statusMessage = "Downloading tModLoader \(rel.tag)..."
        progressPercent = 0
        lastError = nil
        notifySnapshotChanged()
        appendLog("[Download] Starting tModLoader \(rel.tag) from GitHub...")

        let session = URLSession(configuration: .default)
        var lastObservedPct = -1
        let task = session.downloadTask(with: url) { [weak self] tempURL, _, err in
            guard let self = self else { return }
            self.downloadProgressObservation?.invalidate()
            self.downloadProgressObservation = nil
            self.activeDownloadTask = nil

            if self.cancelFlag {
                self.finishOperation(error: "Cancelled")
                completion(.failure(NSError(domain: "tMLPocket", code: 13, userInfo: [NSLocalizedDescriptionKey: "Download cancelled"])))
                return
            }
            if let err = err {
                self.finishOperation(error: err.localizedDescription)
                completion(.failure(err))
                return
            }
            guard let tempURL = tempURL else {
                let missing = NSError(domain: "tMLPocket", code: 14, userInfo: [NSLocalizedDescriptionKey: "Downloaded archive missing"])
                self.finishOperation(error: missing.localizedDescription)
                completion(.failure(missing))
                return
            }

            do {
                self.statusMessage = "Installing tModLoader \(rel.tag)..."
                self.progressPercent = 85
                self.notifySnapshotChanged()
                try self.extractArchive(tempURL, to: self.tmlDir, mode: .tmodloader,
                                        label: "tModLoader \(rel.tag)", releaseTag: rel.tag) { msg, pct in
                    self.statusMessage = msg
                    self.progressPercent = 85 + (pct * 15) / 100
                    self.notifySnapshotChanged()
                }
                self.appendLog("[Download] Installed tModLoader \(rel.tag).")
                self.finishOperation(error: nil)
                completion(.success(true))
            } catch {
                self.finishOperation(error: error.localizedDescription)
                completion(.failure(error))
            }
        }
        downloadProgressObservation?.invalidate()
        downloadProgressObservation = task.progress.observe(\.fractionCompleted, options: [.new]) { [weak self] prog, _ in
            guard let self = self else { return }
            let pct = max(0, min(85, Int(prog.fractionCompleted * 85.0)))
            if pct != lastObservedPct {
                lastObservedPct = pct
                self.progressPercent = pct
                self.statusMessage = "Downloading tModLoader \(rel.tag)... \(pct)%"
                self.notifySnapshotChanged()
            }
        }
        activeDownloadTask = task
        task.resume()
    }

    func cancelActiveOperation() {
        cancelFlag = true
        downloadProgressObservation?.invalidate()
        downloadProgressObservation = nil
        activeDownloadTask?.cancel()
        activeDownloadTask = nil
        // The active import/download releases the busy state after unwinding.
    }

    private func finishOperation(error: String?) {
        busy = false
        operation = "state"
        progressPercent = -1
        launchStage = nil
        lastError = error
        statusMessage = error ?? "Ready"
        notifySnapshotChanged()
    }

    // MARK: - Mobile Controls Layout (MobileControls.json)

    func readMobileControls() -> [String: Any] {
        let primary = userdataDir.appendingPathComponent("MobileControls.json")
        let legacy = userdataDir.appendingPathComponent("ModConfigs/MobileJoystick_MobileJoystickConfig.json")
        let source = FileManager.default.fileExists(atPath: primary.path) ? primary : legacy
        guard let data = try? Data(contentsOf: source),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            return [:]
        }
        return obj
    }

    func saveMobileControls(params: [String: Any]) throws -> [String: Any] {
        var current = readMobileControls()
        if let settings = params["settings"] as? [String: Any] {
            for (key, value) in settings {
                current[key] = value
            }
        }
        let target = userdataDir.appendingPathComponent("MobileControls.json")
        try FileManager.default.createDirectory(at: userdataDir, withIntermediateDirectories: true)
        let data = try JSONSerialization.data(withJSONObject: current, options: [.prettyPrinted, .sortedKeys])
        try data.write(to: target, options: .atomic)
        return current
    }

    // MARK: - CoreCLR Runtime Env & Launch

    @discardableResult
    func applyRuntimeEnvironment() -> Int32 {
        let prefs = readPreferences()
        let runtimeMode = (prefs["iosRuntimeMode"] as? String) ?? "auto"
        let jitActive = tml_ios_is_jit_enabled() != 0
        let interpMode: Int32
        switch runtimeMode {
        case "interpreter":
            interpMode = 3
        case "jit":
            // Force JIT is a requirement, not permission to fall back silently.
            // The native host refuses the request if the debug flag is clear.
            interpMode = 0
            if !jitActive {
                appendLog("[Launcher] Force JIT requested without a debug-authorized process; native startup will refuse this request.")
            }
        default:
            let initializedMode = tml_ios_initialized_interp_mode()
            if initializedMode >= 0 {
                // CoreCLR cannot be unloaded. Repeated tests and game launches
                // in Automatic mode must retain the runtime chosen on cold boot.
                interpMode = initializedMode
            } else {
                let previousJitFailed = tml_ios_previous_jit_startup_incomplete(docsDir.path) != 0
                interpMode = jitActive && !previousJitFailed ? 0 : 3
                if jitActive && previousJitFailed {
                    appendLog("[Launcher] Automatic mode is using the interpreter because the previous JIT startup did not complete. Select JIT explicitly in a fresh process to retry.")
                }
            }
        }
        let scalePct = (prefs["renderResolutionPercent"] as? Int) ?? 100
        let fixed1080p = (prefs["fixed1080p"] as? Bool) ?? false
        let memMode = (prefs["managedMemoryMode"] as? String) ?? "balanced"
        let perfPreset = (prefs["iosPerfPreset"] as? String) ?? "recommended"
        let patches = enabledPatchIds()

        setenv("DOTNET_EnableWriteXorExecute", "1", 1)
        let crashDirectory = runtimeCrashDirectory
        do {
            try FileManager.default.createDirectory(at: crashDirectory, withIntermediateDirectories: true)
            setenv("DOTNET_CrashReportRootPath", crashDirectory.path, 1)
            setenv("DOTNET_CrashReportMaxFileCount", "2", 1)
            setenv("DOTNET_EnableCrashReportOnly", "1", 1)
        } catch {
            appendLog("[Launcher] Could not prepare the CoreCLR crash report directory: \(error.localizedDescription)")
        }
        setenv("TML_RENDER_RESOLUTION_PERCENT", String(scalePct), 1)
        setenv("TML_FIXED_2400_1080", fixed1080p ? "1" : "0", 1)

        let gcConserve: String
        switch memMode {
        case "aggressive": gcConserve = "7"
        case "default": gcConserve = "0"
        default: gcConserve = "5"
        }
        setenv("DOTNET_GCConserveMemory", gcConserve, 1)

        let heapLimitMiB = (prefs["managedHeapLimitMiB"] as? Int) ?? 0
        if heapLimitMiB >= 256 {
            let limitHex = String(UInt64(heapLimitMiB) * 1024 * 1024, radix: 16)
            setenv("DOTNET_GCHeapHardLimit", limitHex, 1)
        } else {
            unsetenv("DOTNET_GCHeapHardLimit")
        }

        let patchList = Array(patches).sorted().joined(separator: ",")
        setenv("TML_MOBILE_PATCHES", patchList, 1)
        if patches.contains("mobile-perf") {
            setenv("TML_PERF_PRESET", perfPreset, 1)
        } else {
            unsetenv("TML_PERF_PRESET")
        }

        appendLog("[Launcher] Env: mode=\(runtimeMode), interp=\(interpMode), W^X=1, scale=\(scalePct)%, gc=\(gcConserve), patches=[\(patchList)], preset=\(perfPreset), jit=\(jitActive ? 1 : 0)")
        return interpMode
    }
}
