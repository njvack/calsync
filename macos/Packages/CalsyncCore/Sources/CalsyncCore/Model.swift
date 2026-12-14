import Foundation

/// Which calendar an event lives on. The raw values appear in sync markers
/// (`google:<id>`), so they must match what calsync.py wrote.
public enum Side: String, Sendable, Hashable, CaseIterable {
    case google
    case outlook

    public var other: Side { self == .google ? .outlook : .google }
}

/// A calendar date with no time or zone, used for all-day events.
public struct LocalDate: Sendable, Hashable, Comparable, CustomStringConvertible {
    public let year: Int
    public let month: Int
    public let day: Int

    public init(year: Int, month: Int, day: Int) {
        self.year = year
        self.month = month
        self.day = day
    }

    /// Parses `YYYY-MM-DD`.
    public init?(iso: String) {
        let parts = iso.split(separator: "-", omittingEmptySubsequences: false)
        guard parts.count == 3, parts[0].count == 4, parts[1].count == 2, parts[2].count == 2,
              let y = Int(parts[0]), let m = Int(parts[1]), let d = Int(parts[2]),
              (1...12).contains(m), (1...31).contains(d)
        else { return nil }
        self.init(year: y, month: m, day: d)
    }

    /// The date of `instant` as seen in `timeZone`.
    public init(_ instant: Date, in timeZone: TimeZone) {
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = timeZone
        let c = cal.dateComponents([.year, .month, .day], from: instant)
        self.init(year: c.year!, month: c.month!, day: c.day!)
    }

    public var iso: String {
        String(format: "%04d-%02d-%02d", year, month, day)
    }

    public var description: String { iso }

    public static func < (a: LocalDate, b: LocalDate) -> Bool {
        (a.year, a.month, a.day) < (b.year, b.month, b.day)
    }
}

/// When an event happens. End is exclusive. This is the "slot" that the
/// matching rules compare, so timed and all-day events never match.
public enum EventTime: Sendable, Hashable {
    case timed(start: Date, end: Date)
    case allDay(start: LocalDate, end: LocalDate)

    public var isAllDay: Bool {
        if case .allDay = self { return true }
        return false
    }
}

/// A calendar event from either side, normalized.
public struct Event: Sendable, Hashable {
    public var side: Side
    public var id: String
    public var title: String
    public var time: EventTime
    public var updated: Date
    /// The source key if this is one of our copies (`google:<id>`), else nil.
    public var mark: String?
    /// False for declined, cancelled, free, and working-location events.
    public var copyable: Bool
    public var isPrivate: Bool
    public var isTentative: Bool

    public init(side: Side, id: String, title: String, time: EventTime, updated: Date,
                mark: String? = nil, copyable: Bool = true, isPrivate: Bool = false,
                isTentative: Bool = false) {
        self.side = side
        self.id = id
        self.title = title
        self.time = time
        self.updated = updated
        self.mark = mark
        self.copyable = copyable
        self.isPrivate = isPrivate
        self.isTentative = isTentative
    }

    /// The value stored in the marker of a copy of this event.
    public var key: String { "\(side.rawValue):\(id)" }

    public var slot: EventTime { time }
}

/// Settings that control a sync pass. Defaults match calsync.py's DEFAULTS.
public struct SyncSettings: Sendable, Hashable {
    public var daysBack: Int = 1
    public var daysAhead: Int = 60
    public var settleSeconds: Int = 60
    public var minPrefix: Int = 4
    public var privateTitle: String = "Busy"
    public var googleCalendarID: String = "primary"

    public init() {}
}
