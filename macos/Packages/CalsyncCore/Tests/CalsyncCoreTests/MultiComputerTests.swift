import Foundation
import Testing
@testable import CalsyncCore

private let now = utcDate(2026, 12, 3, 15)

@Suite struct MailboxTimeZoneTests {
    @Test func mapsWindowsAndIANANames() {
        #expect(ianaTimeZone(forMailboxTimeZone: "Central Standard Time")?.identifier == "America/Chicago")
        #expect(ianaTimeZone(forMailboxTimeZone: "Tokyo Standard Time")?.identifier == "Asia/Tokyo")
        #expect(ianaTimeZone(forMailboxTimeZone: "America/Denver")?.identifier == "America/Denver")
        #expect(ianaTimeZone(forMailboxTimeZone: "Not A Zone") == nil)
    }

    @Test func allDayEventsUseMailboxZone() async throws {
        // A Tokyo all-day event on Nov 26 starts at 15:00 UTC on Nov 25. Read
        // with this computer's zone (UTC here) it would land on Nov 25.
        let transport = FakeTransport { req in
            if req.url!.path.hasSuffix("/mailboxSettings/timeZone") {
                return (200, #"{"value": "Tokyo Standard Time"}"#)
            }
            return (200, """
            {"value": [{"id": "o1", "subject": "Holiday", "isAllDay": true, "showAs": "busy",
              "lastModifiedDateTime": "2026-11-01T00:00:00Z",
              "start": {"dateTime": "2026-11-25T15:00:00.0000000"}, "end": {"dateTime": "2026-11-26T15:00:00.0000000"}}]}
            """)
        }
        let o = GraphCalendar(auth: signedInAuth("Microsoft", transport: transport), transport: transport,
                              fallbackTimeZone: utcTZ)
        let events = try await o.list(from: now, to: now)
        #expect(events.first?.time == .allDay(start: LocalDate(year: 2026, month: 11, day: 26),
                                              end: LocalDate(year: 2026, month: 11, day: 27)))
    }

    @Test func noMailboxLookupWithoutAllDayEvents() async throws {
        let transport = FakeTransport { _ in (200, #"{"value": []}"#) }
        let o = GraphCalendar(auth: signedInAuth("Microsoft", transport: transport), transport: transport)
        _ = try await o.list(from: now, to: now)
        #expect(transport.requests.count == 1)
    }
}

@Suite struct IdempotentCreateTests {
    @Test func tokenIsStableWithinTenMinutes() {
        let a = idempotencyToken(for: "google:g1", at: utcDate(2026, 12, 3, 15, 0, 1))
        #expect(a == idempotencyToken(for: "google:g1", at: utcDate(2026, 12, 3, 15, 9, 59)))
        #expect(a != idempotencyToken(for: "google:g1", at: utcDate(2026, 12, 3, 15, 10, 0)))
        #expect(a != idempotencyToken(for: "google:g2", at: utcDate(2026, 12, 3, 15, 0, 1)))
        // Valid as a Google event ID: 5-1024 characters from 0-9 and a-v.
        #expect(a.count >= 5 && a.count <= 1024)
        let allowed = Set("0123456789abcdefghijklmnopqrstuv")
        #expect(a.allSatisfy { allowed.contains($0) })
    }

    @Test func googleCreateSendsIDAndAcceptsConflict() async throws {
        let transport = FakeTransport { _ in (409, #"{"error": {"code": 409, "message": "duplicate"}}"#) }
        let g = GoogleCalendar(auth: signedInAuth(transport: transport), transport: transport)
        let src = Event(side: .outlook, id: "o1", title: "X", time: .timed(start: now, end: now), updated: now)
        let before = Date()
        try await g.create(from: src, settings: SyncSettings())
        let expected = [before, Date()].map { idempotencyToken(for: "outlook:o1", at: $0) }
        #expect(expected.contains(bodyJSON(transport.requests[0])?["id"] as? String ?? ""))
    }

    @Test func graphCreateSendsTransactionID() async throws {
        let transport = FakeTransport { _ in (201, "{}") }
        let o = GraphCalendar(auth: signedInAuth("Microsoft", transport: transport), transport: transport)
        let src = Event(side: .google, id: "g1", title: "X", time: .timed(start: now, end: now), updated: now)
        let before = Date()
        try await o.create(from: src, settings: SyncSettings())
        let expected = [before, Date()].map { idempotencyToken(for: "google:g1", at: $0) }
        #expect(expected.contains(bodyJSON(transport.requests[0])?["transactionId"] as? String ?? ""))
    }
}

/// A fake Google lock event with ETags, shared by "computers".
private final class LockServer: @unchecked Sendable {
    private let lock = NSLock()
    private var event: [String: Any]?
    private var version = 0
    var writes: [String] = []

    func seed(owner: String, name: String, until: Date, cancelled: Bool = false) {
        lock.withLock {
            version += 1
            event = ["id": GoogleCalendarLease.eventID, "etag": "\"\(version)\"",
                     "status": cancelled ? "cancelled" : "confirmed",
                     "extendedProperties": ["private": ["calsync_lease_owner": owner, "calsync_lease_name": name,
                                                        "calsync_lease_until": isoUTC(until)]]]
        }
    }

    var owner: String? {
        lock.withLock {
            ((event?["extendedProperties"] as? [String: Any])?["private"] as? [String: String])?["calsync_lease_owner"]
        }
    }

    func handle(_ req: URLRequest) -> (Int, String) {
        lock.withLock {
            switch req.httpMethod {
            case "GET":
                guard let event else { return (404, #"{"error": {"code": 404}}"#) }
                return (200, String(decoding: try! JSONSerialization.data(withJSONObject: event), as: UTF8.self))
            case "POST":
                writes.append("POST")
                if event != nil { return (409, #"{"error": {"code": 409}}"#) }
                return store(req)
            case "PUT":
                writes.append("PUT")
                if let match = req.value(forHTTPHeaderField: "If-Match"), match != event?["etag"] as? String {
                    return (412, #"{"error": {"code": 412}}"#)
                }
                return store(req)
            default:
                return (400, "")
            }
        }
    }

    private func store(_ req: URLRequest) -> (Int, String) {
        version += 1
        var e = (try! JSONSerialization.jsonObject(with: req.httpBody!)) as! [String: Any]
        e["etag"] = "\"\(version)\""
        event = e
        return (200, String(decoding: try! JSONSerialization.data(withJSONObject: e), as: UTF8.self))
    }
}

@Suite struct LeaseTests {
    private func lease(_ server: LockServer, _ id: String) -> GoogleCalendarLease {
        let transport = FakeTransport { server.handle($0) }
        return GoogleCalendarLease(auth: signedInAuth(transport: transport), transport: transport,
                                   calendarID: "primary", owner: LeaseOwner(id: id, name: "Mac \(id)"))
    }

    @Test func createsLockWhenMissing() async throws {
        let server = LockServer()
        #expect(try await lease(server, "a").acquire(now: now) == .held)
        #expect(server.owner == "a")
    }

    @Test func respectsAnotherComputersLiveLease() async throws {
        let server = LockServer()
        server.seed(owner: "b", name: "Mac b", until: now.addingTimeInterval(300))
        let status = try await lease(server, "a").acquire(now: now)
        #expect(status == .heldByOther(name: "Mac b", until: now.addingTimeInterval(300)))
        #expect(server.writes.isEmpty)
    }

    @Test func takesOverExpiredLease() async throws {
        let server = LockServer()
        server.seed(owner: "b", name: "Mac b", until: now.addingTimeInterval(-1))
        #expect(try await lease(server, "a").acquire(now: now) == .held)
        #expect(server.owner == "a")
    }

    @Test func restoresDeletedLockEvent() async throws {
        let server = LockServer()
        server.seed(owner: "b", name: "Mac b", until: now.addingTimeInterval(300), cancelled: true)
        #expect(try await lease(server, "a").acquire(now: now) == .held)
    }

    @Test func renewsOnlyWhenHalfUsed() async throws {
        let server = LockServer()
        let a = lease(server, "a")
        #expect(try await a.acquire(now: now) == .held)
        #expect(try await a.acquire(now: now.addingTimeInterval(90)) == .held)
        #expect(server.writes == ["POST"])
        #expect(try await a.acquire(now: now.addingTimeInterval(400)) == .held)
        #expect(server.writes == ["POST", "PUT"])
    }

    @Test func secondComputerIsLockedOut() async throws {
        let server = LockServer()
        #expect(try await lease(server, "a").acquire(now: now) == .held)
        guard case .heldByOther(let name, _) = try await lease(server, "b").acquire(now: now) else {
            Issue.record("expected b to be locked out"); return
        }
        #expect(name == "Mac a")
    }

    @Test func releaseHandsOver() async throws {
        let server = LockServer()
        let a = lease(server, "a")
        #expect(try await a.acquire(now: now) == .held)
        try await a.release()
        #expect(try await lease(server, "b").acquire(now: now) == .held)
    }
}

private struct FixedLease: SyncLease {
    let status: LeaseStatus
    func acquire(now: Date) async throws -> LeaseStatus { status }
    func release() async throws {}
}

@Suite struct EngineLeaseTests {
    @Test func skipsWhenAnotherComputerSyncs() async {
        let g = FakeCalendar(.google, [Event(side: .google, id: "g1", title: "Lab",
                                             time: .timed(start: now, end: now), updated: .distantPast)])
        let o = FakeCalendar(.outlook)
        let engine = SyncEngine(google: g, outlook: o,
                                lease: FixedLease(status: .heldByOther(name: "Mac b", until: now)),
                                settings: SyncSettings(), log: { _ in }, now: { now })
        let r = await engine.runPass()
        guard case .skipped(let holder) = r.outcome else { Issue.record("expected skip"); return }
        #expect(holder == "Mac b")
        #expect(await o.writes.isEmpty)
        // A dry run doesn't need the lease.
        let preview = await engine.runPass(dryRun: true)
        #expect(preview.actions.count == 1)
    }
}
