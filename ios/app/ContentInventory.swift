import Foundation

enum ContentInventory {
    static let profile = "pocket-desktop-inventory-v1"
    static let anchors = ["Images/Item_1.xnb", "Images/Tiles_0.xnb", "Fonts/Mouse_Text.xnb",
                          "Sounds/Chat.xnb", "Sound Bank.xsb", "Wave Bank.xwb", "TerrariaMusic.xgs"]

    private struct ResourceIssue: Error {
        let description: String
    }

    private struct ResourceResolver {
        let root: URL
        private var directories: [String: [String: [String]]] = [:]

        init(root: URL) {
            self.root = root.resolvingSymlinksInPath().standardizedFileURL
        }

        private func components(of path: String) throws -> [String] {
            let parts = path.split(separator: "/", omittingEmptySubsequences: false).map(String.init)
            guard !parts.isEmpty, !path.contains("\\"), !path.contains("\0"),
                  parts.allSatisfy({ !$0.isEmpty && $0 != "." && $0 != ".." }) else {
                throw ResourceIssue(description: "invalid relative resource path")
            }
            return parts
        }

        func exactFile(for path: String) throws -> URL {
            let parts = try components(of: path)
            var file = root
            for (index, component) in parts.enumerated() {
                file.appendPathComponent(component)
                if index < parts.count - 1 {
                    let values = try file.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
                    guard values.isSymbolicLink != true, values.isDirectory == true else {
                        throw ResourceIssue(description: "invalid resource directory")
                    }
                }
            }
            return file
        }

        mutating func file(for path: String) throws -> URL {
            let parts = try components(of: path)
            var directory = root
            for (index, component) in parts.enumerated() {
                let entries = try entries(in: directory)
                guard let matches = entries[component.lowercased()] else {
                    throw ResourceIssue(description: "missing")
                }
                guard matches.count == 1, let actual = matches.first else {
                    throw ResourceIssue(description: "ambiguous filename casing: " + matches.sorted().joined(separator: ", "))
                }
                // tML repairs a few vanilla filenames on disk. Its Content manager
                // still requires directory names such as Images and Fonts as written.
                if index < parts.count - 1 && actual != component {
                    throw ResourceIssue(description: "directory casing mismatch: expected \(component), found \(actual)")
                }
                directory.appendPathComponent(actual)
            }
            return directory
        }

