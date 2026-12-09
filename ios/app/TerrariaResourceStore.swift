import Foundation

/// Owns only the two imported resource locations. User data and source archives are separate.
struct TerrariaResourceStore {
    enum Target: String {
        case desktop
        case mobileIPA

        fileprivate var parentName: String { self == .desktop ? "games" : "Imports" }
        fileprivate var directoryName: String { self == .desktop ? "terraria" : "TerrariaMobile" }
        fileprivate var removalPrefix: String { ".removed-\(directoryName)-" }
    }

    struct RemovalResult {
        let removed: Bool
        let cleanupWarning: String?
    }

    enum StoreError: LocalizedError {
        case unsafePath(String)
        case cancelled

        var errorDescription: String? {
            switch self {
            case .unsafePath(let path):
                return "Cannot remove imported resources because their location is redirected or is not a directory: \(path)"
            case .cancelled:
                return "Resource removal cancelled."
            }
        }
    }

    private let documentsDirectory: URL
    private let fileManager = FileManager.default

    init(documentsDirectory: URL) {
        // Resolve the system's /var and temporary-directory aliases once. Below this trusted
        // root, every directory must remain a real directory rather than a symbolic link.
        self.documentsDirectory = documentsDirectory.resolvingSymlinksInPath().standardizedFileURL
    }

    func directory(for target: Target) -> URL {
        documentsDirectory.appendingPathComponent(target.parentName, isDirectory: true)
            .appendingPathComponent(target.directoryName, isDirectory: true)
    }

    func hasResources(_ target: Target) -> Bool {
        do {
            guard try validatedParent(for: target) != nil else { return false }
            let location = directory(for: target)
            guard let type = try itemType(at: location) else { return false }
            if target == .mobileIPA || type != .typeDirectory { return true }
            let children = try fileManager.contentsOfDirectory(at: location, includingPropertiesForKeys: nil)
            guard !children.isEmpty else { return false }
            // The launcher creates this empty shell before the first desktop import.
            if children.count == 1, children[0].lastPathComponent == "Content",
               try itemType(at: children[0]) == .typeDirectory {
                return try !fileManager.contentsOfDirectory(at: children[0], includingPropertiesForKeys: nil).isEmpty
            }
            return true
        } catch {
            // Keep management available for an unreadable or redirected import, so an action
            // can report its actual error instead of silently presenting it as absent.
            return true
        }
    }

    /// Call on the operation worker with imports and game launch locked by the controller.
    /// Cancellation applies until the rename commits removal; cleanup then runs to completion.
    func remove(_ target: Target, cancelled: () -> Bool = { false }) throws -> RemovalResult {
        if cancelled() { throw StoreError.cancelled }
        guard let parent = try validatedParent(for: target) else {
            return RemovalResult(removed: false, cleanupWarning: nil)
        }
        let location = directory(for: target)
        let type = try itemType(at: location)
        guard type != .typeSymbolicLink else { throw StoreError.unsafePath(location.path) }
        let hadResources = hasResources(target)
        if type != nil {
            let retired = parent.appendingPathComponent(target.removalPrefix + UUID().uuidString)
            if cancelled() { throw StoreError.cancelled }
            // Same-parent rename is the commit point. A crash or cleanup error must never
            // expose a partly deleted installation at the active resource location.
            try fileManager.moveItem(at: location, to: retired)
        }
        let warning = cleanupRemovedResources(target, in: parent)
        return RemovalResult(removed: hadResources, cleanupWarning: warning)
    }

    private func validatedParent(for target: Target) throws -> URL? {
        guard let rootType = try itemType(at: documentsDirectory) else { return nil }
        guard rootType == .typeDirectory else { throw StoreError.unsafePath(documentsDirectory.path) }
        let parent = documentsDirectory.appendingPathComponent(target.parentName, isDirectory: true)
        guard let parentType = try itemType(at: parent) else { return nil }
        guard parentType == .typeDirectory,
              parent.resolvingSymlinksInPath().standardizedFileURL.path == parent.path else {
            throw StoreError.unsafePath(parent.path)
        }
        return parent
    }

    private func itemType(at location: URL) throws -> FileAttributeType? {
        do {
            return try fileManager.attributesOfItem(atPath: location.path)[.type] as? FileAttributeType
        } catch let error as NSError where error.domain == NSCocoaErrorDomain &&
            (error.code == NSFileNoSuchFileError || error.code == NSFileReadNoSuchFileError) {
            return nil
        }
    }

    private func cleanupRemovedResources(_ target: Target, in parent: URL) -> String? {
        do {
            let children = try fileManager.contentsOfDirectory(at: parent, includingPropertiesForKeys: nil)
            var failure: String?
            for child in children {
                let name = child.lastPathComponent
                guard name.hasPrefix(target.removalPrefix),
                      UUID(uuidString: String(name.dropFirst(target.removalPrefix.count))) != nil else { continue }
                do {
                    guard try itemType(at: child) != .typeSymbolicLink else {
                        throw StoreError.unsafePath(child.path)
                    }
                    // FileManager removes links inside the retired tree themselves; it does
                    // not traverse their destinations. Tests cover links into saves and mods.
                    try fileManager.removeItem(at: child)
                } catch {
                    failure = error.localizedDescription
                }
            }
            if let failure {
                return "Resources were removed from the launcher, but some storage could not be cleared: \(failure)"
            }
            return nil
        } catch {
            return "Resources were removed from the launcher, but storage cleanup could not finish: \(error.localizedDescription)"
        }
    }
}
