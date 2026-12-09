import Foundation

@main
struct ContentPreflightTests {
    static func main() throws {
        let fm = FileManager.default
        let root = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? fm.removeItem(at: root) }
        let images = root.appendingPathComponent("Images")
        try fm.createDirectory(at: images, withIntermediateDirectories: true)
        func check(_ expected: Bool, _ label: String) {
            guard ZipExtractor.hasDesktopImageContent(at: root) == expected else {
                fatalError("FAIL: " + label)
            }
            print("PASS: " + label)
        }
        check(false, "empty Images rejected")
        let file = images.appendingPathComponent("sample.xnb")
        try Data("not an XNB".utf8).write(to: file)
        check(false, "wrong magic rejected")
        try Data([88, 78, 66, 119, 5, 0, 12, 0, 0, 0, 0]).write(to: file)
        check(false, "truncated XNB rejected")
        // Synthetic header only: this intentionally does not certify a valid game asset.
        try Data([88, 78, 66, 119, 5, 0, 11, 0, 0, 0, 0]).write(to: file)
        check(true, "matching synthetic XNB header accepted")
        try fm.removeItem(at: file)
        let target = root.appendingPathComponent("outside.xnb")
        try Data([88, 78, 66, 119, 5, 0, 11, 0, 0, 0, 0]).write(to: target)
        try fm.createSymbolicLink(at: file, withDestinationURL: target)
        check(false, "symlink image rejected")
        let fixtures = URL(fileURLWithPath: CommandLine.arguments[1])
        for name in ["stored", "deflated"] {
            let destination = root.appendingPathComponent(name)
            try ZipExtractor.extract(zipURL: fixtures.appendingPathComponent(name + ".zip"), to: destination)
            let data = try Data(contentsOf: destination.appendingPathComponent("probe.txt"))
            precondition(data == Data("tML Pocket".utf8))
        }
        for name in ["truncated", "checksum"] {
            do {
                try ZipExtractor.extract(zipURL: fixtures.appendingPathComponent(name + ".zip"), to: root.appendingPathComponent(name))
                fatalError("Accepted " + name)
            } catch is ZipExtractor.ZipError { print("PASS: rejected " + name) }
        }
        let filtered = root.appendingPathComponent("filtered")
        try ZipExtractor.extract(zipURL: fixtures.appendingPathComponent("filtered.zip"), to: filtered, mode: .terrariaContent)
        let content = filtered.appendingPathComponent("Content")
        precondition(!fm.fileExists(atPath: content.appendingPathComponent("extra.exe").path))
        let preserved = try Data(contentsOf: filtered.appendingPathComponent("Terraria.exe"))
        precondition(preserved == Data("synthetic executable bytes".utf8))
        precondition(!fm.fileExists(atPath: filtered.appendingPathComponent("helper.exe").path))
        try ContentInventory.validate(at: content, paths: ["Images/Item_1.xnb"])
        do {
            try ContentInventory.validate(at: content, paths: ContentInventory.anchors)
            fatalError("Single image passed baseline inventory")
        } catch is ZipExtractor.ZipError { print("PASS: incomplete inventory rejected") }
        try checkContentCasing(fixtures: fixtures, root: root)
        do {
            try ZipExtractor.extract(zipURL: fixtures.appendingPathComponent("stored.zip"), to: root.appendingPathComponent("cancel"), cancelled: { true })
            fatalError("Cancellation ignored")
        } catch ZipExtractor.ZipError.cancelled { print("PASS: cancellation") }
        let mod = root.appendingPathComponent("fixture.tmod")
        let info = Data([13]) + Data("modReferences".utf8) + Data([5]) + Data("Music".utf8) + Data([0, 0])
        var body = Data([4]) + Data("Demo".utf8) + Data([3]) + Data("1.0".utf8)
        body.append(contentsOf: [1, 0, 0, 0, 4])
        body.append(Data("Info".utf8))
        for _ in 0..<2 { body.append(contentsOf: [UInt8(info.count), 0, 0, 0]) }
        body.append(info)
        let header = Data("TMOD".utf8) + Data([3]) + Data("1.4".utf8) + Data(repeating: 0, count: 276)
        try (header + Data([UInt8(body.count), 0, 0, 0]) + body).write(to: mod)
        let metadata = try TmodHeader(mod)
        precondition(metadata.name == "Demo" && metadata.version == "1.0" && metadata.loaderVersion == "1.4" && metadata.dependencies == ["Music"])
        print("PASS: modern tmod header, content resource filter and ZIP round trip")

