import Foundation

final class MobileTerrariaPreparation {
    enum Stage {
        case sounds
        case music
        case artwork(layout: URL)

        var unpackProgress: (start: Int, span: Int) {
            switch self {
            case .sounds: return (20, 35)
            case .music, .artwork: return (0, 30)
            }
        }
    }

    private let cancelled: () -> Bool
    private let progress: (String, Int) -> Void
    private let stage: Stage
    private var lastPercent = -1

    private init(stage: Stage, cancelled: @escaping () -> Bool, progress: @escaping (String, Int) -> Void) {
        self.stage = stage
        self.cancelled = cancelled
        self.progress = progress
    }

    static func prepare(sources: URL, output: URL, stage: Stage, cancelled: @escaping () -> Bool,
                        progress: @escaping (String, Int) -> Void) throws {
        let operation = MobileTerrariaPreparation(stage: stage, cancelled: cancelled, progress: progress)
        var message = [CChar](repeating: 0, count: 512)
        let messageSize = message.count
        let callback: @convention(c) (UnsafePointer<CChar>?, Int32, Int32, UnsafeMutableRawPointer?) -> Int32 = {
            phase, done, total, context in
            guard let phase = phase, let context = context else { return 1 }
            let operation = Unmanaged<MobileTerrariaPreparation>.fromOpaque(context).takeUnretainedValue()
            return operation.advance(phase: String(cString: phase), done: Int(done), total: Int(total))
        }
        let context = Unmanaged.passUnretained(operation).toOpaque()
        let rc = withExtendedLifetime(operation) {
            switch stage {
            case .artwork(let layout):
                return tml_prepare_ios_art(sources.path, layout.path, output.path, callback, context, &message, messageSize)
            case .music:
                return tml_prepare_ios_music(sources.path, output.path, callback, context, &message, messageSize)
            case .sounds:
                return tml_prepare_ios_sounds(sources.path, output.path, callback, context, &message, messageSize)
            }
        }
        if cancelled() { throw ZipExtractor.ZipError.cancelled }
        guard rc == 0 else {
            throw ZipExtractor.ZipError.invalidArchive("Mobile conversion failed: " + String(cString: message))
        }
    }

    private func advance(phase: String, done: Int, total: Int) -> Int32 {
        if cancelled() { return 1 }
        let title: String
        let start: Int
        let span: Int
        switch phase {
        case "extract":
            (title, start, span) = ("Unpacking Unity archive", stage.unpackProgress.start, stage.unpackProgress.span)
        case "images":
            (title, start, span) = ("Preparing mobile artwork", 30, 65)
        case "fonts":
            (title, start, span) = ("Preparing mobile fonts", 95, 4)
        case "music":
            (title, start, span) = ("Preparing mobile music", 30, 69)
        default:
            (title, start, span) = ("Converting mobile sound effects", 55, 44)
        }
        let percent = start + span * done / max(1, total)
        if percent != lastPercent {
            lastPercent = percent
            progress(title, percent)
        }
        return 0
    }
}
