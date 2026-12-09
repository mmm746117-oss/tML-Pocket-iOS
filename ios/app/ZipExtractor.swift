import Compression
import Darwin
import Foundation
import zlib

/// High-speed streaming ZIP & GOG `.sh` (SFX/makeself) extractor using POSIX pread/write
/// and Apple's streaming Compression framework (~512 KB RAM total across parallel workers).
enum ZipExtractor {
    enum ExtractMode {
        case raw
        case terrariaContent
        case terrariaMobileIpa
        case tmodloader
    }

    enum ZipError: LocalizedError {
        case invalidArchive(String)
        case unsupportedCompression(UInt16, String)
        case decompressionFailed(String)
        case ioError(String)
        case cancelled

        var errorDescription: String? {
            switch self {
            case .invalidArchive(let detail): return "Invalid archive: \(detail)"
            case .unsupportedCompression(let method, let entry): return "Unsupported ZIP compression (\(method)) for \(entry)"
            case .decompressionFailed(let entry): return "Failed to decompress entry: \(entry)"
            case .ioError(let detail): return "File I/O error: \(detail)"
            case .cancelled: return "Import cancelled"
            }
        }
    }

    private struct PlannedEntry {
        let relativePath: String
        let checksum: UInt32
        let method: UInt16
        let compSize: UInt64
        let uncompSize: UInt64
        let localHeaderOffset: Int64
        let isDirectory: Bool
    }

    private struct RawCdEntry {
        let cleanName: String
        let checksum: UInt32
        let method: UInt16
        let compSize: UInt64
        let uncompSize: UInt64
        let localHeaderOffset: Int64
        let isDirectory: Bool
        let encrypted: Bool
    }

