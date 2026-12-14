import Foundation
import Testing
@testable import CalsyncCore

// One-for-one port of tests/test_plan.py, plus extra matching cases.

let utcTZ = TimeZone(identifier: "UTC")!

func utcDate(_ y: Int, _ mo: Int, _ d: Int, _ h: Int = 0, _ mi: Int = 0, _ s: Int = 0) -> Date {
    var cal = Calendar(identifier: .gregorian)
    cal.timeZone = utcTZ
    return cal.date(from: DateComponents(year: y, month: mo, day: d, hour: h, minute: mi, second: s))!
}

private let now = utcDate(2026, 11, 9, 21)
private let old = now.addingTimeInterval(-3600)
private func t(_ h: Int) -> Date { utcDate(2026, 11, 10, h) }
private let settings = SyncSettings()

private func ev(_ side: Side, _ id: String, _ title: String, _ h: Int, mark: String? = nil,
                updated: Date = old, copyable: Bool = true, isPrivate: Bool = false) -> Event {
    Event(side: side, id: id, title: title, time: .timed(start: t(h), end: t(h + 1)), updated: updated,
          mark: mark, copyable: copyable, isPrivate: isPrivate)
}

private func kinds(_ actions: [Action]) -> [String] {
    actions.map {
        switch $0 {
        case .create(let s): return "create \(s.id)"
        case .update(let c, _): return "update \(c.id)"
        case .delete(let c, _): return "delete \(c.id)"
        }
    }
}

private func p(_ side: Side, _ src: [Event], _ dst: [Event]) -> [Action] {
    plan(sourceSide: side, sources: src, destination: dst, settings: settings, now: now)
}

@Suite struct PlannerTests {
    @Test func plainCopy() {
        #expect(kinds(p(.google, [ev(.google, "g1", "Lab mtg", 9)], [])) == ["create g1"])
    }

    @Test func unsettledWaits() {
        #expect(p(.google, [ev(.google, "g1", "Lab mtg", 9, updated: now)], []).isEmpty)
    }

    @Test func nativeWithPrefixTitleSuppressesCopy() {
        #expect(p(.google, [ev(.google, "g1", "Lab meeting", 9)],
                  [ev(.outlook, "o1", "Lab meeting - room 3", 9)]).isEmpty)
    }

    @Test func nativeAppearedDeletesOurCopy() {
        let a = p(.google, [ev(.google, "g1", "Lab meeting", 9)],
                  [ev(.outlook, "o1", "Lab meeting", 9), ev(.outlook, "c1", "Lab meeting", 9, mark: "google:g1")])
        #expect(kinds(a) == ["delete c1"])
    }

    @Test func copiesNeverBecomeSources() {
        #expect(p(.outlook, [ev(.outlook, "c1", "X meeting", 9, mark: "google:g1")],
                  [ev(.google, "g1", "X meeting", 9)]).isEmpty)
    }

    @Test func sourceMovedUpdates() {
        let a = p(.google, [ev(.google, "g1", "Lab meeting", 10)],
                  [ev(.outlook, "c1", "Lab meeting", 9, mark: "google:g1")])
        #expect(kinds(a) == ["update c1"])
    }

    @Test func sourceDeletedDeletesCopyOnly() {
        let a = p(.google, [], [ev(.outlook, "c1", "A", 9, mark: "google:g1"),
                                ev(.outlook, "c2", "B", 9, mark: "outlook:zzz")])
        #expect(kinds(a) == ["delete c1"])
    }

    @Test func declinedDeletesCopy() {
        let a = p(.google, [ev(.google, "g1", "A meeting", 9, copyable: false)],
                  [ev(.outlook, "c1", "A meeting", 9, mark: "google:g1")])
        #expect(kinds(a) == ["delete c1"])
    }

    @Test func shortPrefixDoesNotOverMatch() {
        #expect(kinds(p(.google, [ev(.google, "g1", "1:1", 9)], [ev(.outlook, "o1", "1:1 planning", 9)]))
                == ["create g1"])
    }

    @Test func differentTimeCopies() {
        #expect(kinds(p(.google, [ev(.google, "g1", "Lab", 9)], [ev(.outlook, "o1", "Lab", 10)])) == ["create g1"])
    }

    @Test func privateTitle() {
        #expect(p(.google, [ev(.google, "g1", "Doctor", 9, isPrivate: true)],
                  [ev(.outlook, "c1", "Busy", 9, mark: "google:g1")]).isEmpty)
    }

    @Test func duplicateCopies() {
        let a = p(.google, [ev(.google, "g1", "Lab", 9)],
                  [ev(.outlook, "c1", "Lab", 9, mark: "google:g1"), ev(.outlook, "c2", "Lab", 9, mark: "google:g1")])
        #expect(kinds(a) == ["delete c2"])
    }

    @Test func titleChangeUpdates() {
        let a = p(.google, [ev(.google, "g1", "Lab meeting (moved rooms)", 9)],
                  [ev(.outlook, "c1", "Lab meeting", 9, mark: "google:g1")])
        #expect(kinds(a) == ["update c1"])
    }

    @Test func emptyTitleCopiesAsNoTitle() {
        let src = ev(.google, "g1", "", 9)
        #expect(copyTitle(src, settings) == "(no title)")
        #expect(p(.google, [src], [ev(.outlook, "c1", "(no title)", 9, mark: "google:g1")]).isEmpty)
    }

    @Test func mixedOrderMatchesScript() {
        // Order: per source (duplicates, then native/update/create), then orphans.
        let src = [ev(.google, "g1", "Alpha meeting", 9), ev(.google, "g2", "Beta meeting", 10),
                   ev(.google, "g3", "Gamma meeting", 11)]
        let dst = [ev(.outlook, "c9", "Orphan", 8, mark: "google:gone"),
                   ev(.outlook, "c1", "Alpha meeting", 9, mark: "google:g1"),
                   ev(.outlook, "c1b", "Alpha meeting", 9, mark: "google:g1"),
                   ev(.outlook, "o2", "Beta meeting", 10),
                   ev(.outlook, "c2", "Beta meeting", 10, mark: "google:g2")]
        #expect(kinds(p(.google, src, dst)) == ["delete c1b", "delete c2", "create g3", "delete c9"])
    }

    @Test func allDayAndTimedDontMatch() {
        let d = LocalDate(year: 2026, month: 11, day: 10)
        let allDay = Event(side: .google, id: "g1", title: "Holiday", time: .allDay(start: d, end:
            LocalDate(year: 2026, month: 11, day: 11)), updated: old)
        let timed = Event(side: .outlook, id: "o1", title: "Holiday",
                          time: .timed(start: utcDate(2026, 11, 10), end: utcDate(2026, 11, 11)), updated: old)
        #expect(kinds(p(.google, [allDay], [timed])) == ["create g1"])
    }

    @Test func defaultsMatchScript() {
        // calsync.py: DEFAULTS, and google.calendar_id defaults to "primary".
        let d = SyncSettings()
        #expect(d.daysBack == 1)
        #expect(d.daysAhead == 60)
        #expect(d.settleSeconds == 60)
        #expect(d.minPrefix == 4)
        #expect(d.privateTitle == "Busy")
        #expect(d.googleCalendarID == "primary")
    }

    @Test func window() {
        let n = utcDate(2026, 11, 9, 21, 30)
        let (t0, t1) = syncWindow(settings, now: n)
        #expect(t0 == utcDate(2026, 11, 8))
        #expect(t1 == n.addingTimeInterval(60 * 86_400))
    }
}

