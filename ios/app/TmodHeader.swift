import Compression
import Foundation

// Sequential reads of the file table use a small refill buffer. Only the Info payload is decoded.
private struct ModReader {
    var data: Data
    var cursor = 0
    var position: UInt64 = 0
    let file: FileHandle?

    init(_ file: FileHandle) { self.file = file; self.data = Data() }
    init(_ data: Data) { self.file = nil; self.data = data }

    mutating func bytes(_ count: Int) throws -> Data {
        guard count >= 0 else { throw TmodHeader.invalid }
        var result = Data()
        while result.count < count {
            if cursor == data.count {
                guard let file = file, let chunk = try file.read(upToCount: 32768), !chunk.isEmpty else { throw TmodHeader.invalid }
                data = chunk
                cursor = 0
            }
            let size = min(count - result.count, data.count - cursor)
            result.append(data[cursor..<cursor + size])
            cursor += size
            position += UInt64(size)
        }
        return result
    }

    mutating func byte() throws -> UInt8 {
        if cursor == data.count { return try bytes(1)[0] }
        defer { cursor += 1; position += 1 }
        return data[cursor]
    }

    mutating func integer() throws -> Int {
        let raw = try bytes(4)
        let result = (0..<4).reduce(0) { $0 | (Int(raw[$1]) << (8*$1)) }
        guard result <= Int(Int32.max) else { throw TmodHeader.invalid }
        return result
    }

    mutating func string(limit: Int) throws -> String {
        var count = 0
        for shift in stride(from: 0, to: 28, by: 7) {
            let value = try byte()
            count |= Int(value & 127) << shift
            guard count <= limit else { throw TmodHeader.invalid }
            if value < 128 {
                guard let text = String(data: try bytes(count), encoding: .utf8) else { throw TmodHeader.invalid }
                return text
            }
        }
        throw TmodHeader.invalid
    }
}

struct TmodHeader {
    static var invalid: Error { ZipExtractor.ZipError.invalidArchive("Invalid or unsupported .tmod metadata") }
    let name: String
    let version: String
    let loaderVersion: String
    var dependencies = [String]()
    var optionalDependencies = [String]()
    var title: String
    var author = ""
    var side = 0

    static func versionParts(_ value: String) -> [UInt32]? {
        let parts = value.split(separator: ".", omittingEmptySubsequences: false)
        let numbers = parts.compactMap { UInt32($0) }
        guard (2...4).contains(parts.count), numbers.count == parts.count else { return nil }
        return numbers + Array(repeating: 0, count: 4 - numbers.count)
    }

    init(_ url: URL) throws {
        let file = try FileHandle(forReadingFrom: url)
        defer { try? file.close() }
        let length = try file.seekToEnd()
        try file.seek(toOffset: 0)
        var r = ModReader(file)
        guard try r.bytes(4) == Data("TMOD".utf8) else { throw Self.invalid }
        loaderVersion = try r.string(limit: 64)
        _ = try r.bytes(276)
        let dataLength = try r.integer()
        guard UInt64(dataLength) == length - r.position else { throw Self.invalid }
        name = try r.string(limit: 512)
        guard name.range(of: #"^[\p{L}\p{Nl}_][\p{L}\p{Nl}\p{M}\p{Nd}\p{Pc}]{0,127}$"#, options: .regularExpression) != nil,
              !name.contains("\n") else { throw Self.invalid }
        title = name
        version = try r.string(limit: 64)
        guard Self.versionParts(version) != nil, Self.versionParts(loaderVersion) != nil else { throw Self.invalid }
        let count = try r.integer()
        guard (1...100000).contains(count) else { throw Self.invalid }
        var info: (size: Int, packed: Int, offset: UInt64)?
        var total: UInt64 = 0
        for _ in 0..<count {
            let path = try r.string(limit: 4096)
            let size = try r.integer()
            let packed = try r.integer()
            if path == "Info" {
                guard info == nil, (1...1048576).contains(size), (1...1048576).contains(packed) else { throw Self.invalid }
                info = (size, packed, total)
            }
            total += UInt64(packed)
            guard total <= length, r.position <= 32 * 1024 * 1024 else { throw Self.invalid }
        }
        guard let entry = info, total == length - r.position else { throw Self.invalid }
        try file.seek(toOffset: r.position + entry.offset)
        guard let packed = try file.read(upToCount: entry.packed), packed.count == entry.packed else { throw Self.invalid }
        var decoded = packed
        if entry.packed != entry.size {
            decoded = Data(count: entry.size + 1)
            let written = decoded.withUnsafeMutableBytes { dst in packed.withUnsafeBytes { src in
                compression_decode_buffer(dst.bindMemory(to: UInt8.self).baseAddress!, dst.count,
                    src.bindMemory(to: UInt8.self).baseAddress!, src.count, nil, COMPRESSION_ZLIB)
            } }
            guard written == entry.size else { throw Self.invalid }
            decoded.removeLast()
        }
        var metadata = ModReader(decoded)
        while true {
            let tag = try metadata.string(limit: 64)
            if tag.isEmpty { break }
            switch tag {
            case "displayName": title = try metadata.string(limit: 4096)
            case "author": author = try metadata.string(limit: 4096)
            case "side": side = Int(try metadata.byte())
            case "dllReferences", "modReferences", "weakReferences", "sortBefore", "sortAfter":
                var count = 0
                while true {
                    let value = try metadata.string(limit: 512)
                    if value.isEmpty { break }
                    count += 1
                    guard count <= 4096 else { throw Self.invalid }
                    if tag == "modReferences" { dependencies.append(value) }
                    if tag == "weakReferences" { optionalDependencies.append(value) }
                }
            case "description", "version", "homepage", "eacPath", "buildVersion", "modSource":
                _ = try metadata.string(limit: 1048576)
            case "noCompile", "!playableOnPreview", "translationMod", "!hideCode", "!hideResources", "includeSource":
                break
            default: throw ZipExtractor.ZipError.invalidArchive("Unsupported .tmod Info field")
            }
        }
    }
}
