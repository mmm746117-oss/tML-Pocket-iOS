import Foundation

final class MobileTerrariaAudio {
    private let cancelled: () -> Bool
    private let progress: (String, Int) -> Void
    private var lastPercent = -1

    private init(cancelled: @escaping () -> Bool, progress: @escaping (String, Int) -> Void) {
        self.cancelled = cancelled
        self.progress = progress
    }

    static func prepare(sources: URL, output: URL, cancelled: @escaping () -> Bool,
                        progress: @escaping (String, Int) -> Void) throws {
        let operation = MobileTerrariaAudio(cancelled: cancelled, progress: progress)
        var message = [CChar](repeating: 0, count: 512)
        let messageSize = message.count
        let rc = withExtendedLifetime(operation) {
            tml_prepare_ios_sounds(sources.path, output.path, { phase, done, total, context in
                guard let phase = phase, let context = context else { return 1 }
                let operation = Unmanaged<MobileTerrariaAudio>.fromOpaque(context).takeUnretainedValue()
                return operation.advance(phase: String(cString: phase), done: Int(done), total: Int(total))
            }, Unmanaged.passUnretained(operation).toOpaque(), &message, messageSize)
        }
        if cancelled() { throw ZipExtractor.ZipError.cancelled }
        guard rc == 0 else {
            throw ZipExtractor.ZipError.invalidArchive("Mobile audio conversion failed: " + String(cString: message))
        }
    }

    private func advance(phase: String, done: Int, total: Int) -> Int32 {
        if cancelled() { return 1 }
        let unpacking = phase == "extract"
        let percent = (unpacking ? 20 : 55) + (unpacking ? 35 : 44) * done / max(1, total)
        if percent != lastPercent {
            lastPercent = percent
            progress(unpacking ? "Unpacking Unity archive" : "Converting mobile sound effects", percent)
        }
        return 0
    }
}
