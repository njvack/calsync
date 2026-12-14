import Foundation
import Testing
@testable import CalsyncCore

private let old = utcDate(2026, 11, 1)

private func gEvent(_ extra: String) -> [String: Any] {
    let json = """
    {"id": "g1", "summary": "Lab meeting", "updated": "2026-11-01T12:00:00.000Z",
     "start": {"dateTime": "2026-11-10T09:00:00-06:00"}, "end": {"dateTime": "2026-11-10T10:00:00-06:00"}
     \(extra.isEmpty ? "" : ", " + extra)}
    """
    return try! JSONSerialization.jsonObject(with: Data(json.utf8)) as! [String: Any]
}

private func oEvent(_ extra: String) -> [String: Any] {
    let json = """
    {"id": "o1", "subject": "Lab meeting", "lastModifiedDateTime": "2026-11-01T12:00:00.1234567Z",
     "isAllDay": false, "showAs": "busy",
     "start": {"dateTime": "2026-11-10T15:00:00.0000000", "timeZone": "UTC"},
     "end": {"dateTime": "2026-11-10T16:00:00.0000000", "timeZone": "UTC"}
     \(extra.isEmpty ? "" : ", " + extra)}
    """
    return try! JSONSerialization.jsonObject(with: Data(json.utf8)) as! [String: Any]
}

@Suite struct GoogleParseTests {
    @Test func timed() throws {
        let e = try GoogleCalendar.parse(gEvent(""))
        #expect(e.time == .timed(start: utcDate(2026, 11, 10, 15), end: utcDate(2026, 11, 10, 16)))
        #expect(e.title == "Lab meeting" && e.copyable && !e.isPrivate && !e.isTentative && e.mark == nil)
        #expect(e.updated == utcDate(2026, 11, 1, 12))
    }