    static func extract(
        zipURL: URL,
        to destinationDir: URL,
        mode: ExtractMode = .raw,
        cancelled: (() -> Bool)? = nil,
        progress: ((Int, Int) -> Void)? = nil
    ) throws {
        let fd = Darwin.open(zipURL.path, O_RDONLY)
        if fd < 0 {
            throw ZipError.ioError("Cannot open archive (\(errno)): \(zipURL.lastPathComponent)")
        }
        defer { Darwin.close(fd) }

        var st = stat()
        if fstat(fd, &st) != 0 {
            throw ZipError.ioError("Cannot stat archive (\(errno))")
        }
        let fileSize = Int64(st.st_size)
        guard fileSize >= 22 else {
            throw ZipError.invalidArchive("File is too small to be a ZIP or GOG .sh archive")
        }

        // 1. Read tail up to 65,557 bytes to locate EOCD (without mapping/allocating the whole file).
        let tailLen = Int(min(fileSize, 65557))
        let tailOffset = fileSize - Int64(tailLen)
        let tailData = try readData(fd: fd, offset: tailOffset, length: tailLen)

        guard let eocdLocalOffset = findEndOfCentralDirectory(in: tailData) else {
            throw ZipError.invalidArchive("ZIP central directory not found (not a valid ZIP or GOG Linux .sh installer)")
        }
        let eocdFileOffset = tailOffset + Int64(eocdLocalOffset)

        var totalEntries = UInt64(readUInt16(tailData, eocdLocalOffset + 10))
        var cdSize = UInt64(readUInt32(tailData, eocdLocalOffset + 12))
        var cdOffset = UInt64(readUInt32(tailData, eocdLocalOffset + 16))
        var actualCdOffset: Int64

        // Support ZIP64 if sentinel values are present and a ZIP64 EOCD Locator precedes EOCD.
        var zip64Used = false
        if (totalEntries == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF),
           eocdFileOffset >= 20 {
            let locData = try readData(fd: fd, offset: eocdFileOffset - 20, length: 20)
            if readUInt32(locData, 0) == 0x07064b50 {
                guard let zip64EocdRel = Int64(exactly: readUInt64(locData, 8)) else { throw ZipError.invalidArchive("Invalid ZIP64 record offset") }
                // Try direct offset first, then probe relative to locator if SFX shifted.
                var zip64EocdFileOffset = zip64EocdRel
                if zip64EocdFileOffset < 0 || zip64EocdFileOffset > fileSize - 56 ||
                    (try? readUInt32(readData(fd: fd, offset: zip64EocdFileOffset, length: 4), 0)) != 0x06064b50 {
                    // Fallback: ZIP64 EOCD is usually 56 bytes right before the locator.
                    let candidate = eocdFileOffset - 20 - 56
                    if candidate >= 0,
                       (try? readUInt32(readData(fd: fd, offset: candidate, length: 4), 0)) == 0x06064b50 {
                        zip64EocdFileOffset = candidate
                    }
                }
                if zip64EocdFileOffset >= 0 && zip64EocdFileOffset <= fileSize - 56 {
                    let z64 = try readData(fd: fd, offset: zip64EocdFileOffset, length: 56)
                    if readUInt32(z64, 0) == 0x06064b50 {
                        totalEntries = readUInt64(z64, 32)
                        cdSize = readUInt64(z64, 40)
                        cdOffset = readUInt64(z64, 48)
                        guard cdSize <= UInt64(fileSize), cdOffset <= UInt64(fileSize) else { throw ZipError.invalidArchive("Invalid ZIP64 directory size or offset") }
                        actualCdOffset = zip64EocdFileOffset - Int64(cdSize)
                        zip64Used = true
                    } else {
                        actualCdOffset = eocdFileOffset - Int64(cdSize)
                    }
                } else {
                    actualCdOffset = eocdFileOffset - Int64(cdSize)
                }
            } else {
                actualCdOffset = eocdFileOffset - Int64(cdSize)
            }
        } else {
            actualCdOffset = eocdFileOffset - Int64(cdSize)
        }

        // Compute SFX base offset (handles GOG makeself/MojoSetup .sh installers cleanly).
        var baseOffset: Int64 = 0
        if actualCdOffset >= 0 && actualCdOffset <= fileSize - 4,
           let sigData = try? readData(fd: fd, offset: actualCdOffset, length: 4),
           readUInt32(sigData, 0) == 0x02014b50 {
            baseOffset = actualCdOffset - Int64(cdOffset)
        } else if Int64(cdOffset) >= 0 && Int64(cdOffset) <= fileSize - 4,
                  let sigData = try? readData(fd: fd, offset: Int64(cdOffset), length: 4),
                  readUInt32(sigData, 0) == 0x02014b50 {
            actualCdOffset = Int64(cdOffset)
            baseOffset = 0
        } else {
            throw ZipError.invalidArchive("Central directory signature mismatch (zip64=\(zip64Used))")
        }

        guard baseOffset >= 0, cdSize > 0, cdSize <= 32 * 1024 * 1024, totalEntries <= 100_000,
              actualCdOffset <= fileSize - Int64(cdSize) else {
            throw ZipError.invalidArchive("Invalid central directory bounds")
        }

        // 2. Read entire central directory in one I/O and parse entries.
        let cdData = try readData(fd: fd, offset: actualCdOffset, length: Int(cdSize))
        var rawEntries: [RawCdEntry] = []
        rawEntries.reserveCapacity(Int(min(totalEntries, 65536)))

        var cursor = 0
        var entryCount = 0
        while cursor < cdData.count {
            entryCount += 1
            guard entryCount <= totalEntries else { throw ZipError.invalidArchive("Directory entry count mismatch") }
            guard cursor + 46 <= cdData.count, readUInt32(cdData, cursor) == 0x02014b50 else {
                throw ZipError.invalidArchive("Corrupt central directory entry at \(cursor)")
            }

            let encrypted = readUInt16(cdData, cursor + 8) & 1 != 0
            let checksum = readUInt32(cdData, cursor + 16)
            let method = readUInt16(cdData, cursor + 10)
            var compSize = UInt64(readUInt32(cdData, cursor + 20))
            var uncompSize = UInt64(readUInt32(cdData, cursor + 24))
            let nameLen = Int(readUInt16(cdData, cursor + 28))
            let extraLen = Int(readUInt16(cdData, cursor + 30))
            let commentLen = Int(readUInt16(cdData, cursor + 32))
            let externalAttr = readUInt32(cdData, cursor + 38)
            var localHeaderOffset = Int64(readUInt32(cdData, cursor + 42))

            let nameStart = cursor + 46
            let extraStart = nameStart + nameLen
            let nextCursor = extraStart + extraLen + commentLen
            guard nextCursor <= cdData.count else {
                throw ZipError.invalidArchive("Truncated central directory entry")
            }

            // Parse ZIP64 extra field (0x0001) if any 32-bit fields are 0xFFFFFFFF.
            if compSize == 0xFFFFFFFF || uncompSize == 0xFFFFFFFF || localHeaderOffset == 0xFFFFFFFF {
                parseZip64Extra(
                    in: cdData,
                    start: extraStart,
                    length: extraLen,
                    uncompSize: &uncompSize,
                    compSize: &compSize,
                    localHeaderOffset: &localHeaderOffset
                )
            }

            let rawName = String(data: cdData[nameStart..<extraStart], encoding: .utf8)
                ?? String(data: cdData[nameStart..<extraStart], encoding: .isoLatin1)
                ?? ""
            cursor = nextCursor

            // Reject symlinks and unsafe paths.
            let unixMode = (externalAttr >> 16) & 0xF000
            guard unixMode != 0xA000 else { throw ZipError.invalidArchive("Symbolic link entry") }

            let clean = rawName.replacingOccurrences(of: "\\", with: "/")
            guard !clean.isEmpty, !clean.hasPrefix("/"), !clean.utf8.contains(0) else { throw ZipError.invalidArchive("Unsafe entry name") }
            let parts = clean.split(separator: "/", omittingEmptySubsequences: false)
            guard !parts.contains(".."), !parts.contains("."), !parts.dropLast().contains("") else { throw ZipError.invalidArchive("Unsafe entry path") }

            let isDir = clean.hasSuffix("/")
            let normalized = isDir ? String(clean.dropLast()) : clean
            if normalized.isEmpty { continue }

            rawEntries.append(RawCdEntry(
                cleanName: normalized,
                checksum: checksum,
                method: method,
                compSize: compSize,
                uncompSize: uncompSize,
                localHeaderOffset: localHeaderOffset,
                isDirectory: isDir,
                encrypted: encrypted
            ))
        }

        guard entryCount == totalEntries else { throw ZipError.invalidArchive("Directory entry count mismatch") }
        // 3. Filter and remap paths according to ExtractMode before writing anything to disk.
        let planned = try planEntries(rawEntries, mode: mode)
        if planned.isEmpty {
            throw ZipError.invalidArchive("No matching files found in archive")
        }

        var estimatedBytes: UInt64 = 0
        var fileNames = Set<String>()
        for entry in planned where !entry.isDirectory {
            guard fileNames.insert(entry.relativePath.precomposedStringWithCanonicalMapping.lowercased()).inserted else {
                throw ZipError.invalidArchive("Duplicate output path: \(entry.relativePath)")
            }
            guard entry.localHeaderOffset >= 0, entry.localHeaderOffset <= actualCdOffset - baseOffset - 30,
                  entry.compSize <= UInt64(actualCdOffset - baseOffset - entry.localHeaderOffset - 30),
                  entry.uncompSize <= 2 * 1024 * 1024 * 1024,
                  entry.method != 0 || entry.compSize == entry.uncompSize else {
                throw ZipError.invalidArchive("Invalid size or offset for \(entry.relativePath)")
            }
            estimatedBytes += entry.uncompSize
            guard estimatedBytes <= 8 * 1024 * 1024 * 1024 else { throw ZipError.invalidArchive("Expanded archive exceeds 8 GiB") }
        }
        let parent = destinationDir.deletingLastPathComponent()
        let attrs = try FileManager.default.attributesOfFileSystem(forPath: parent.path)
        if let free = attrs[.systemFreeSize] as? NSNumber, free.uint64Value < estimatedBytes {
            throw ZipError.ioError("Insufficient storage. Import requires at least \(estimatedBytes) free bytes.")
        }
        // 4. Create destination and pre-create every unique parent directory once.
        let fm = FileManager.default
        // A new staging directory prevents following pre-existing links in parent components.
        try fm.createDirectory(at: destinationDir, withIntermediateDirectories: false)

        let rootPath = destinationDir.standardizedFileURL.path
        var createdDirs = Set<String>([rootPath])

        for entry in planned {
            if cancelled?() == true { throw ZipError.cancelled }
            let outURL = destinationDir.appendingPathComponent(entry.relativePath).standardizedFileURL
            let parentPath = entry.isDirectory ? outURL.path : outURL.deletingLastPathComponent().path
            guard parentPath == rootPath || parentPath.hasPrefix(rootPath + "/") else { continue }
            if createdDirs.insert(parentPath).inserted {
                try fm.createDirectory(atPath: parentPath, withIntermediateDirectories: true)
            }
        }

        let files = planned.filter { !$0.isDirectory }
        let totalFiles = files.count
        if totalFiles == 0 {
            progress?(1, 1)
            return
        }

        // Validate compression methods upfront.
        for file in files {
            if file.method != 0 && file.method != 8 {
                throw ZipError.unsupportedCompression(file.method, file.relativePath)
            }
        }

        // 5. Extract all files in parallel with bounded worker buffers (~512 KB total RAM).
        let workerCount = min(max(2, ProcessInfo.processInfo.activeProcessorCount), 4)
        let lock = NSLock()
        var nextIndex = 0
        var completed = 0
        var lastReportedPct = -1
        var lastReportTime = CFAbsoluteTimeGetCurrent()
        var firstError: Error?

        progress?(0, totalFiles)

        DispatchQueue.concurrentPerform(iterations: workerCount) { _ in
            let chunkSize = 64 * 1024
            let srcBuf = UnsafeMutablePointer<UInt8>.allocate(capacity: chunkSize)
            let dstBuf = UnsafeMutablePointer<UInt8>.allocate(capacity: chunkSize)
            let headerBuf = UnsafeMutablePointer<UInt8>.allocate(capacity: 30)
            defer {
                srcBuf.deallocate()
                dstBuf.deallocate()
                headerBuf.deallocate()
            }

            while true {
                if cancelled?() == true {
                    lock.lock()
                    if firstError == nil { firstError = ZipError.cancelled }
                    lock.unlock()
                    return
                }

                let idx: Int
                lock.lock()
                if firstError != nil || nextIndex >= totalFiles {
                    lock.unlock()
                    return
                }
                idx = nextIndex
                nextIndex += 1
                lock.unlock()

                let entry = files[idx]
                let outPath = rootPath + "/" + entry.relativePath
                do {
                    try extractSingleFile(
                        dataLimit: actualCdOffset,
                        fd: fd,
                        baseOffset: baseOffset,
                        entry: entry,
                        outPath: outPath,
                        srcBuf: srcBuf,
                        dstBuf: dstBuf,
                        headerBuf: headerBuf,
                        chunkSize: chunkSize,
                        cancelled: cancelled
                    )
                } catch {
                    lock.lock()
                    if firstError == nil { firstError = error }
                    lock.unlock()
                    return
                }

                lock.lock()
                completed += 1
                let done = completed
                let pct = (done * 100) / totalFiles
                let now = CFAbsoluteTimeGetCurrent()
                let shouldReport = (done == totalFiles) || (pct != lastReportedPct && now - lastReportTime >= 0.20)
                if shouldReport {
                    lastReportedPct = pct
                    lastReportTime = now
                }
                lock.unlock()

                if shouldReport {
                    progress?(done, totalFiles)
                }
            }
        }

        if let err = firstError {
            throw err
        }
    }