@Suite struct MatchingTests {
    @Test func normalizes() {
        #expect(normTitle("  Copy:  Lab   Meeting ") == "lab meeting")
        #expect(normTitle("[COPY] Lab\tmeeting") == "lab meeting")
        #expect(normTitle("Lab\u{00A0}\u{2003}meeting") == "lab meeting")
        #expect(normTitle("Copycat review") == "copycat review")
    }

    @Test func caseFolds() {
        #expect(titlesMatch("Straße", "STRASSE", minPrefix: 4))
    }

    @Test func prefixRules() {
        #expect(titlesMatch("Lab", "Lab", minPrefix: 4))
        #expect(!titlesMatch("Lab", "Lab meeting", minPrefix: 4))
        #expect(titlesMatch("Lab ", "lab meeting", minPrefix: 3))
        #expect(titlesMatch("Copy: Lab meeting", "Lab meeting - room 3", minPrefix: 4))
    }

    @Test func pythonReprQuotes() {
        #expect(pythonRepr("Lab") == "'Lab'")
        #expect(pythonRepr("Nate's") == "\"Nate's\"")
        #expect(pythonRepr("a'b\"c") == "'a\\'b\"c'")
    }

    @Test func describesLikeScript() {
        let e = ev(.google, "g1", "Lab meeting", 9)
        #expect(describe(.create(source: e), destination: .outlook)
                == "create in outlook: google [2026-11-10 09:00Z] 'Lab meeting'")
    }
}

@Suite struct TimestampTests {
    @Test func graphSevenDigits() {
        #expect(parseTimestamp("2026-11-10T15:00:00.0000000") == t(15))
        let d = parseTimestamp("2026-11-09T20:59:44.1234567Z")!
        let micros = (d.timeIntervalSince1970 - utcDate(2026, 11, 9, 20, 59, 44).timeIntervalSince1970) * 1_000_000
        #expect(abs(micros - 123_456) < 1)
    }

    @Test func offsets() {
        #expect(parseTimestamp("2026-11-10T09:00:00-06:00") == t(15))
        #expect(parseTimestamp("2026-11-10T15:00:00Z") == t(15))
        #expect(parseTimestamp("2026-11-10T15:00:00.5+0000") == t(15).addingTimeInterval(0.5))
        #expect(parseTimestamp("2026-11-10") == nil)
        #expect(parseTimestamp("garbage") == nil)
    }

    @Test func formats() {
        #expect(isoUTC(t(9)) == "2026-11-10T09:00:00Z")
        #expect(isoUTCNoZone(t(9)) == "2026-11-10T09:00:00")
    }
}