        let checkpoints = """
        99 123 probe|PASS|Previous run
        100 123 qualification-runtime|.NET 11
        100 123 probe|PASS|Native bridge display
        101 123 probe|FAIL|Metal device creation
        101 123 probe|SKIPPED|Native MonoMod hook
        101 123 probe|OK|Unrecognized result
        102 123 probe|PASS|Partial append
        """
        let qualification = QualificationLog.read(checkpoints, since: Date(timeIntervalSince1970: 100))
        precondition(qualification.runtime == ".NET 11")
        precondition(qualification.probes.compactMap { $0["status"] } == ["PASS", "FAIL", "SKIPPED"])
        precondition(qualification.probes.first?["name"] == "Native bridge display")
        print("PASS: completed native probe rows survive partial output and old sessions")
        precondition(TmlReleaseProfile.terrariaVersion(for: "2025.12.3.0") == "1.4.4.9")
        precondition(TmlReleaseProfile.terrariaVersion(for: "v2026.10.3.1") == "1.4.5.8")
        precondition(TmlReleaseProfile.incompatibility(for: "v2026.10.3.1")?.contains("v2025.12.3.0") == true)
        precondition(TmlReleaseProfile.incompatibility(for: "v2025.12.3.0") == nil)
        precondition(TmlReleaseProfile.terrariaVersion(for: "Local ZIP") == nil)
        precondition(TmlReleaseProfile.incompatibility(for: "v2026.11.1.0") == nil)
        print("PASS: release target checks reject known mismatches and leave unknown targets unverified")

        let prepared = root.appendingPathComponent("mobile-complete")
        try ZipExtractor.extract(zipURL: fixtures.appendingPathComponent("mobile-complete.ipa"), to: prepared,
                                 mode: .terrariaMobileIpa)
        try MobileTerrariaProfile.validateInfo(at: prepared.appendingPathComponent("Info.plist"))
        let extracted = try fm.contentsOfDirectory(atPath: prepared.path)
        precondition(Set(extracted) == Set(["Info.plist", "data.unity3d", "resources.resource"]))
        let missing = root.appendingPathComponent("mobile-missing")
        do {
            try ZipExtractor.extract(zipURL: fixtures.appendingPathComponent("mobile-missing.ipa"), to: missing,
                                     mode: .terrariaMobileIpa)
            fatalError("Accepted mobile archive without audio stream")
        } catch ZipExtractor.ZipError.invalidArchive {
            precondition(!fm.fileExists(atPath: missing.path))
        }
        let different = root.appendingPathComponent("mobile-other-build")
        try ZipExtractor.extract(zipURL: fixtures.appendingPathComponent("mobile-other-build.ipa"), to: different,
                                 mode: .terrariaMobileIpa)
        do {
            try MobileTerrariaProfile.validateInfo(at: different.appendingPathComponent("Info.plist"))
            fatalError("Accepted an unqualified Terraria Mobile build")
        } catch ZipExtractor.ZipError.invalidArchive { }
        print("PASS: mobile IPA extracts only the required resources and rejects missing files and unknown builds")

        let sounds = prepared.appendingPathComponent("sound-effects", isDirectory: true)
        try fm.createDirectory(at: sounds, withIntermediateDirectories: true)
        try fm.copyItem(at: target, to: sounds.appendingPathComponent("chat.xnb"))
        let gameFiles = prepared.appendingPathComponent("game-files", isDirectory: true)
        let required = ["Images/Item_1.xnb", "Sounds/Chat.xnb"]
        try ContentInventory.stagePreparedMobile(artwork: content, music: prepared, sounds: sounds,
            at: gameFiles, paths: required, cancelled: { false })
        let assembled = gameFiles.appendingPathComponent("Content", isDirectory: true)
        try ContentInventory.validate(at: assembled, paths: required)
        let assembledSounds = try fm.contentsOfDirectory(atPath: assembled.appendingPathComponent("Sounds").path)
        precondition(assembledSounds == ["Chat.xnb"])