    /// Minimal format preflight, not a completeness or gameplay certification.
    /// Read only the fixed XNB header; never load a resource or executable.
    static func hasDesktopImageContent(at content: URL) -> Bool {
        let images = content.appendingPathComponent("Images", isDirectory: true)
        guard let entries = FileManager.default.enumerator(
            at: images, includingPropertiesForKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey],
            options: [.skipsHiddenFiles]
        ) else { return false }
        for case let file as URL in entries {
            guard file.pathExtension.lowercased() == "xnb",
                  let values = try? file.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey]),
                  values.isRegularFile == true, values.isSymbolicLink != true,
                  let size = values.fileSize, size > 10,
                  let handle = try? FileHandle(forReadingFrom: file) else { continue }
            let header = try? handle.read(upToCount: 10)
            try? handle.close()
            guard let h = header, h.count == 10,
                  h[0] == 88, h[1] == 78, h[2] == 66,
                  h[4] == 4 || h[4] == 5,
                  UInt64(readUInt32(h, 6)) == UInt64(size) else { continue }
            return true
        }
        return false
    }

    private static func planEntries(_ raw: [RawCdEntry], mode: ExtractMode) throws -> [PlannedEntry] {
        switch mode {
        case .raw:
            return raw.map {
                PlannedEntry(
                    relativePath: $0.cleanName,
                    checksum: $0.checksum,
                    method: $0.method,
                    compSize: $0.compSize,
                    uncompSize: $0.uncompSize,
                    localHeaderOffset: $0.localHeaderOffset,
                    isDirectory: $0.isDirectory
                )
            }

        case .terrariaMobileIpa:
            let infoFiles = raw.filter {
                let parts = $0.cleanName.split(separator: "/")
                return !$0.isDirectory && parts.count == 3 && parts[0] == "Payload" &&
                    parts[1].hasSuffix(".app") && parts[2] == "Info.plist"
            }
            guard infoFiles.count == 1, let info = infoFiles.first else {
                throw ZipError.invalidArchive("Choose a Terraria IPA with a single Payload app bundle")
            }
            let bundle = String(info.cleanName.dropLast("Info.plist".count))
            let required = [("Info.plist", "Info.plist"), ("Data/data.unity3d", "data.unity3d"),
                            ("Data/resources.resource", "resources.resource")]
            return try required.map { relative, filename in
                let matches = raw.filter { !$0.isDirectory && $0.cleanName == bundle + relative }
                let maxBytes: UInt64 = relative == "Info.plist" ? 1024 * 1024 : 256 * 1024 * 1024
                guard matches.count == 1, let entry = matches.first, entry.uncompSize > 0,
                      entry.uncompSize <= maxBytes else {
                    throw ZipError.invalidArchive("Missing, duplicated or oversized mobile file: \(relative)")
                }
                guard !entry.encrypted else {
                    throw ZipError.invalidArchive("The mobile resources are encrypted. Choose an archive with readable resource files.")
                }
                return PlannedEntry(relativePath: filename,
                    checksum: entry.checksum, method: entry.method, compSize: entry.compSize,
                    uncompSize: entry.uncompSize, localHeaderOffset: entry.localHeaderOffset, isDirectory: false)
            }

        case .terrariaContent:
            // Prefer .../Content/Images/... at any depth, mapping <prefix>/Content/... -> Content/...
            var bestContentPrefix: String? = nil
            var bestContentDepth = Int.max
            var bestImagesPrefix: String? = nil
            var bestImagesDepth = Int.max

            for entry in raw where !entry.isDirectory {
                let parts = entry.cleanName.split(separator: "/").map(String.init)
                let lower = parts.map { $0.lowercased() }
                if let cIdx = lower.firstIndex(of: "content"),
                   cIdx + 1 < lower.count,
                   lower[cIdx + 1] == "images" {
                    if cIdx < bestContentDepth {
                        bestContentDepth = cIdx
                        bestContentPrefix = parts[0...cIdx].joined(separator: "/") + "/"
                    }
                } else if let iIdx = lower.firstIndex(of: "images") {
                    if iIdx < bestImagesDepth {
                        bestImagesDepth = iIdx
                        bestImagesPrefix = iIdx == 0 ? "" : parts[0..<iIdx].joined(separator: "/") + "/"
                    }
                }
            }

            func isContentResource(_ path: String) -> Bool {
                let ext = (path as NSString).pathExtension.lowercased()
                return ["xnb", "xgs", "xwb", "xsb"].contains(ext)
            }
            if let prefix = bestContentPrefix {
                return raw.compactMap { entry -> PlannedEntry? in
                    if entry.isDirectory { return nil }
                    let installationPrefix = prefix.split(separator: "/").dropLast().joined(separator: "/")
                    let executable = installationPrefix.isEmpty ? "Terraria.exe" : installationPrefix + "/Terraria.exe"
                    if entry.cleanName.lowercased() == executable.lowercased() {
                        return PlannedEntry(relativePath: "Terraria.exe", checksum: entry.checksum,
                            method: entry.method, compSize: entry.compSize, uncompSize: entry.uncompSize,
                            localHeaderOffset: entry.localHeaderOffset, isDirectory: false)
                    }
                    if entry.cleanName.hasPrefix(prefix) {
                        let tail = String(entry.cleanName.dropFirst(prefix.count))
                        guard isContentResource(tail) else { return nil }
                        return PlannedEntry(
                            relativePath: "Content/" + tail,
                            checksum: entry.checksum,
                            method: entry.method,
                            compSize: entry.compSize,
                            uncompSize: entry.uncompSize,
                            localHeaderOffset: entry.localHeaderOffset,
                            isDirectory: false
                        )
                    }
                    return nil
                }
            }

            if let prefix = bestImagesPrefix {
                return raw.compactMap { entry -> PlannedEntry? in
                    if entry.isDirectory { return nil }
                    let tail: String
                    if prefix.isEmpty {
                        tail = entry.cleanName
                    } else if entry.cleanName.hasPrefix(prefix) {
                        tail = String(entry.cleanName.dropFirst(prefix.count))
                    } else {
                        return nil
                    }
                    guard isContentResource(tail) else { return nil }
                    return PlannedEntry(
                        relativePath: "Content/" + tail,
                        checksum: entry.checksum,
                        method: entry.method,
                        compSize: entry.compSize,
                        uncompSize: entry.uncompSize,
                        localHeaderOffset: entry.localHeaderOffset,
                        isDirectory: false
                    )
                }
            }

            throw ZipError.invalidArchive("Archive does not contain Terraria Content/Images resources")

        case .tmodloader:
            var bestPrefix: String? = nil
            var bestDepth = Int.max
            for entry in raw where !entry.isDirectory {
                let parts = entry.cleanName.split(separator: "/").map(String.init)
                if parts.last?.lowercased() == "tmodloader.dll" {
                    let depth = parts.count - 1
                    if depth < bestDepth {
                        bestDepth = depth
                        bestPrefix = depth == 0 ? "" : parts[0..<depth].joined(separator: "/") + "/"
                    }
                }
            }
            guard let prefix = bestPrefix else {
                throw ZipError.invalidArchive("Archive does not contain tModLoader.dll")
            }
            return raw.compactMap { entry -> PlannedEntry? in
                if entry.isDirectory { return nil }
                let rel: String
                if prefix.isEmpty {
                    rel = entry.cleanName
                } else if entry.cleanName.hasPrefix(prefix) {
                    rel = String(entry.cleanName.dropFirst(prefix.count))
                } else {
                    return nil
                }
                guard !rel.isEmpty else { return nil }
                return PlannedEntry(
                    relativePath: rel,
                    checksum: entry.checksum,
                    method: entry.method,
                    compSize: entry.compSize,
                    uncompSize: entry.uncompSize,
                    localHeaderOffset: entry.localHeaderOffset,
                    isDirectory: false
                )
            }
        }
    }

    private static func extractSingleFile(
        dataLimit: Int64,
        fd: Int32,
        baseOffset: Int64,
        entry: PlannedEntry,
        outPath: String,
        srcBuf: UnsafeMutablePointer<UInt8>,
        dstBuf: UnsafeMutablePointer<UInt8>,
        headerBuf: UnsafeMutablePointer<UInt8>,
        chunkSize: Int,
        cancelled: (() -> Bool)?
    ) throws {
        let localOffset = baseOffset + entry.localHeaderOffset
        try preadExact(fd: fd, offset: localOffset, buffer: headerBuf, length: 30)

        let sig = UInt32(headerBuf[0])
            | (UInt32(headerBuf[1]) << 8)
            | (UInt32(headerBuf[2]) << 16)
            | (UInt32(headerBuf[3]) << 24)
        guard sig == 0x04034b50 else {
            throw ZipError.invalidArchive("Missing local header for \(entry.relativePath)")
        }

        let localNameLen = Int(UInt16(headerBuf[26]) | (UInt16(headerBuf[27]) << 8))
        let localExtraLen = Int(UInt16(headerBuf[28]) | (UInt16(headerBuf[29]) << 8))
        let dataStart = localOffset + 30 + Int64(localNameLen) + Int64(localExtraLen)

        guard dataStart <= dataLimit, entry.compSize <= UInt64(dataLimit - dataStart) else { throw ZipError.invalidArchive("Truncated entry data") }
        let outFd = Darwin.open(outPath, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, mode_t(0o644))
        if outFd < 0 {
            throw ZipError.ioError("Failed to create \(entry.relativePath) (errno \(errno))")
        }
        defer { Darwin.close(outFd) }

        var checksum: uLong = 0
        if entry.uncompSize == 0 && entry.compSize == 0 {
            guard entry.checksum == 0 else { throw ZipError.invalidArchive("Invalid empty entry checksum") }
            return
        }

        if entry.method == 0 {
            var remaining = entry.compSize
            var offset = dataStart
            while remaining > 0 {
                if cancelled?() == true { throw ZipError.cancelled }
                let toRead = Int(min(UInt64(chunkSize), remaining))
                try preadExact(fd: fd, offset: offset, buffer: srcBuf, length: toRead)
                checksum = crc32(checksum, srcBuf, UInt32(toRead))
                try writeAll(fd: outFd, buffer: srcBuf, length: toRead)
                offset += Int64(toRead)
                remaining -= UInt64(toRead)
            }
            guard UInt32(checksum) == entry.checksum else { throw ZipError.invalidArchive("Stored entry checksum mismatch") }
            return
        }

        // Streaming raw DEFLATE decompression via Apple Compression framework.
        let streamPtr = UnsafeMutablePointer<compression_stream>.allocate(capacity: 1)
        defer { streamPtr.deallocate() }
        guard compression_stream_init(streamPtr, COMPRESSION_STREAM_DECODE, COMPRESSION_ZLIB) != COMPRESSION_STATUS_ERROR else {
            throw ZipError.decompressionFailed(entry.relativePath)
        }
        defer { compression_stream_destroy(streamPtr) }

        streamPtr.pointee.dst_ptr = dstBuf
        streamPtr.pointee.dst_size = chunkSize
        streamPtr.pointee.src_ptr = UnsafePointer(srcBuf)
        streamPtr.pointee.src_size = 0

        var remainingComp = entry.compSize
        var offset = dataStart
        var totalOut: UInt64 = 0

        while true {
            if cancelled?() == true { throw ZipError.cancelled }
            if streamPtr.pointee.src_size == 0 && remainingComp > 0 {
                let toRead = Int(min(UInt64(chunkSize), remainingComp))
                try preadExact(fd: fd, offset: offset, buffer: srcBuf, length: toRead)
                offset += Int64(toRead)
                remainingComp -= UInt64(toRead)
                streamPtr.pointee.src_ptr = UnsafePointer(srcBuf)
                streamPtr.pointee.src_size = toRead
            }

            let flags: Int32 = (remainingComp == 0) ? Int32(COMPRESSION_STREAM_FINALIZE.rawValue) : 0
            let oldInputSize = streamPtr.pointee.src_size
            let status = compression_stream_process(streamPtr, flags)
            let produced = chunkSize - streamPtr.pointee.dst_size
            guard UInt64(produced) <= entry.uncompSize - totalOut else { throw ZipError.decompressionFailed(entry.relativePath) }
            if produced > 0 {
                checksum = crc32(checksum, dstBuf, UInt32(produced))
                try writeAll(fd: outFd, buffer: dstBuf, length: produced)
                totalOut += UInt64(produced)
                streamPtr.pointee.dst_ptr = dstBuf
                streamPtr.pointee.dst_size = chunkSize
            }

            if status == COMPRESSION_STATUS_END {
                break
            }
            if status == COMPRESSION_STATUS_ERROR || (produced == 0 && oldInputSize == streamPtr.pointee.src_size) {
                throw ZipError.decompressionFailed(entry.relativePath)
            }
        }

        if UInt32(checksum) != entry.checksum || remainingComp != 0 || streamPtr.pointee.src_size != 0 {
            throw ZipError.invalidArchive("Compressed entry length or checksum mismatch")
        }
        if totalOut != entry.uncompSize {
            throw ZipError.decompressionFailed("\(entry.relativePath) (decoded \(totalOut) of \(entry.uncompSize))")
        }
    }

    // MARK: - POSIX I/O & Binary Helpers

    private static func readData(fd: Int32, offset: Int64, length: Int) throws -> Data {
        var data = Data(count: length)
        try data.withUnsafeMutableBytes { raw in
            guard let ptr = raw.bindMemory(to: UInt8.self).baseAddress else {
                throw ZipError.ioError("Failed to bind buffer")
            }
            try preadExact(fd: fd, offset: offset, buffer: ptr, length: length)
        }
        return data
    }

    private static func preadExact(fd: Int32, offset: Int64, buffer: UnsafeMutablePointer<UInt8>, length: Int) throws {
        var total = 0
        while total < length {
            let n = Darwin.pread(fd, buffer.advanced(by: total), length - total, off_t(offset + Int64(total)))
            if n < 0 {
                if errno == EINTR { continue }
                throw ZipError.ioError("Read error (\(errno)) at offset \(offset + Int64(total))")
            }
            if n == 0 {
                throw ZipError.invalidArchive("Unexpected end of file at offset \(offset + Int64(total))")
            }
            total += n
        }
    }

    private static func writeAll(fd: Int32, buffer: UnsafePointer<UInt8>, length: Int) throws {
        var total = 0
        while total < length {
            let n = Darwin.write(fd, buffer.advanced(by: total), length - total)
            if n < 0 {
                if errno == EINTR { continue }
                throw ZipError.ioError("Write error (\(errno))")
            }
            total += n
        }
    }

    private static func parseZip64Extra(
        in data: Data,
        start: Int,
        length: Int,
        uncompSize: inout UInt64,
        compSize: inout UInt64,
        localHeaderOffset: inout Int64
    ) {
        var pos = start
        let end = start + length
        while pos + 4 <= end {
            let headerId = readUInt16(data, pos)
            let fieldSize = Int(readUInt16(data, pos + 2))
            let bodyStart = pos + 4
            let bodyEnd = bodyStart + fieldSize
            if bodyEnd > end { break }
            if headerId == 0x0001 {
                var f = bodyStart
                if uncompSize == 0xFFFFFFFF && f + 8 <= bodyEnd {
                    uncompSize = readUInt64(data, f)
                    f += 8
                }
                if compSize == 0xFFFFFFFF && f + 8 <= bodyEnd {
                    compSize = readUInt64(data, f)
                    f += 8
                }
                if localHeaderOffset == 0xFFFFFFFF && f + 8 <= bodyEnd {
                    localHeaderOffset = Int64(exactly: readUInt64(data, f)) ?? -1
                }
                return
            }
            pos = bodyEnd
        }
    }

    private static func findEndOfCentralDirectory(in data: Data) -> Int? {
        guard data.count >= 22 else { return nil }
        var i = data.count - 22
        while i >= 0 {
            if readUInt32(data, i) == 0x06054b50 {
                let commentLen = Int(readUInt16(data, i + 20))
                if i + 22 + commentLen == data.count {
                    return i
                }
            }
            i -= 1
        }
        return nil
    }

    private static func readUInt16(_ data: Data, _ offset: Int) -> UInt16 {
        let base = data.startIndex + offset
        return UInt16(data[base]) | (UInt16(data[base + 1]) << 8)
    }

    private static func readUInt32(_ data: Data, _ offset: Int) -> UInt32 {
        let base = data.startIndex + offset
        return UInt32(data[base])
            | (UInt32(data[base + 1]) << 8)
            | (UInt32(data[base + 2]) << 16)
            | (UInt32(data[base + 3]) << 24)
    }

    private static func readUInt64(_ data: Data, _ offset: Int) -> UInt64 {
        let base = data.startIndex + offset
        var val: UInt64 = 0
        for shift in 0..<8 {
            val |= UInt64(data[base + shift]) << (shift * 8)
        }
        return val
    }
}
