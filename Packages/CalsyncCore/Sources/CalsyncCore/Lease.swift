import Foundation

/// Who is asking for the lease.
public struct LeaseOwner: Sendable, Hashable {
    public var id: String      // stable per installation
    public var name: String    // shown to other computers, e.g. "Nate's MacBook Air"

    public init(id: String, name: String) {
        self.id = id
        self.name = name
    }
}

public enum LeaseStatus: Sendable, Hashable {
    case held
    case heldByOther(name: String, until: Date)
}

/// Makes sure only one computer syncs at a time.
public protocol SyncLease: Sendable {
    func acquire(now: Date) async throws -> LeaseStatus
    func release() async throws
}

/// A lease stored on a hidden event on the Google calendar, far outside the
/// sync window (1 January 2000). Updates use the event's ETag with If-Match,
/// so two computers can't both take the lease: the slower one gets HTTP 412.
///
/// The holder renews the lease once less than half of `ttl` is left, so the
/// event is written every few minutes, not every pass. If the holder goes to
/// sleep, another computer takes over once the lease expires.
public struct GoogleCalendarLease: SyncLease {
    public static let eventID = "calsnclease0"   // Google IDs allow only 0-9 and a-v.
    static let ownerKey = "calsync_lease_owner"
    static let nameKey = "calsync_lease_name"
    static let untilKey = "calsync_lease_until"

    let auth: AccountAuth
    let transport: HTTPTransport
    let owner: LeaseOwner
    let ttl: TimeInterval
    let eventsURL: String

    public init(auth: AccountAuth, transport: HTTPTransport, calendarID: String, owner: LeaseOwner,
                ttl: TimeInterval = 600) {
        self.auth = auth
        self.transport = transport
        self.owner = owner
        self.ttl = ttl
        eventsURL = "https://www.googleapis.com/calendar/v3/calendars/\(pathEscape(calendarID))/events"
    }

    private var eventURL: URL { makeURL("\(eventsURL)/\(Self.eventID)") }

    struct Current {
        var etag: String?
        var ownerID: String?
        var ownerName: String?
        var until: Date?
        var cancelled: Bool
    }

    private func fetch() async throws -> Current? {
        let data = try await authorizedRequest(transport: transport, auth: auth, label: "Google", method: "GET",
                                               url: eventURL, allowedErrors: [404, 410])
        let obj = try jsonObject(data)
        guard obj["id"] != nil else { return nil }  // 404 body
        let props = ((obj["extendedProperties"] as? [String: Any])?["private"] as? [String: Any]) ?? [:]
        return Current(
            etag: obj["etag"] as? String,
            ownerID: props[Self.ownerKey] as? String,
            ownerName: props[Self.nameKey] as? String,
            until: (props[Self.untilKey] as? String).flatMap(parseTimestamp),
            cancelled: (obj["status"] as? String) == "cancelled"
        )
    }

    private func body(until: Date) -> [String: Any] {
        [
            "id": Self.eventID,
            "summary": "calsync lock (please don't delete)",
            "description": "Lets calsync run on more than one computer without two of them syncing at once.",
            "start": ["date": "2000-01-01"],
            "end": ["date": "2000-01-02"],
            "status": "confirmed",
            "transparency": "transparent",
            "visibility": "private",
            "reminders": ["useDefault": false, "overrides": [Any]()] as [String: Any],
            "extendedProperties": ["private": [
                Self.ownerKey: owner.id,
                Self.nameKey: owner.name,
                Self.untilKey: isoUTC(until),
            ]],
        ]
    }

    public func acquire(now: Date) async throws -> LeaseStatus {
        let until = now.addingTimeInterval(ttl)
        guard let current = try await fetch() else {
            // No lock event yet, so create it.
            let data = try await authorizedRequest(
                transport: transport, auth: auth, label: "Google", method: "POST",
                url: makeURL(eventsURL, query: [("sendUpdates", "none")]),
                body: try jsonData(body(until: until)), allowedErrors: [409])
            if (try? jsonObject(data))?["id"] != nil { return .held }
            // 409: the ID exists but we can't read it, which happens after the
            // event was deleted. Overwrite it to bring it back. (If another
            // computer created it a moment ago, both may sync once; copies are
            // created with IDs that make that harmless.)
            _ = try await authorizedRequest(
                transport: transport, auth: auth, label: "Google", method: "PUT",
                url: makeURL("\(eventsURL)/\(Self.eventID)", query: [("sendUpdates", "none")]),
                body: try jsonData(body(until: until)))
            return .held
        }

        let live = !current.cancelled && (current.until ?? .distantPast) > now
        if live, current.ownerID != owner.id {
            return .heldByOther(name: current.ownerName ?? "another computer", until: current.until!)
        }
        if live, let held = current.until, held.timeIntervalSince(now) > ttl / 2 {
            return .held  // Ours, with plenty of time left.
        }

        // Take or renew it, but only if nobody changed it since we looked.
        var headers: [String: String] = [:]
        if let etag = current.etag { headers["If-Match"] = etag }
        let data = try await authorizedRequest(
            transport: transport, auth: auth, label: "Google", method: "PUT",
            url: makeURL("\(eventsURL)/\(Self.eventID)", query: [("sendUpdates", "none")]),
            body: try jsonData(body(until: until)), headers: headers, allowedErrors: [412])
        if (try? jsonObject(data))?["id"] != nil {
            return .held
        }
        return .heldByOther(name: "another computer", until: until)
    }

    /// Lets another computer take over right away, for example before sleep.
    public func release() async throws {
        guard let current = try await fetch(), !current.cancelled, current.ownerID == owner.id else { return }
        var headers: [String: String] = [:]
        if let etag = current.etag { headers["If-Match"] = etag }
        _ = try await authorizedRequest(
            transport: transport, auth: auth, label: "Google", method: "PUT",
            url: makeURL("\(eventsURL)/\(Self.eventID)", query: [("sendUpdates", "none")]),
            body: try jsonData(body(until: Date(timeIntervalSince1970: 0))), headers: headers,
            allowedErrors: [412])
    }
}
