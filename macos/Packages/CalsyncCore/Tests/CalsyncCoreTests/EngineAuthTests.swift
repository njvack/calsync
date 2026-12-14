import Foundation
import Testing
@testable import CalsyncCore

private let now = utcDate(2026, 11, 9, 21)
private let old = now.addingTimeInterval(-3600)

private func ev(_ side: Side, _ id: String, _ title: String, _ h: Int, mark: String? = nil) -> Event {
    Event(side: side, id: id, title: title,
          time: .timed(start: utcDate(2026, 11, 10, h), end: utcDate(2026, 11, 10, h + 1)), updated: old, mark: mark)
}

private func engine(_ g: FakeCalendar, _ o: FakeCalendar, log: LogCollector, verbose: Bool = false) -> SyncEngine {
    SyncEngine(google: g, outlook: o, settings: SyncSettings(), verbose: verbose,
               log: { log.append($0) }, now: { now })
}

@Suite struct EngineTests {
    @Test func appliesBothDirectionsInOrder() async {
        let g = FakeCalendar(.google, [ev(.google, "g1", "Lab", 9)])
        let o = FakeCalendar(.outlook, [ev(.outlook, "o1", "Standup", 10)])
        let log = LogCollector()
        let r = await engine(g, o, log: log).runPass()
        #expect(r.outcome.isError == false)
        #expect(await o.writes == ["create google:g1"])
        #expect(await g.writes == ["create outlook:o1"])
        #expect(log.lines == ["create in outlook: google [2026-11-10 09:00Z] 'Lab'",
                              "create in google: outlook [2026-11-10 10:00Z] 'Standup'"])
    }

    @Test func fetchFailureMeansNoWrites() async {
        let g = FakeCalendar(.google, [ev(.google, "g1", "Lab", 9)])
        let o = FakeCalendar(.outlook, [ev(.outlook, "o1", "Standup", 10)])
        await o.setListError(SyncError.http(status: 403, message: "Graph GET x: 403 nope"))
        let log = LogCollector()
        let r = await engine(g, o, log: log).runPass()
        #expect(await g.writes.isEmpty)
        #expect(await o.writes.isEmpty)
        guard case .failure = r.outcome else { Issue.record("expected failure"); return }
        #expect(log.lines == ["error: ApiError: Graph GET x: 403 nope"])
    }

    @Test func dryRunWritesNothing() async {
        let g = FakeCalendar(.google, [ev(.google, "g1", "Lab", 9)])
        let o = FakeCalendar(.outlook)
        let log = LogCollector()
        let r = await engine(g, o, log: log).runPass(dryRun: true)
        #expect(r.actions.map(\.line) == ["create in outlook: google [2026-11-10 09:00Z] 'Lab'"])
        #expect(await o.writes.isEmpty)
        #expect(log.lines.isEmpty)
    }

    @Test func concurrentPassesRunOnce() async {
        let g = FakeCalendar(.google, [ev(.google, "g1", "Lab", 9)])
        let o = FakeCalendar(.outlook, [])
        await g.setListDelay(.milliseconds(200))
        let log = LogCollector()
        let gate = PassGate()
        let e1 = SyncEngine(google: g, outlook: o, gate: gate, settings: SyncSettings(),
                            log: { log.append($0) }, now: { now })
        let e2 = SyncEngine(google: g, outlook: o, gate: gate, settings: SyncSettings(),
                            log: { log.append($0) }, now: { now })
        async let r1 = e1.runPass()
        async let r2 = e2.runPass()
        let outcomes = await [r1.outcome, r2.outcome]
        let skipped = outcomes.filter { if case .alreadyRunning = $0 { return true } else { return false } }
        #expect(skipped.count == 1)
        #expect(await g.listCalls == 1)
        #expect(await o.writes == ["create google:g1"])

        // The gate opens again once the pass is done.
        await g.setListDelay(nil)
        let r3 = await e1.runPass()
        #expect(r3.outcome.isError == false)
        if case .alreadyRunning = r3.outcome { Issue.record("gate stayed closed") }
    }

    @Test func dryRunIgnoresGate() async {
        let g = FakeCalendar(.google, [ev(.google, "g1", "Lab", 9)])
        let o = FakeCalendar(.outlook, [])
        await g.setListDelay(.milliseconds(200))
        let log = LogCollector()
        let e = engine(g, o, log: log)
        async let real = e.runPass()
        try? await Task.sleep(for: .milliseconds(50))
        let dry = await e.runPass(dryRun: true)
        _ = await real
        #expect(dry.actions.count == 1)
        if case .alreadyRunning = dry.outcome { Issue.record("dry run was blocked") }
    }

    @Test func transientIsQuietUnlessVerbose() async {
        for verbose in [false, true] {
            let g = FakeCalendar(.google)
            await g.setListError(URLError(.timedOut))
            let log = LogCollector()
            let r = await engine(g, FakeCalendar(.outlook), log: log, verbose: verbose).runPass()
            guard case .transientFailure = r.outcome else { Issue.record("expected transient"); return }
            #expect(r.outcome.isError == false)
            #expect(log.lines.count == (verbose ? 1 : 0))
        }
    }

    @Test func signInRequired() async {
        let g = FakeCalendar(.google)
        await g.setListError(SyncError.signInRequired(account: "Google"))
        let r = await engine(g, FakeCalendar(.outlook), log: LogCollector()).runPass()
        guard case .signInRequired(let account) = r.outcome else { Issue.record("expected sign-in"); return }
        #expect(account == "Google")
    }

    @Test func classification() {
        #expect(isTransient(SyncError.http(status: 429, message: "")))
        #expect(isTransient(SyncError.http(status: 502, message: "")))
        #expect(!isTransient(SyncError.http(status: 403, message: "")))
        #expect(!isTransient(SyncError.http(status: 400, message: "")))
        #expect(isTransient(URLError(.notConnectedToInternet)))
        #expect(!isTransient(SyncError.signInRequired(account: "Google")))
    }

    @Test func listsAndDeletesCopies() async throws {
        let g = FakeCalendar(.google, [ev(.google, "g1", "Lab", 9), ev(.google, "c1", "X", 9, mark: "outlook:o1")])
        let o = FakeCalendar(.outlook, [ev(.outlook, "c2", "Lab", 9, mark: "google:g1")])
        let e = engine(g, o, log: LogCollector())
        let copies = try await e.listCopies()
        #expect(copies.map(\.event.id) == ["c1", "c2"])
        #expect(try await e.deleteCopies(copies) == 2)
        #expect(await g.writes == ["delete c1"])
        #expect(await o.writes == ["delete c2"])
    }
}

