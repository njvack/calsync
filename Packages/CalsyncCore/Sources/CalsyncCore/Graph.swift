import Foundation

/// The Graph single-value extended property holding the marker. Must match
/// calsync.py exactly so the app recognizes the script's copies.
public let graphMarkPropertyID = "String {6f1c2a8e-4b7d-4e2a-9c51-3d8e0f7a2b94} Name calsync_src"

/// Maps Graph's mailbox time zone (usually a Windows name such as
/// "Central Standard Time", sometimes an IANA name) to a TimeZone.
public func ianaTimeZone(forMailboxTimeZone name: String) -> TimeZone? {
    if let id = windowsTimeZones[name] { return TimeZone(identifier: id) }
    if name.contains("/") || name == "UTC" { return TimeZone(identifier: name) }
    return nil
}

/// Microsoft Graph v1.0, default calendar.
public actor GraphCalendar: CalendarProvider {
    public nonisolated let side = Side.outlook
    let auth: AccountAuth
    let transport: HTTPTransport
    let fallbackTimeZone: TimeZone
    private var mailboxTimeZone: String?

    static let base = "https://graph.microsoft.com/v1.0"

    /// All-day events are read back as dates in the mailbox's time zone, so
    /// every computer agrees on them. `fallbackTimeZone` is used only if the
    /// mailbox's zone has a name we can't map.
    public init(auth: AccountAuth, transport: HTTPTransport, fallbackTimeZone: TimeZone = .current) {
        self.auth = auth
        self.transport = transport
        self.fallbackTimeZone = fallbackTimeZone
    }

    private func request(_ method: String, _ url: URL, body: [String: Any]? = nil,
                         allowedErrors: Set<Int> = []) async throws -> Data {
        try await authorizedRequest(transport: transport, auth: auth, label: "Graph", method: method, url: url,
                                    body: try body.map(jsonData),
                                    headers: ["Prefer": "outlook.timezone=\"UTC\""],
                                    allowedErrors: allowedErrors)
    }

    /// Needed so all-day copies land on the right date in Outlook.
    func mailboxTZ() async throws -> String {
        if let mailboxTimeZone { return mailboxTimeZone }
        let data = try jsonObject(try await request("GET", makeURL("\(Self.base)/me/mailboxSettings/timeZone")))
        guard let tz = data["value"] as? String else {
            throw SyncError.badResponse("Graph mailboxSettings/timeZone returned no value")
        }
        mailboxTimeZone = tz
        return tz
    }

    public func list(from start: Date, to end: Date) async throws -> [Event] {
        var url: URL? = makeURL("\(Self.base)/me/calendarView", query: [
            ("startDateTime", isoUTC(start)),
            ("endDateTime", isoUTC(end)),
            ("$top", "250"),
            ("$select", "id,subject,start,end,isAllDay,lastModifiedDateTime,showAs,"
                + "sensitivity,responseStatus,isCancelled,type"),
            ("$expand", "singleValueExtendedProperties($filter=id eq '\(graphMarkPropertyID)')"),
        ])
        var items: [[String: Any]] = []
        while let next = url {
            let data = try jsonObject(try await request("GET", next))
            items += data["value"] as? [[String: Any]] ?? []
            url = (data["@odata.nextLink"] as? String).flatMap(URL.init(string:))
        }
        let hasAllDay = items.contains { ($0["isAllDay"] as? Bool) == true }
        let tz = hasAllDay ? try await allDayTimeZone() : fallbackTimeZone
        return try items.map { try Self.parse($0, allDayTimeZone: tz) }
    }

    /// The mailbox's time zone as a TimeZone, for reading all-day events.
    func allDayTimeZone() async throws -> TimeZone {
        ianaTimeZone(forMailboxTimeZone: try await mailboxTZ()) ?? fallbackTimeZone
    }

    /// Mirrors calsync.py's `Outlook._parse`.
    public static func parse(_ e: [String: Any], allDayTimeZone: TimeZone) throws -> Event {
        guard let id = e["id"] as? String,
              let s = ((e["start"] as? [String: Any])?["dateTime"] as? String).flatMap(parseTimestamp),
              let en = ((e["end"] as? [String: Any])?["dateTime"] as? String).flatMap(parseTimestamp)
        else { throw SyncError.badResponse("Graph event is missing id, start, or end") }
        guard let updated = (e["lastModifiedDateTime"] as? String).flatMap(parseTimestamp) else {
            throw SyncError.badResponse("Graph event \(id) has no lastModifiedDateTime")
        }
        let isAllDay = (e["isAllDay"] as? Bool) ?? false
        let time: EventTime = isAllDay
            // Returned as UTC; shift back to the mailbox's zone to recover the dates.
            ? .allDay(start: LocalDate(s, in: allDayTimeZone), end: LocalDate(en, in: allDayTimeZone))
            : .timed(start: s, end: en)

        let props = e["singleValueExtendedProperties"] as? [[String: Any]] ?? []
        let mark = props.first {
            ($0["id"] as? String)?.lowercased() == graphMarkPropertyID.lowercased()
        }?["value"] as? String
        let response = (e["responseStatus"] as? [String: Any])?["response"] as? String
        let showAs = e["showAs"] as? String
        let sensitivity = e["sensitivity"] as? String
        let copyable = !((e["isCancelled"] as? Bool) ?? false)
            && response != "declined"
            && showAs != "free" && showAs != "workingElsewhere"

        return Event(
            side: .outlook, id: id, title: e["subject"] as? String ?? "", time: time, updated: updated,
            mark: mark, copyable: copyable,
            isPrivate: sensitivity == "private" || sensitivity == "confidential",
            isTentative: response == "tentativelyAccepted" || showAs == "tentative"
        )
    }

    /// Mirrors calsync.py's `Outlook._body`. `mailboxTimeZone` is only used
    /// for all-day events.
    public static func body(for src: Event, settings: SyncSettings, mailboxTimeZone: String?) -> [String: Any] {
        var b: [String: Any] = [
            "subject": copyTitle(src, settings),
            "body": ["contentType": "text", "content": copyDescription(src)],
            "showAs": src.isTentative ? "tentative" : "busy",
            "sensitivity": src.isPrivate ? "private" : "normal",
            "isReminderOn": false,
            "singleValueExtendedProperties": [["id": graphMarkPropertyID, "value": src.key]],
        ]
        switch src.time {
        case .allDay(let s, let e):
            let tz = mailboxTimeZone ?? "UTC"
            b["isAllDay"] = true
            b["start"] = ["dateTime": "\(s.iso)T00:00:00", "timeZone": tz]
            b["end"] = ["dateTime": "\(e.iso)T00:00:00", "timeZone": tz]
        case .timed(let s, let e):
            b["isAllDay"] = false
            b["start"] = ["dateTime": isoUTCNoZone(s), "timeZone": "UTC"]
            b["end"] = ["dateTime": isoUTCNoZone(e), "timeZone": "UTC"]
        }
        return b
    }

    private func body(for src: Event, settings: SyncSettings) async throws -> [String: Any] {
        let tz = src.time.isAllDay ? try await mailboxTZ() : nil
        return Self.body(for: src, settings: settings, mailboxTimeZone: tz)
    }

    /// `transactionId` makes a repeated create (from another computer, or a
    /// retry) return the existing event instead of making a second one.
    public func create(from source: Event, settings: SyncSettings) async throws {
        var b = try await body(for: source, settings: settings)
        b["transactionId"] = idempotencyToken(for: source.key, at: Date())
        _ = try await request("POST", makeURL("\(Self.base)/me/events"), body: b, allowedErrors: [409])
    }

    public func update(_ copy: Event, from source: Event, settings: SyncSettings) async throws {
        var b = try await body(for: source, settings: settings)
        b.removeValue(forKey: "singleValueExtendedProperties")
        _ = try await request("PATCH", makeURL("\(Self.base)/me/events/\(pathEscape(copy.id))"), body: b)
    }

    public func delete(_ copy: Event) async throws {
        _ = try await request("DELETE", makeURL("\(Self.base)/me/events/\(pathEscape(copy.id))"),
                              allowedErrors: [404])
    }
}