        private mutating func entries(in directory: URL) throws -> [String: [String]] {
            if let cached = directories[directory.path] { return cached }
            let values: URLResourceValues
            do {
                values = try directory.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey])
            } catch {
                throw ResourceIssue(description: "cannot read resource directory: \(error.localizedDescription)")
            }
            guard values.isSymbolicLink != true else {
                throw ResourceIssue(description: "symbolic link directory rejected")
            }
            guard values.isDirectory == true else {
                throw ResourceIssue(description: "resource parent is not a directory")
            }
            let names = try FileManager.default.contentsOfDirectory(atPath: directory.path)
            let entries = Dictionary(grouping: names, by: { $0.lowercased() })
            directories[directory.path] = entries
            return entries
        }
    }

    static func hasHeader(_ path: String, under root: URL) -> Bool {
        hasHeaders([path], under: root)
    }

    static func hasHeaders(_ paths: [String], under root: URL) -> Bool {
        guard !paths.isEmpty else { return false }
        var resolver = ResourceResolver(root: root)
        // Snapshot discovery checks a handful of anchors. Avoid enumerating the
        // entire Images directory when their exact paths already have good headers.
        // Full preflight always uses the resolver to reject ambiguous spellings.
        return paths.allSatisfy { path in
            if let file = try? resolver.exactFile(for: path), (try? validateHeader(at: file)) != nil {
                return true
            }
            return (try? validatedFile(path, using: &resolver)) != nil
        }
    }

    private static func validatedFile(_ path: String, using resolver: inout ResourceResolver) throws -> URL {
        let file = try resolver.file(for: path)
        do {
            try validateHeader(at: file)
        } catch {
            let actual = String(file.path.dropFirst(resolver.root.path.count + 1))
            let reason = (error as? ResourceIssue)?.description ?? "cannot read resource: \(error.localizedDescription)"
            throw ResourceIssue(description: reason + (actual == path ? "" : "; found as \(actual)"))
        }
        return file
    }

    private static func validateHeader(at file: URL) throws {
        let values = try file.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey])
        guard values.isSymbolicLink != true else {
            throw ResourceIssue(description: "symbolic link file rejected")
        }
        guard values.isRegularFile == true, let length = values.fileSize else {
            throw ResourceIssue(description: "not a regular resource file")
        }
        func invalid(_ reason: String) -> ResourceIssue {
            ResourceIssue(description: "\(reason); bytes=\(length)")
        }
        guard length > 10 else { throw invalid("truncated resource header") }
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        guard let header = try handle.read(upToCount: 14), header.count >= 10 else {
            throw invalid("truncated resource header")
        }
        switch file.pathExtension.lowercased() {
        case "xnb":
            guard header.prefix(3) == Data("XNB".utf8) else { throw invalid("incorrect XNB signature") }
            guard [119, 109, 120].contains(header[3]) else {
                throw invalid("unsupported XNB platform byte \(header[3])")
            }
            guard [4, 5].contains(header[4]) else { throw invalid("unsupported XNB version \(header[4])") }
            let size = (0..<4).reduce(UInt64(0)) { $0 | (UInt64(header[6 + $1]) << (8 * $1)) }
            guard size == length else { throw invalid("XNB declared size \(size) does not match file size") }
            guard header[5] & 0xc0 == 0 || header.count == 14 && length > 14 else {
                throw invalid("truncated compressed XNB header")
            }
        case "xwb":
            guard length >= 52 else { throw invalid("truncated wave bank header") }
            guard header.prefix(4) == Data("WBND".utf8) else { throw invalid("incorrect wave bank signature") }
        case "xsb":
            guard length >= 138 else { throw invalid("truncated sound bank header") }
            guard header.prefix(4) == Data("SDBK".utf8) else { throw invalid("incorrect sound bank signature") }
        case "xgs":
            guard length >= 77 else { throw invalid("truncated audio settings header") }
            guard header.prefix(4) == Data("XGSF".utf8) else { throw invalid("incorrect audio settings signature") }
        default:
            throw invalid("unsupported resource extension")
        }
    }

    static func validate(at root: URL, paths: [String], cancelled: () -> Bool = { false }) throws {
        guard !paths.isEmpty else { throw ZipExtractor.ZipError.invalidArchive("Content inventory unavailable") }
        var firstFailures = [String]()
        var failures = 0
        var resolver = ResourceResolver(root: root)
        for path in paths {
            if cancelled() { throw ZipExtractor.ZipError.cancelled }
            do {
                _ = try validatedFile(path, using: &resolver)
            } catch {
                failures += 1
                if firstFailures.count < 12 {
                    let reason = (error as? ResourceIssue)?.description ?? "cannot read resource: \(error.localizedDescription)"
                    firstFailures.append("\(path) [\(reason)]")
                }
            }
        }
        if failures > 0 {
            throw ZipExtractor.ZipError.invalidArchive("\(failures) missing or invalid resources in \(profile). Content directory: \(root.path). First entries: " + firstFailures.joined(separator: ", "))
        }
    }

    static func bundledPaths() throws -> [String] {
        guard let url = Bundle.main.url(forResource: profile, withExtension: "txt") else {
            throw ZipExtractor.ZipError.ioError("Bundled resource inventory missing")
        }
        return try String(contentsOf: url, encoding: .utf8).split(separator: "\n").map(String.init)
    }
}

extension ContentInventory {
    static func stagePreparedMobile(artwork: URL, music: URL, sounds: URL, at destination: URL,
                                    paths: [String], cancelled: () -> Bool) throws {
        guard !paths.isEmpty else { throw ZipExtractor.ZipError.invalidArchive("Content inventory unavailable") }
        var inputs: [(source: URL, path: String)] = []
        var missing: [String] = []
        var artworkResolver = ResourceResolver(root: artwork)
        var musicResolver = ResourceResolver(root: music)
        var soundsResolver = ResourceResolver(root: sounds)
        for path in paths {
            if cancelled() { throw ZipExtractor.ZipError.cancelled }
            let source: URL?
            if path.hasPrefix("Sounds/") {
                let relative = String(path.dropFirst("Sounds/".count)).lowercased()
                source = try? validatedFile(relative, using: &soundsResolver)
            } else if path.hasPrefix("Images/") || path.hasPrefix("Fonts/") {
                source = try? validatedFile(path, using: &artworkResolver)
            } else {
                source = try? validatedFile(path, using: &musicResolver)
            }
            if let source = source {
                inputs.append((source, path))
            } else {
                missing.append(path)
            }
        }

        let fm = FileManager.default
        try fm.createDirectory(at: destination, withIntermediateDirectories: true)
        if missing.isEmpty {
            let content = destination.appendingPathComponent("Content", isDirectory: true)
            for (source, path) in inputs {
                if cancelled() { throw ZipExtractor.ZipError.cancelled }
                let target = content.appendingPathComponent(path)
                try fm.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
                try fm.linkItem(at: source, to: target)
            }
        }
        if cancelled() { throw ZipExtractor.ZipError.cancelled }
        let report: [String: Any] = ["referenceProfile": profile, "referenceCount": paths.count,
                                    "missingCount": missing.count, "missingPaths": missing]
        let data = try JSONSerialization.data(withJSONObject: report, options: [.prettyPrinted, .sortedKeys])
        try data.write(to: destination.appendingPathComponent("content.json"), options: .atomic)
    }

