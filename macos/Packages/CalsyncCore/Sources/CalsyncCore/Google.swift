import CryptoKit
import Foundation

/// One calendar the engine can read and write.
public protocol CalendarProvider: Sendable {
    var side: Side { get }
    func list(from start: Date, to end: Date) async throws -> [Event]
    func create(from source: Event, settings: SyncSettings) async throws
    func update(_ copy: Event, from source: Event, settings: SyncSettings) async throws
    func delete(_ copy: Event) async throws
}

/// Key under which copies store their source. Shared with calsync.py.
public let markKey = "calsync_src"

func copyDescription(_ source: Event) -> String {
    "Copied from \(source.side.rawValue) by calsync."
}

/// Google Calendar API v3.
public struct GoogleCalendar: CalendarProvider {
    public let side = Side.google
    let auth: AccountAuth
    let transport: HTTPTransport
    let base: String

    public init(auth: AccountAuth, transport: HTTPTransport, calendarID: String = "primary") {
        self.auth = auth
        self.transport = transport
        let id = calendarID.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(CharacterSet(charactersIn: "/"))) ?? calendarID
        base = "https://www.googleapis.com/calendar/v3/calendars/\(id)/events"
    }

    private func request(_ method: String, _ url: URL, body: [String: Any]? = nil,
                         allowedErrors: Set<Int> = []) async throws -> Data {
        try await authorizedRequest(transport: transport, auth: auth, label: "Google", method: method, url: url,
                                    body: try body.map(jsonData), allowedErrors: allowedErrors)
    }

    public func list(from start: Date, to end: Date) async throws -> [Event] {
        var out: [Event] = []
        var pageToken: String?
        repeat {
            var q: [(String, String)] = [
                ("timeMin", isoUTC(start)), ("timeMax", isoUTC(end)),
                ("singleEvents", "true"), ("maxResults", "2500"), ("showDeleted", "false"),
            ]
            if let pageToken { q.append(("pageToken", pageToken)) }
            let data = try jsonObject(try await request("GET", makeURL(base, query: q)))
            for item in data["items"] as? [[String: Any]] ?? [] {
                out.append(try Self.parse(item))
            }
            pageToken = data["nextPageToken"] as? String
        } while pageToken != nil
        return out
    }

    /// Mirrors calsync.py's `Google._parse`.
    public static func parse(_ e: [String: Any]) throws -> Event {
        guard let id = e["id"] as? String,
              let start = e["start"] as? [String: Any], let end = e["end"] as? [String: Any]
        else { throw SyncError.badResponse("Google event is missing id, start, or end") }

        let time: EventTime
        if let sd = start["date"] as? String {
            guard let s = LocalDate(iso: sd), let ed = end["date"] as? String, let en = LocalDate(iso: ed) else {
                throw SyncError.badResponse("Google event \(id) has a bad all-day date")
            }
            time = .allDay(start: s, end: en)
        } else {
            guard let s = (start["dateTime"] as? String).flatMap(parseTimestamp),
                  let en = (end["dateTime"] as? String).flatMap(parseTimestamp)
            else { throw SyncError.badResponse("Google event \(id) has a bad dateTime") }
            time = .timed(start: s, end: en)
        }
        guard let updated = (e["updated"] as? String).flatMap(parseTimestamp) else {
            throw SyncError.badResponse("Google event \(id) has no updated time")
        }

        let attendees = e["attendees"] as? [[String: Any]] ?? []
        let me = attendees.first { ($0["self"] as? Bool) == true } ?? [:]
        let response = me["responseStatus"] as? String
        let eventType = e["eventType"] as? String ?? "default"
        let copyable = (e["status"] as? String) != "cancelled"
            && response != "declined"
            && (e["transparency"] as? String) != "transparent"
            && !["workingLocation", "birthday"].contains(eventType)
        let extended = e["extendedProperties"] as? [String: Any]
        let privateProps = extended?["private"] as? [String: Any]
        let visibility = e["visibility"] as? String

        return Event(
            side: .google, id: id, title: e["summary"] as? String ?? "", time: time, updated: updated,
            mark: privateProps?[markKey] as? String,
            copyable: copyable,
            isPrivate: visibility == "private" || visibility == "confidential",
            isTentative: response == "tentative"
        )
    }

    /// Mirrors calsync.py's `Google._body`.
    public static func body(for src: Event, settings: SyncSettings) -> [String: Any] {
        var b: [String: Any] = [
            "summary": copyTitle(src, settings),
            "description": copyDescription(src),
            "transparency": "opaque",
            "visibility": src.isPrivate ? "private" : "default",
            "reminders": ["useDefault": false, "overrides": [Any]()] as [String: Any],
            "extendedProperties": ["private": [markKey: src.key]],
        ]
        switch src.time {
        case .allDay(let s, let e):
            b["start"] = ["date": s.iso]
            b["end"] = ["date": e.iso]
        case .timed(let s, let e):
            b["start"] = ["dateTime": isoUTC(s)]
            b["end"] = ["dateTime": isoUTC(e)]
        }
        return b
    }

    /// The copy gets an ID derived from its source, so if another computer
    /// creates the same copy at the same time, the second insert fails with
    /// 409 instead of making a duplicate.
    public func create(from source: Event, settings: SyncSettings) async throws {
        var b = Self.body(for: source, settings: settings)
        b["id"] = idempotencyToken(for: source.key, at: Date())
        _ = try await request("POST", makeURL(base, query: [("sendUpdates", "none")]), body: b,
                              allowedErrors: [409])
    }

    public func update(_ copy: Event, from source: Event, settings: SyncSettings) async throws {
        _ = try await request("PATCH", makeURL("\(base)/\(pathEscape(copy.id))", query: [("sendUpdates", "none")]),
                              body: Self.body(for: source, settings: settings))
    }

    public func delete(_ copy: Event) async throws {
        _ = try await request("DELETE", makeURL("\(base)/\(pathEscape(copy.id))", query: [("sendUpdates", "none")]),
                              allowedErrors: [404, 410])
    }
}

/// A token that's the same for the same source within a 10-minute window,
/// so two computers creating the same copy at once collide, but a copy that
/// was deleted can be created again later. Lowercase hex is valid as a Google
/// event ID (which allows 0-9 and a-v).
public func idempotencyToken(for sourceKey: String, at date: Date) -> String {
    let bucket = Int(date.timeIntervalSince1970 / 600)
    let digest = SHA256.hash(data: Data("calsync|\(sourceKey)|\(bucket)".utf8))
    return "cs" + digest.prefix(16).map { String(format: "%02x", $0) }.joined()
}

func pathEscape(_ s: String) -> String {
    s.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(CharacterSet(charactersIn: "/"))) ?? s
}