@Suite struct AuthTests {
    @Test func pkceMatchesReference() {
        #expect(PKCE(verifier: "dBjftJeZ4CVP-mB92K1uhbjmgfkjzs9Tx0cnJ6U8bKE").challenge
                == "v-S_RNv8BB9RWy_0HD_EN6-g1xASkAUx_8PEz8YQBto")
    }

    @Test func googleConfig() throws {
        let c = try OAuthConfig.google(clientID: "123-abc.apps.googleusercontent.com")
        #expect(c.callbackScheme == "com.googleusercontent.apps.123-abc")
        #expect(c.redirectURI == "com.googleusercontent.apps.123-abc:/oauthredirect")
        #expect(throws: SyncError.self) { try OAuthConfig.google(clientID: "nope") }
    }

    @Test func microsoftConfig() throws {
        let c = try OAuthConfig.microsoft(clientID: "00000000-0000-0000-0000-000000000001", tenantID: "tid",
                                          bundleID: "com.example.calsync")
        #expect(c.redirectURI == "msauth.com.example.calsync://auth")
        #expect(c.tokenURL.absoluteString == "https://login.microsoftonline.com/tid/oauth2/v2.0/token")
        #expect(c.scopes.contains("offline_access") && c.scopes.contains("Calendars.ReadWrite"))
    }

    @Test func authorizeURL() throws {
        let auth = AccountAuth(config: try .google(clientID: "123-abc.apps.googleusercontent.com"), storeKey: "g",
                               store: InMemoryTokenStore(), transport: FakeTransport { _ in (500, "") })
        let pkce = PKCE(verifier: "dBjftJeZ4CVP-mB92K1uhbjmgfkjzs9Tx0cnJ6U8bKE")
        let req = URLRequest(url: auth.authorizeURL(pkce: pkce, state: "s1"))
        #expect(queryValue(req, "code_challenge") == pkce.challenge)
        #expect(queryValue(req, "code_challenge_method") == "S256")
        #expect(queryValue(req, "access_type") == "offline")
        #expect(queryValue(req, "state") == "s1")
        #expect(queryValue(req, "scope")!.contains("https://www.googleapis.com/auth/calendar.events"))
    }

    @Test func signInExchangesCodeAndStores() async throws {
        let idToken = "x.eyJlbWFpbCI6ICJtZUBleGFtcGxlLmNvbSJ9.y"
        let transport = FakeTransport { _ in
            (200, #"{"access_token": "at1", "refresh_token": "rt1", "expires_in": 3599, "id_token": "\#(idToken)"}"#)
        }
        let store = InMemoryTokenStore()
        let auth = AccountAuth(config: try .google(clientID: "123-abc.apps.googleusercontent.com"), storeKey: "g",
                               store: store, transport: transport, now: { now })
        let tokens = try await auth.signIn { url, scheme in
            #expect(scheme == "com.googleusercontent.apps.123-abc")
            let state = URLComponents(url: url, resolvingAgainstBaseURL: false)!.queryItems!.first { $0.name == "state" }!.value!
            return URL(string: "com.googleusercontent.apps.123-abc:/oauthredirect?code=abc&state=\(state)")!
        }
        #expect(tokens.account == "me@example.com")
        #expect(try store.load("g")?.refreshToken == "rt1")
        let fields = formFields(transport.requests[0])
        #expect(fields["grant_type"] == "authorization_code")
        #expect(fields["code"] == "abc")
        #expect(fields["code_verifier"] != nil)
        #expect(try await auth.accessToken() == "at1")
        #expect(transport.requests.count == 1)
    }

    @Test func refreshRotatesToken() async throws {
        let transport = FakeTransport { _ in (200, #"{"access_token": "at2", "refresh_token": "rt2", "expires_in": 3600}"#) }
        let store = InMemoryTokenStore(["m": TokenSet(refreshToken: "rt1", accessToken: "at1",
                                                     expiresAt: now.addingTimeInterval(60))])
        let auth = AccountAuth(config: try .microsoft(clientID: "00000000-0000-0000-0000-000000000001",
                                                      tenantID: "t", bundleID: "b"),
                               storeKey: "m", store: store, transport: transport, now: { now })
        #expect(try await auth.accessToken() == "at2")
        let fields = formFields(transport.requests[0])
        #expect(fields["grant_type"] == "refresh_token")
        #expect(fields["refresh_token"] == "rt1")
        #expect(fields["scope"]?.contains("offline_access") == true)
        #expect(try store.load("m")?.refreshToken == "rt2")
    }

    @Test func revokedTokenNeedsSignIn() async throws {
        let transport = FakeTransport { _ in (400, #"{"error": "invalid_grant"}"#) }
        let store = InMemoryTokenStore(["g": TokenSet(refreshToken: "rt1")])
        let auth = AccountAuth(config: try .google(clientID: "123-abc.apps.googleusercontent.com"), storeKey: "g",
                               store: store, transport: transport)
        await #expect(throws: SyncError.self) { try await auth.accessToken() }
        do {
            _ = try await auth.accessToken()
        } catch SyncError.signInRequired(let account) {
            #expect(account == "Google")
        }
    }

    @Test func retriesOnceOn401() async throws {
        let transport = FakeTransport { req in
            if req.url!.host == "oauth2.googleapis.com" { return (200, #"{"access_token": "fresh", "expires_in": 3600}"#) }
            return req.value(forHTTPHeaderField: "Authorization") == "Bearer fresh"
                ? (200, #"{"items": []}"#) : (401, "")
        }
        let g = GoogleCalendar(auth: signedInAuth(transport: transport), transport: transport)
        #expect(try await g.list(from: now, to: now).isEmpty)
        #expect(transport.requests.count == 3)
    }
}