    static func stageFolder(_ selected: URL, at destination: URL,
                            cancelled: () -> Bool, progress: (String, Int) -> Void) throws {
        let fm = FileManager.default
        let nested = selected.appendingPathComponent("Content")
        let root = fm.fileExists(atPath: nested.appendingPathComponent("Images").path) ? nested : selected
        let keys: Set<URLResourceKey> = [.isDirectoryKey, .isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey]
        var enumerationError: Error?
        guard let iterator = fm.enumerator(at: root, includingPropertiesForKeys: Array(keys), options: [.skipsHiddenFiles],
                                           errorHandler: { _, error in enumerationError = error; return false }) else {
            throw ZipExtractor.ZipError.ioError("Unable to read the selected folder")
        }
        let prefix = root.standardizedFileURL.path + "/"
        var files = [(URL, String)]()
        var bytes: Int64 = 0
        var entries = 0
        for case let file as URL in iterator {
            if cancelled() { throw ZipExtractor.ZipError.cancelled }
            entries += 1
            guard entries <= 100_000 else { throw ZipExtractor.ZipError.invalidArchive("Folder entry limit exceeded") }
            let values = try file.resourceValues(forKeys: keys)
            guard values.isSymbolicLink != true, file.standardizedFileURL.path.hasPrefix(prefix) else {
                throw ZipExtractor.ZipError.invalidArchive("Folder contains a symbolic link or invalid path")
            }
            guard values.isRegularFile == true, ["xnb", "xgs", "xwb", "xsb"].contains(file.pathExtension.lowercased()) else { continue }
            guard let size = values.fileSize, (0...2_147_483_648).contains(size) else {
                throw ZipExtractor.ZipError.invalidArchive("Unsupported resource size")
            }
            bytes += Int64(size)
            guard bytes <= 8_589_934_592 else { throw ZipExtractor.ZipError.invalidArchive("Resource folder exceeds 8 GiB") }
            files.append((file, String(file.standardizedFileURL.path.dropFirst(prefix.count))))
        }
        if let error = enumerationError { throw error }
        try fm.createDirectory(at: destination, withIntermediateDirectories: true)
        let free = try fm.attributesOfFileSystem(forPath: destination.path)[.systemFreeSize] as? NSNumber
        if let free = free, free.int64Value < bytes { throw ZipExtractor.ZipError.ioError("Insufficient storage for resource folder") }
        for (index, entry) in files.enumerated() {
            if cancelled() { throw ZipExtractor.ZipError.cancelled }
            let target = destination.appendingPathComponent(entry.1)
            try fm.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
            try fm.copyItem(at: entry.0, to: target)
            if index % 128 == 0 { progress("Copying resource folder", index * 100 / files.count) }
        }
    }

    static func beforeLaunch(_ content: URL, checkMods: @escaping () throws -> Void, completion: @escaping (Error?) -> Void) {
        DispatchQueue.global(qos: .userInitiated).async {
            do {
                try checkMods()
                try validate(at: content, paths: bundledPaths())
                DispatchQueue.main.async { completion(nil) }
            } catch {
                DispatchQueue.main.async { completion(error) }
            }
        }
    }
}

enum TmlReleaseProfile {
    static let baselineTag = "v2025.12.3.0"
    static let baselineTerraria = "1.4.4.9"
    static let downloadURL = "https://github.com/tModLoader/tModLoader/releases/download/\(baselineTag)/tModLoader.zip"

    static func canonicalTag(_ tag: String) -> String {
        tag.hasPrefix("v") ? tag : "v" + tag
    }

    // Values come from InstallVerifier.cs at the corresponding upstream tags.
    // Unknown and locally imported releases do not have a verified target.
    static func terrariaVersion(for tag: String) -> String? {
        switch canonicalTag(tag) {
        case baselineTag: return baselineTerraria
        case "v2026.09.3.1", "v2026.10.3.1": return "1.4.5.8"
        default: return nil
        }
    }

    static func incompatibility(for tag: String) -> String? {
        guard let target = terrariaVersion(for: tag), target != baselineTerraria else { return nil }
        return "tModLoader \(tag) requires Terraria \(target). This build checks Terraria \(baselineTerraria) Content. Install tModLoader \(baselineTag) from the iOS release catalog."
    }
}

enum MobileTerrariaProfile {
    static func validateInfo(at url: URL) throws {
        let plist = try PropertyListSerialization.propertyList(from: Data(contentsOf: url), format: nil)
        guard let info = plist as? [String: Any],
              info["CFBundleIdentifier"] as? String == "com.505games.terraria",
              info["CFBundleShortVersionString"] as? String == "4.4.9",
              info["CFBundleVersion"] as? String == "100993" else {
            throw ZipExtractor.ZipError.invalidArchive("This import profile supports Terraria Mobile 1.4.4.9 Build 993.")
        }
    }
}