        let incomplete = prepared.appendingPathComponent("incomplete-game-files", isDirectory: true)
        try ContentInventory.stagePreparedMobile(artwork: content, music: prepared, sounds: sounds,
            at: incomplete, paths: required + ["Sounds/Menu_Open.xnb"], cancelled: { false })
        precondition(!fm.fileExists(atPath: incomplete.appendingPathComponent("Content").path))
        let data = try Data(contentsOf: incomplete.appendingPathComponent("content.json"))
        let coverage = try JSONSerialization.jsonObject(with: data) as? [String: Any]
        precondition(coverage?["missingPaths"] as? [String] == ["Sounds/Menu_Open.xnb"])
        print("PASS: mobile resource staging uses desktop filename casing and reports incomplete coverage")
    }

    private static func checkContentCasing(fixtures: URL, root: URL) throws {
        let fm = FileManager.default
        let archive = fixtures.appendingPathComponent("content-casing.zip")
        let originalArchive = try Data(contentsOf: archive)
        let destination = root.appendingPathComponent("content-casing")
        try ZipExtractor.extract(zipURL: archive, to: destination, mode: .terrariaContent)
        let content = destination.appendingPathComponent("Content")
        // The public reference metadata keeps these four historical spellings.
        // tML 2025.12's TMLContentManager.TryFixFileCasings renames them on launch.
        let originalNames = ["TIles_650", "gore_240", "projectile_179", "projectile_618"]
        let canonicalNames = ["Tiles_650", "Gore_240", "Projectile_179", "Projectile_618"]
        let required = originalNames.map { "Images/" + $0 + ".xnb" }
        try ContentInventory.validate(at: content, paths: required)
        for (original, canonical) in zip(originalNames, canonicalNames) {
            let source = content.appendingPathComponent("Images/\(original).xnb")
            let temporary = content.appendingPathComponent("Images/rename-\(UUID().uuidString)")
            try fm.moveItem(at: source, to: temporary)
            try fm.moveItem(at: temporary, to: content.appendingPathComponent("Images/\(canonical).xnb"))
        }
        try ContentInventory.validate(at: content, paths: required)
        precondition(ContentInventory.hasHeaders(required, under: content))
        let untouchedArchive = try Data(contentsOf: archive)
        let executable = try Data(contentsOf: destination.appendingPathComponent("Terraria.exe"))
        precondition(untouchedArchive == originalArchive)
        precondition(executable == Data("synthetic executable bytes".utf8))
        print("PASS: nested Windows ZIP remains valid after tML corrects all four filenames; original ZIP and executable bytes retained")

        let prepared = root.appendingPathComponent("case-prepared-mobile")
        try ContentInventory.stagePreparedMobile(artwork: content, music: content, sounds: content,
            at: prepared, paths: required, cancelled: { false })
        try ContentInventory.validate(at: prepared.appendingPathComponent("Content"), paths: required)
        print("PASS: prepared content copies the resolved filename when inventory casing differs")

        func expectFailure(_ path: String, _ reason: String, at directory: URL? = nil) throws {
            let selected = directory ?? content
            do {
                try ContentInventory.validate(at: selected, paths: [path])
                fatalError("Accepted invalid resource: \(path)")
            } catch ZipExtractor.ZipError.invalidArchive(let message) {
                precondition(message.contains(reason), message)
                precondition(message.contains(selected.path), message)
            }
        }
        let valid = Data([88, 78, 66, 119, 5, 0, 11, 0, 0, 0, 0])
        let image = content.appendingPathComponent("Images/Gore_240.xnb")
        for (offset, value, reason) in [(0, UInt8(0), "incorrect XNB signature"),
                                        (3, UInt8(97), "unsupported XNB platform byte 97"),
                                        (4, UInt8(6), "unsupported XNB version 6"),
                                        (5, UInt8(128), "truncated compressed XNB header"),
                                        (6, UInt8(12), "XNB declared size 12 does not match file size")] {
            var corrupt = valid
            corrupt[offset] = value
            try corrupt.write(to: image)
            try expectFailure("Images/gore_240.xnb", reason)
            precondition(!ContentInventory.hasHeader("Images/gore_240.xnb", under: content))
        }
        try valid.write(to: image)
        try expectFailure("Images/Absent.xnb", "[missing]")
        try expectFailure("../outside.xnb", "invalid relative resource path")
        try expectFailure("images/Gore_240.xnb", "directory casing mismatch")
        print("PASS: case fallback retains signature, platform, version, compression, length and path checks with specific errors")

        let outside = root.appendingPathComponent("outside-case.xnb")
        try valid.write(to: outside)
        try fm.removeItem(at: image)
        try fm.createSymbolicLink(at: image, withDestinationURL: outside)
        try expectFailure("Images/gore_240.xnb", "symbolic link file rejected")
        let linkedDirectory = root.appendingPathComponent("linked-directory")
        try fm.createDirectory(at: linkedDirectory, withIntermediateDirectories: true)
        try fm.createSymbolicLink(at: linkedDirectory.appendingPathComponent("Images"),
                                 withDestinationURL: content.appendingPathComponent("Images"))
        try expectFailure("Images/Tiles_650.xnb", "symbolic link directory rejected", at: linkedDirectory)
        print("PASS: case fallback rejects file and parent directory symlinks")

        let ambiguous = root.appendingPathComponent("ambiguous")
        try fm.createDirectory(at: ambiguous, withIntermediateDirectories: true)
        try valid.write(to: ambiguous.appendingPathComponent("Item.xnb"))
        try valid.write(to: ambiguous.appendingPathComponent("item.xnb"))
        if try fm.contentsOfDirectory(atPath: ambiguous.path).count == 2 {
            try expectFailure("Item.xnb", "ambiguous filename casing", at: ambiguous)
            try expectFailure("ITEM.xnb", "ambiguous filename casing", at: ambiguous)
            print("PASS: ambiguous case collisions rejected even when one spelling matches exactly")
        } else {
            print("SKIPPED: case collision fixture requires a case-sensitive filesystem")
        }
        do {
            try ContentInventory.validate(at: content, paths: required, cancelled: { true })
            fatalError("Inventory cancellation ignored")
        } catch ZipExtractor.ZipError.cancelled { print("PASS: case-aware inventory remains cancellable") }
    }
}
