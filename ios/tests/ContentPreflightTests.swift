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
    }
}
