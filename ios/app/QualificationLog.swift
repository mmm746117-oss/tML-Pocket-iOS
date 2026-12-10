import Foundation

enum QualificationLog {
    static func read(_ log: String, since started: Date) -> (runtime: String?, probes: [[String: String]]) {
        // A partial append must not report a completed probe.
        guard let end = log.lastIndex(of: "\n") else { return (nil, []) }
        var runtime: String?
        var probes = [[String: String]]()
        let earliest = Int64(started.timeIntervalSince1970)
        for line in log[..<end].split(separator: "\n") {
            let columns = line.split(separator: " ", maxSplits: 2)
            guard columns.count == 3, let timestamp = Int64(columns[0]), timestamp >= earliest else { continue }
            let fields = columns[2].split(separator: "|", maxSplits: 2)
            if fields.count == 2, fields[0] == "qualification-runtime" {
                runtime = String(fields[1])
            } else if fields.count == 3, fields[0] == "probe",
                      ["PASS", "FAIL", "SKIPPED", "UNSUPPORTED"].contains(String(fields[1])) {
                probes.append(["name": String(fields[2]), "status": String(fields[1]), "source": "runtime"])
            }
        }
        return (runtime, probes)
    }
}
