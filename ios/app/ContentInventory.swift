import Foundation

enum ContentInventory {
    static let profile = "pocket-desktop-inventory-v1"
    static let anchors = ["Images/Item_1.xnb", "Images/Tiles_0.xnb", "Fonts/Mouse_Text.xnb",
                          "Sounds/Chat.xnb", "Sound Bank.xsb", "Wave Bank.xwb", "TerrariaMusic.xgs"]

    static func hasHeader(_ path: String, under root: URL) -> Bool {
        let base = root.resolvingSymlinksInPath().standardizedFileURL
        let file = base.appendingPathComponent(path)
        guard file.resolvingSymlinksInPath().standardizedFileURL.path == file.standardizedFileURL.path,
              let values = try? file.resourceValues(forKeys: [.isRegularFileKey, .fileSizeKey]),
              values.isRegularFile == true, let length = values.fileSize, length > 10,
              let handle = try? FileHandle(forReadingFrom: file) else { return false }
        defer { try? handle.close() }
        guard let header = try? handle.read(upToCount: 14), header.count >= 10 else { return false }
        switch file.pathExtension.lowercased() {
        case "xnb":
            let size = (0..<4).reduce(UInt64(0)) { $0 | (UInt64(header[6+$1]) << (8*$1)) }
            return header.prefix(3) == Data("XNB".utf8) && [119, 109, 120].contains(header[3])
                && [4, 5].contains(header[4]) && size == length
                && (header[5] & 0xc0 == 0 || header.count == 14 && length > 14)
        case "xwb": return length >= 52 && header.prefix(4) == Data("WBND".utf8)
        case "xsb": return length >= 138 && header.prefix(4) == Data("SDBK".utf8)
        case "xgs": return length >= 77 && header.prefix(4) == Data("XGSF".utf8)
        default: return false
        }
    }

    static func validate(at root: URL, paths: [String], cancelled: () -> Bool = { false }) throws {
        guard !paths.isEmpty else { throw ZipExtractor.ZipError.invalidArchive("Content inventory unavailable") }
        var firstFailures = [String]()
        var failures = 0
        for path in paths {
            if cancelled() { throw ZipExtractor.ZipError.cancelled }
            if !hasHeader(path, under: root) {
                failures += 1
                if firstFailures.count < 12 {
                    let file = root.appendingPathComponent(path)
                    let exists = FileManager.default.fileExists(atPath: file.path)
                    let size = (try? file.resourceValues(forKeys: [.fileSizeKey]))?.fileSize
                    firstFailures.append("\(path) [\(exists ? "invalid header or file size" : "missing"); bytes=\(size.map(String.init) ?? "unknown")]")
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
        for path in paths {
            if cancelled() { throw ZipExtractor.ZipError.cancelled }
            let root: URL
            let relative: String
            if path.hasPrefix("Sounds/") {
                root = sounds
                relative = String(path.dropFirst("Sounds/".count)).lowercased()
            } else if path.hasPrefix("Images/") || path.hasPrefix("Fonts/") {
                root = artwork
                relative = path
            } else {
                root = music
                relative = path
            }
            if hasHeader(relative, under: root) {
                inputs.append((root.appendingPathComponent(relative), path))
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
