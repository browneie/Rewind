import Foundation

/// What happened, for when something goes wrong: ~/Library/Logs/Rewind/rewind.log, which Console shows too.
/// It never leaves the Mac by itself. The uninstaller deletes the folder.
enum Log {
    static let url = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Logs/Rewind/rewind.log")
    private static let lock = NSLock()

    static func info(_ message: String) { write("info", message) }
    static func error(_ context: String, _ error: Error) {
        let e = error as NSError
        write("error", "\(context): \(e.localizedDescription) (\(e.domain) \(e.code))")
    }

    /// At 1 MB the file becomes rewind.log.old and a new one starts.
    static func write(_ level: String, _ message: String, to url: URL = url, limit: Int = 1_000_000) {
        lock.lock()
        defer { lock.unlock() }
        // Failures are ignored: logging must never break capture.
        let fm = FileManager.default
        try? fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        if let size = (try? fm.attributesOfItem(atPath: url.path))?[.size] as? Int, size > limit {
            let old = url.appendingPathExtension("old")
            try? fm.removeItem(at: old)
            try? fm.moveItem(at: url, to: old)
        }
        let time = Date().formatted(Date.VerbatimFormatStyle(
            format: "\(year: .defaultDigits)-\(month: .twoDigits)-\(day: .twoDigits) \(hour: .twoDigits(clock: .twentyFourHour, hourCycle: .zeroBased)):\(minute: .twoDigits):\(second: .twoDigits)",
            timeZone: .current, calendar: Calendar(identifier: .gregorian)))
        let line = Data("\(time) [\(level)] \(message)\n".utf8)
        if let file = try? FileHandle(forWritingTo: url) {
            defer { try? file.close() }
            _ = try? file.seekToEnd()
            try? file.write(contentsOf: line)
        } else { try? line.write(to: url) }
    }
}