    @Test func allDay() throws {
        var raw = gEvent("")
        raw["start"] = ["date": "2026-11-26"]
        raw["end"] = ["date": "2026-11-27"]
        let e2 = try GoogleCalendar.parse(raw)
        #expect(e2.time == .allDay(start: LocalDate(year: 2026, month: 11, day: 26),
                                   end: LocalDate(year: 2026, month: 11, day: 27)))
    }

    @Test func notCopyable() throws {
        #expect(try !GoogleCalendar.parse(gEvent(#""status": "cancelled""#)).copyable)
        #expect(try !GoogleCalendar.parse(gEvent(#""transparency": "transparent""#)).copyable)
        #expect(try !GoogleCalendar.parse(gEvent(#""eventType": "workingLocation""#)).copyable)
        #expect(try !GoogleCalendar.parse(gEvent(#""eventType": "birthday""#)).copyable)
        #expect(try !GoogleCalendar.parse(gEvent(
            #""attendees": [{"email": "a@x", "responseStatus": "accepted"}, {"self": true, "responseStatus": "declined"}]"#)).copyable)
        #expect(try GoogleCalendar.parse(gEvent(#""attendees": [{"email": "a@x", "responseStatus": "declined"}]"#)).copyable)
        #expect(try GoogleCalendar.parse(gEvent(#""eventType": "focusTime""#)).copyable)
    }

    @Test func flags() throws {
        #expect(try GoogleCalendar.parse(gEvent(#""visibility": "private""#)).isPrivate)
        #expect(try GoogleCalendar.parse(gEvent(#""visibility": "confidential""#)).isPrivate)
        #expect(try GoogleCalendar.parse(gEvent(#""attendees": [{"self": true, "responseStatus": "tentative"}]"#)).isTentative)
        #expect(try GoogleCalendar.parse(gEvent(#""extendedProperties": {"private": {"calsync_src": "outlook:abc"}}"#)).mark
                == "outlook:abc")
    }

    @Test func bodyMatchesScript() {
        let src = Event(side: .outlook, id: "abc", title: "Lab meeting",
                        time: .timed(start: utcDate(2026, 11, 10, 15), end: utcDate(2026, 11, 10, 16)),
                        updated: old, isPrivate: true)
        let b = GoogleCalendar.body(for: src, settings: SyncSettings()) as NSDictionary
        let expected: NSDictionary = [
            "start": ["dateTime": "2026-11-10T15:00:00Z"], "end": ["dateTime": "2026-11-10T16:00:00Z"],
            "summary": "Busy", "description": "Copied from outlook by calsync.",
            "transparency": "opaque", "visibility": "private",
            "reminders": ["useDefault": false, "overrides": [Any]()],
            "extendedProperties": ["private": ["calsync_src": "outlook:abc"]],
        ]
        #expect(b == expected)
    }

    @Test func allDayBody() {
        let src = Event(side: .outlook, id: "abc", title: "Holiday",
                        time: .allDay(start: LocalDate(year: 2026, month: 11, day: 26),
                                      end: LocalDate(year: 2026, month: 11, day: 27)), updated: old)
        let b = GoogleCalendar.body(for: src, settings: SyncSettings())
        #expect((b["start"] as? [String: String]) == ["date": "2026-11-26"])
        #expect((b["end"] as? [String: String]) == ["date": "2026-11-27"])
        #expect(b["visibility"] as? String == "default")
    }

    @Test func listFollowsPages() async throws {
        let transport = FakeTransport { req in
            if queryValue(req, "pageToken") == nil {
                return (200, #"{"items": [{"id": "a", "updated": "2026-11-01T00:00:00Z", "start": {"date": "2026-11-26"}, "end": {"date": "2026-11-27"}}], "nextPageToken": "p2"}"#)
            }
            return (200, #"{"items": [{"id": "b", "updated": "2026-11-01T00:00:00Z", "start": {"date": "2026-11-27"}, "end": {"date": "2026-11-28"}}]}"#)
        }
        let g = GoogleCalendar(auth: signedInAuth(transport: transport), transport: transport)
        let events = try await g.list(from: utcDate(2026, 11, 8), to: utcDate(2027, 1, 8, 12, 30))
        #expect(events.map(\.id) == ["a", "b"])
        let first = transport.requests[0]
        #expect(first.url!.path == "/calendar/v3/calendars/primary/events")
        #expect(queryValue(first, "timeMin") == "2026-11-08T00:00:00Z")
        #expect(queryValue(first, "timeMax") == "2027-01-08T12:30:00Z")
        #expect(queryValue(first, "singleEvents") == "true")
        #expect(queryValue(first, "maxResults") == "2500")
        #expect(queryValue(first, "showDeleted") == "false")
        #expect(first.value(forHTTPHeaderField: "Authorization") == "Bearer at")
        #expect(queryValue(transport.requests[1], "pageToken") == "p2")
    }

    @Test func writes() async throws {
        let transport = FakeTransport { req in
            req.httpMethod == "DELETE" ? (410, "gone") : (200, "{}")
        }
        let g = GoogleCalendar(auth: signedInAuth(transport: transport), transport: transport)
        let src = Event(side: .outlook, id: "abc", title: "X", time: .timed(start: old, end: old), updated: old)
        let copy = Event(side: .google, id: "c1", title: "X", time: .timed(start: old, end: old), updated: old,
                         mark: "outlook:abc")
        try await g.create(from: src, settings: SyncSettings())
        try await g.update(copy, from: src, settings: SyncSettings())
        try await g.delete(copy)
        let r = transport.requests
        #expect(r.map { $0.httpMethod! } == ["POST", "PATCH", "DELETE"])
        #expect(r.allSatisfy { queryValue($0, "sendUpdates") == "none" })
        #expect(r[1].url!.path.hasSuffix("/events/c1"))
    }

    @Test func errorsCarryStatus() async {
        let transport = FakeTransport { _ in (503, "busy") }
        let g = GoogleCalendar(auth: signedInAuth(transport: transport), transport: transport)
        do {
            _ = try await g.list(from: old, to: old)
            Issue.record("expected an error")
        } catch {
            #expect(isTransient(error))
        }
    }
}

@Suite struct GraphParseTests {
    let chicago = TimeZone(identifier: "America/Chicago")!

    @Test func timed() throws {
        let e = try GraphCalendar.parse(oEvent(""), allDayTimeZone: chicago)
        #expect(e.time == .timed(start: utcDate(2026, 11, 10, 15), end: utcDate(2026, 11, 10, 16)))
        #expect(e.side == .outlook && e.copyable && e.mark == nil)
    }

    @Test func allDayUsesLocalTimeZone() throws {
        // The America/Chicago case from tests/test_plan.py.
        var raw = oEvent("")
        raw["isAllDay"] = true
        raw["subject"] = "Holiday"
        raw["start"] = ["dateTime": "2026-11-26T06:00:00.0000000"]
        raw["end"] = ["dateTime": "2026-11-27T06:00:00.0000000"]
        let e = try GraphCalendar.parse(raw, allDayTimeZone: chicago)
        #expect(e.time == .allDay(start: LocalDate(year: 2026, month: 11, day: 26),
                                  end: LocalDate(year: 2026, month: 11, day: 27)))
    }

    @Test func notCopyable() throws {
        #expect(try !GraphCalendar.parse(oEvent(#""isCancelled": true"#), allDayTimeZone: chicago).copyable)
        #expect(try !GraphCalendar.parse(oEvent(#""responseStatus": {"response": "declined"}"#), allDayTimeZone: chicago).copyable)
        var free = oEvent(""); free["showAs"] = "free"
        #expect(try !GraphCalendar.parse(free, allDayTimeZone: chicago).copyable)
        var elsewhere = oEvent(""); elsewhere["showAs"] = "workingElsewhere"
        #expect(try !GraphCalendar.parse(elsewhere, allDayTimeZone: chicago).copyable)
    }

    @Test func flags() throws {
        #expect(try GraphCalendar.parse(oEvent(#""sensitivity": "confidential""#), allDayTimeZone: chicago).isPrivate)
        #expect(try GraphCalendar.parse(oEvent(#""responseStatus": {"response": "tentativelyAccepted"}"#),
                                        allDayTimeZone: chicago).isTentative)
        var tent = oEvent(""); tent["showAs"] = "tentative"
        #expect(try GraphCalendar.parse(tent, allDayTimeZone: chicago).isTentative)
        // Graph may change the id's case; calsync.py compares case-insensitively.
        let marked = try GraphCalendar.parse(oEvent(
            #""singleValueExtendedProperties": [{"id": "String {6F1C2A8E-4B7D-4E2A-9C51-3D8E0F7A2B94} Name calsync_src", "value": "google:g1"}]"#),
            allDayTimeZone: chicago)
        #expect(marked.mark == "google:g1")
    }

    @Test func timedBodyMatchesScript() {
        let src = Event(side: .google, id: "g1", title: "Lab meeting",
                        time: .timed(start: utcDate(2026, 11, 10, 15), end: utcDate(2026, 11, 10, 16)),
                        updated: old, isTentative: true)
        let b = GraphCalendar.body(for: src, settings: SyncSettings(), mailboxTimeZone: nil) as NSDictionary
        let expected: NSDictionary = [
            "isAllDay": false,
            "start": ["dateTime": "2026-11-10T15:00:00", "timeZone": "UTC"],
            "end": ["dateTime": "2026-11-10T16:00:00", "timeZone": "UTC"],
            "subject": "Lab meeting",
            "body": ["contentType": "text", "content": "Copied from google by calsync."],
            "showAs": "tentative", "sensitivity": "normal", "isReminderOn": false,
            "singleValueExtendedProperties": [["id": graphMarkPropertyID, "value": "google:g1"]],
        ]
        #expect(b == expected)
    }

    @Test func writesAndMailboxTimeZone() async throws {
        let transport = FakeTransport { req in
            if req.url!.path.hasSuffix("/mailboxSettings/timeZone") {
                return (200, #"{"value": "Central Standard Time"}"#)
            }
            return req.httpMethod == "DELETE" ? (404, "") : (201, "{}")
        }
        let o = GraphCalendar(auth: signedInAuth("Microsoft", transport: transport), transport: transport,
                              fallbackTimeZone: chicago)
        let src = Event(side: .google, id: "g1", title: "Holiday",
                        time: .allDay(start: LocalDate(year: 2026, month: 11, day: 26),
                                      end: LocalDate(year: 2026, month: 11, day: 27)), updated: old)
        let copy = Event(side: .outlook, id: "c1", title: "Holiday", time: src.time, updated: old, mark: "google:g1")
        try await o.create(from: src, settings: SyncSettings())
        try await o.update(copy, from: src, settings: SyncSettings())
        try await o.delete(copy)

        let r = transport.requests
        #expect(r.map { $0.httpMethod! } == ["GET", "POST", "PATCH", "DELETE"])
        #expect(r.allSatisfy { $0.value(forHTTPHeaderField: "Prefer") == "outlook.timezone=\"UTC\"" })
        let created = bodyJSON(r[1])!
        #expect(created["isAllDay"] as? Bool == true)
        #expect((created["start"] as? NSDictionary) == ["dateTime": "2026-11-26T00:00:00",
                                                         "timeZone": "Central Standard Time"])
        #expect(created["singleValueExtendedProperties"] != nil)
        #expect(bodyJSON(r[2])!["singleValueExtendedProperties"] == nil)
        #expect(r[2].url!.path == "/v1.0/me/events/c1")
    }

    @Test func listQueryAndPaging() async throws {
        let transport = FakeTransport { req in
            if req.url!.absoluteString.contains("skip=1") {
                return (200, #"{"value": []}"#)
            }
            return (200, #"{"value": [], "@odata.nextLink": "https://graph.microsoft.com/v1.0/me/calendarView?skip=1"}"#)
        }
        let o = GraphCalendar(auth: signedInAuth("Microsoft", transport: transport), transport: transport)
        _ = try await o.list(from: utcDate(2026, 11, 8), to: utcDate(2027, 1, 8))
        let first = transport.requests[0]
        #expect(transport.requests.count == 2)
        #expect(queryValue(first, "startDateTime") == "2026-11-08T00:00:00Z")
        #expect(queryValue(first, "$top") == "250")
        #expect(queryValue(first, "$expand") == "singleValueExtendedProperties($filter=id eq '\(graphMarkPropertyID)')")
        #expect(queryValue(first, "$select")!.hasPrefix("id,subject,start,end,isAllDay"))
    }
}
