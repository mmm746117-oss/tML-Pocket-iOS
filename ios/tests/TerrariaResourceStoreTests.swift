import Foundation

@main
struct TerrariaResourceStoreTests {
    static func main() throws {
        let fm = FileManager.default
        let root = fm.temporaryDirectory.appendingPathComponent("terraria-removal-" + UUID().uuidString)
        try fm.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: root) }

        func write(_ url: URL, _ text: String = "retained bytes") throws {
            try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data(text.utf8).write(to: url)
        }
        func check(_ condition: @autoclosure () -> Bool, _ label: String) {
            precondition(condition(), "FAIL: " + label)
            print("PASS: " + label)
        }
        func checkBytes(_ url: URL, _ expected: String = "retained bytes") throws {
            let actual = try Data(contentsOf: url)
            check(actual == Data(expected.utf8), "preserved " + url.lastPathComponent)
        }
        func expectUnsafe(_ operation: () throws -> Void, _ label: String) throws {
            do {
                try operation()
                fatalError("FAIL: accepted " + label)
            } catch TerrariaResourceStore.StoreError.unsafePath {
                print("PASS: rejected " + label)
            }
        }

        let documents = root.appendingPathComponent("Documents")
        let store = TerrariaResourceStore(documentsDirectory: documents)
        check(!store.hasResources(.desktop), "missing desktop directory is absent")
        check(!store.hasResources(.mobileIPA), "missing mobile directory is absent")
        let absent = try store.remove(.desktop)
        check(!absent.removed && absent.cleanupWarning == nil, "absent removal is a no-op")

        let desktop = store.directory(for: .desktop)
        let mobile = store.directory(for: .mobileIPA)
        try fm.createDirectory(at: desktop.appendingPathComponent("Content"), withIntermediateDirectories: true)
        check(!store.hasResources(.desktop), "empty automatic desktop Content shell is absent")
        try write(desktop.appendingPathComponent("Content/.partial"))
        check(store.hasResources(.desktop), "partial hidden import is manageable")
        _ = try store.remove(.desktop)
        try fm.createDirectory(at: desktop, withIntermediateDirectories: true)
        check(!store.hasResources(.desktop), "empty desktop directory is absent")
        let empty = try store.remove(.desktop)
        check(!empty.removed, "empty shell removal reports no imported resources")
        try fm.createDirectory(at: mobile, withIntermediateDirectories: true)
        check(store.hasResources(.mobileIPA), "empty partial mobile import is manageable")

        let protectedFiles = [
            "userdata/tModLoader/Players/Player.plr",
            "userdata/tModLoader/Worlds/World.wld",
            "userdata/Mods/Example.tmod",
            "userdata/ModPacks/Test/enabled.json",
            "userdata/config.json",
            "launcher-settings.json",
            "games/tmodloader/tModLoader.dll",
            "Imports/original-ipa/Terraria.ipa",
            "Terraria-1.4.4.9.zip",
            "Imports/TerrariaMobile.backup/keep.txt",
            "games/terraria-backup/keep.txt"
        ].map { documents.appendingPathComponent($0) }
        for file in protectedFiles { try write(file) }
        let desktopExe = desktop.appendingPathComponent("Terraria.exe")
        let desktopAsset = desktop.appendingPathComponent("Content/Images/Item_1.xnb")
        let mobileAsset = mobile.appendingPathComponent("game-files/Content/Images/Item_1.xnb")
        try write(desktopExe)
        try write(desktopAsset)
        try write(mobileAsset)
        try fm.createSymbolicLink(at: mobile.appendingPathComponent("linked-saves"),
                                  withDestinationURL: documents.appendingPathComponent("userdata"))
        try fm.createSymbolicLink(at: mobile.appendingPathComponent("linked-mod.tmod"),
                                  withDestinationURL: protectedFiles[2])
        let mobileResult = try store.remove(.mobileIPA)
        check(mobileResult.removed && mobileResult.cleanupWarning == nil, "mobile import removed with interior symlinks")
        check(!store.hasResources(.mobileIPA), "mobile import no longer available")
        try checkBytes(desktopExe)
        try checkBytes(desktopAsset)
        for file in protectedFiles { try checkBytes(file) }
        try write(mobileAsset)
        let desktopResult = try store.remove(.desktop)
        check(desktopResult.removed && desktopResult.cleanupWarning == nil, "desktop import removed")
        check(!store.hasResources(.desktop), "desktop import no longer available")
        try checkBytes(mobileAsset)
        for file in protectedFiles { try checkBytes(file) }

        // A damaged import can be a file instead of a directory. Its sibling data remains safe.
        try write(desktop, "partial import")
        check(store.hasResources(.desktop), "file at desktop location is manageable")
        let damaged = try store.remove(.desktop)
        check(damaged.removed, "damaged file import removed")

        for target in [TerrariaResourceStore.Target.desktop, .mobileIPA] {
            let location = store.directory(for: target)
            if fm.fileExists(atPath: location.path) { try fm.removeItem(at: location) }
            try fm.createSymbolicLink(at: location, withDestinationURL: documents.appendingPathComponent("userdata"))
            check(store.hasResources(target), "redirected import stays visible for diagnostics")
            try expectUnsafe({ _ = try store.remove(target) }, "target symlink for " + target.rawValue)
            for file in protectedFiles { try checkBytes(file) }
            try fm.removeItem(at: location)
            try fm.createSymbolicLink(at: location, withDestinationURL: documents.appendingPathComponent("missing"))
            try expectUnsafe({ _ = try store.remove(target) }, "dangling target symlink for " + target.rawValue)
            try fm.removeItem(at: location)
        }

        for target in [TerrariaResourceStore.Target.desktop, .mobileIPA] {
            let redirectedDocuments = root.appendingPathComponent("redirect-" + target.rawValue)
            let redirectedStore = TerrariaResourceStore(documentsDirectory: redirectedDocuments)
            let parent = redirectedStore.directory(for: target).deletingLastPathComponent()
            try fm.createDirectory(at: redirectedDocuments, withIntermediateDirectories: true)
            try fm.createSymbolicLink(at: parent, withDestinationURL: documents.appendingPathComponent("userdata"))
            try expectUnsafe({ _ = try redirectedStore.remove(target) }, "ancestor symlink for " + target.rawValue)
            for file in protectedFiles { try checkBytes(file) }
        }

        try write(desktopExe)
        do {
            _ = try store.remove(.desktop, cancelled: { true })
            fatalError("FAIL: cancellation ignored")
        } catch TerrariaResourceStore.StoreError.cancelled {
            print("PASS: cancellation before removal leaves active import intact")
        }
        try checkBytes(desktopExe)

        let games = desktop.deletingLastPathComponent()
        let interrupted = games.appendingPathComponent(".removed-terraria-" + UUID().uuidString)
        let unrelated = games.appendingPathComponent(".removed-terraria-not-a-uuid/keep.txt")
        try write(interrupted.appendingPathComponent("Content/stale.xnb"))
        try write(unrelated)
        let removalLink = games.appendingPathComponent(".removed-terraria-" + UUID().uuidString)
        try fm.createSymbolicLink(at: removalLink, withDestinationURL: documents.appendingPathComponent("userdata"))
        let cleanup = try store.remove(.desktop)
        check(cleanup.removed, "removal commits before storage cleanup")
        check(cleanup.cleanupWarning != nil, "redirected retired directory produces cleanup warning")
        check(!fm.fileExists(atPath: desktop.path), "cleanup failure never restores a partly deleted import")
        check(!fm.fileExists(atPath: interrupted.path), "previous interrupted removal is reclaimed")
        try checkBytes(unrelated)
        for file in protectedFiles { try checkBytes(file) }
        try fm.removeItem(at: removalLink)
        let repeated = try store.remove(.desktop)
        check(repeated.cleanupWarning == nil, "repeated removal remains safe")

        try write(mobileAsset)
        let replacedRoot = root.appendingPathComponent("replaced-documents")
        try fm.createDirectory(at: replacedRoot, withIntermediateDirectories: true)
        let replacedStore = TerrariaResourceStore(documentsDirectory: replacedRoot)
        try fm.removeItem(at: replacedRoot)
        try fm.createSymbolicLink(at: replacedRoot, withDestinationURL: documents)
        try expectUnsafe({ _ = try replacedStore.remove(.mobileIPA) }, "documents root redirected after initialization")
        try checkBytes(mobileAsset)
        print("All Terraria resource removal tests passed.")
    }
}
