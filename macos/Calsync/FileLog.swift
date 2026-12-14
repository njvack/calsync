import AppKit
import Foundation
import os

/// Writes calsync.py-style lines (`2026-12-02T23:19:41 create in ...`) to
/// ~/Library/Logs/calsync.log inside the app's container, and to the
/// unified log.
nonisolated final class FileLog: Sendable {
    let url: URL
    private let logger = Logger(subsystem: Bundle.main.bundleIdentifier ?? "calsync", category: "sync")
    private let lock = OSAllocatedUnfairLock()

    init() {
        let logs = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Logs", isDirectory: true)
        try? FileManager.default.createDirectory(at: logs, withIntermediateDirectories: true)
        url = logs.appendingPathComponent("calsync.log")
    }

    func write(_ message: String) {
        logger.log("\(message, privacy: .public)")
        let line = "\(Self.timestamp()) \(message)\n"
        lock.withLock {
            if let handle = try? FileHandle(forWritingTo: url) {
                defer { try? handle.close() }
                _ = try? handle.seekToEnd()
                try? handle.write(contentsOf: Data(line.utf8))
            } else {
                try? Data(line.utf8).write(to: url)
            }
        }
    }

    /// Local time without a zone, like Python's `datetime.now().isoformat(timespec='seconds')`.
    private static func timestamp() -> String {
        let c = Calendar.current.dateComponents([.year, .month, .day, .hour, .minute, .second], from: Date())
        return String(format: "%04d-%02d-%02dT%02d:%02d:%02d", c.year!, c.month!, c.day!, c.hour!, c.minute!, c.second!)
    }
}
