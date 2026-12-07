import Foundation

/// Modern tML header, up to the file table. Reading metadata never loads assemblies.
struct TmodHeader {
    let name: String
    let version: String
    let loaderVersion: String

    init(_ url: URL) throws {
        let invalid = ZipExtractor.ZipError.invalidArchive("Invalid or unsupported .tmod header")
        let file = try FileHandle(forReadingFrom: url)
        defer { try? file.close() }
        let length = try file.seekToEnd()
        try file.seek(toOffset: 0)
        guard let bytes = try file.read(upToCount: 4096), bytes.starts(with: Data("TMOD".utf8)) else { throw invalid }
        var pos = 4
        func string() throws -> String {
            var count = 0
            for shift in [0, 7] {
                guard pos < bytes.count else { throw invalid }
                let next = bytes[pos]
                pos += 1
                count |= Int(next & 127) << shift
                if next < 128 {
                    guard count > 0, count <= 512, count <= bytes.count - pos,
                          let value = String(data: bytes[pos..<pos+count], encoding: .utf8),
                          value.rangeOfCharacter(from: .controlCharacters) == nil else { throw invalid }
                    pos += count
                    return value
                }
            }
            throw invalid
        }
        loaderVersion = try string()
        pos += 20 + 256
        guard pos + 4 <= bytes.count else { throw invalid }
        let size = (0..<4).reduce(UInt64(0)) { $0 | (UInt64(bytes[pos+$1]) << (8*$1)) }
        pos += 4
        guard length - UInt64(pos) == size else { throw invalid }
        name = try string()
        version = try string()
        for field in [version, loaderVersion] {
            let parts = field.split(separator: ".", omittingEmptySubsequences: false)
            guard (2...4).contains(parts.count), parts.allSatisfy({ UInt32($0) != nil }) else { throw invalid }
        }
    }
}
