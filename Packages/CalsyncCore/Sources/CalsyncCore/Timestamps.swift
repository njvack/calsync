import Foundation

private let utc = TimeZone(identifier: "UTC")!

private var utcCalendar: Calendar {
    var cal = Calendar(identifier: .gregorian)
    cal.timeZone = utc
    return cal
}

/// Parses ISO 8601 timestamps from either API, like calsync.py's parse_ts.
///
/// Accepts any number of fractional digits (Graph sends 7; they are truncated
/// to microseconds), `Z`, `±HH:MM`, `±HHMM`, or no zone at all (treated as UTC).
public func parseTimestamp(_ s: String) -> Date? {
    let chars = Array(s.utf8)
    var i = 0

    func digits(_ n: Int) -> Int? {
        guard i + n <= chars.count else { return nil }
        var v = 0
        for k in 0..<n {
            let c = chars[i + k]
            guard c >= 48, c <= 57 else { return nil }
            v = v * 10 + Int(c - 48)
        }
        i += n
        return v
    }
    func expect(_ c: Character) -> Bool {
        guard i < chars.count, chars[i] == c.asciiValue! else { return false }
        i += 1
        return true
    }

    guard let year = digits(4), expect("-"), let month = digits(2), expect("-"), let day = digits(2),
          expect("T") || expect(" "),
          let hour = digits(2), expect(":"), let minute = digits(2), expect(":"), let second = digits(2)
    else { return nil }

    var micros = 0
    if i < chars.count, chars[i] == UInt8(ascii: ".") {
        i += 1
        var count = 0
        while i < chars.count, chars[i] >= 48, chars[i] <= 57 {
            if count < 6 { micros = micros * 10 + Int(chars[i] - 48) }
            count += 1
            i += 1
        }
        guard count > 0 else { return nil }
        for _ in count..<max(count, 6) { micros *= 10 }
    }

    var offset = 0
    if i < chars.count {
        if chars[i] == UInt8(ascii: "Z") || chars[i] == UInt8(ascii: "z") {
            i += 1
        } else if chars[i] == UInt8(ascii: "+") || chars[i] == UInt8(ascii: "-") {
            let sign = chars[i] == UInt8(ascii: "+") ? 1 : -1
            i += 1
            guard let oh = digits(2) else { return nil }
            _ = expect(":")
            guard let om = digits(2) else { return nil }
            offset = sign * (oh * 3600 + om * 60)
        } else {
            return nil
        }
    }
    guard i == chars.count else { return nil }

    var comps = DateComponents()
    comps.year = year
    comps.month = month
    comps.day = day
    comps.hour = hour
    comps.minute = minute
    comps.second = second
    guard let base = utcCalendar.date(from: comps) else { return nil }
    return base.addingTimeInterval(Double(micros) / 1_000_000 - Double(offset))
}

/// `2026-11-10T09:00:00Z`. Used in query strings and Google bodies.
func isoUTC(_ d: Date) -> String {
    formatUTC(d, "%04d-%02d-%02dT%02d:%02d:%02dZ")
}

/// `2026-11-10T09:00:00`, for Graph bodies with `timeZone: UTC`.
func isoUTCNoZone(_ d: Date) -> String {
    formatUTC(d, "%04d-%02d-%02dT%02d:%02d:%02d")
}

private func formatUTC(_ d: Date, _ fmt: String) -> String {
    let c = utcCalendar.dateComponents([.year, .month, .day, .hour, .minute, .second], from: d)
    return String(format: fmt, c.year!, c.month!, c.day!, c.hour!, c.minute!, c.second!)
}

/// `2026-11-10 09:00Z`, the format calsync.py uses in log lines.
func logTimeUTC(_ d: Date) -> String {
    let c = utcCalendar.dateComponents([.year, .month, .day, .hour, .minute], from: d)
    return String(format: "%04d-%02d-%02d %02d:%02dZ", c.year!, c.month!, c.day!, c.hour!, c.minute!)
}

/// The sync window: midnight UTC of `now - daysBack` through `now + daysAhead`.
public func syncWindow(_ settings: SyncSettings, now: Date) -> (start: Date, end: Date) {
    let back = now.addingTimeInterval(-Double(settings.daysBack) * 86_400)
    let start = utcCalendar.startOfDay(for: back)
    let end = now.addingTimeInterval(Double(settings.daysAhead) * 86_400)
    return (start, end)
}
