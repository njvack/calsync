import Foundation
@testable import CalsyncCore

/// Records requests and answers them from a handler.
final class FakeTransport: HTTPTransport, @unchecked Sendable {
    typealias Handler = @Sendable (URLRequest) throws -> (Int, String)
    private let lock = NSLock()
    private var _requests: [URLRequest] = []
    let handler: Handler

    init(_ handler: @escaping Handler) {
        self.handler = handler
    }

    var requests: [URLRequest] { lock.withLock { _requests } }

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        lock.withLock { _requests.append(request) }
        let (status, body) = try handler(request)
        let resp = HTTPURLResponse(url: request.url!, statusCode: status, httpVersion: nil, headerFields: nil)!
        return (Data(body.utf8), resp)
    }
}

func queryValue(_ req: URLRequest, _ name: String) -> String? {
    URLComponents(url: req.url!, resolvingAgainstBaseURL: false)?.queryItems?.first { $0.name == name }?.value
}

func bodyJSON(_ req: URLRequest) -> NSDictionary? {
    guard let data = req.httpBody else { return nil }
    return try? JSONSerialization.jsonObject(with: data) as? NSDictionary
}

func formFields(_ req: URLRequest) -> [String: String] {
    let s = String(decoding: req.httpBody ?? Data(), as: UTF8.self)
    var out: [String: String] = [:]
    for pair in s.split(separator: "&") {
        let kv = pair.split(separator: "=", maxSplits: 1).map { String($0).removingPercentEncoding ?? "" }
        out[kv[0]] = kv.count > 1 ? kv[1] : ""
    }
    return out
}

/// An auth whose access token is always valid.
func signedInAuth(_ name: String = "Google", transport: HTTPTransport) -> AccountAuth {
    let store = InMemoryTokenStore(["acct": TokenSet(refreshToken: "rt", accessToken: "at",
                                                      expiresAt: .distantFuture)])
    let config = name == "Google"
        ? try! OAuthConfig.google(clientID: "123-abc.apps.googleusercontent.com")
        : try! OAuthConfig.microsoft(clientID: "00000000-0000-0000-0000-000000000001", tenantID: "t",
                                      bundleID: "com.example.calsync")
    return AccountAuth(config: config, storeKey: "acct", store: store, transport: transport)
}

/// An in-memory calendar that records writes.
actor FakeCalendar: CalendarProvider {
    nonisolated let side: Side
    var events: [Event]
    var writes: [String] = []
    var listError: Error?
    var writeError: Error?
    var listCalls = 0
    var listDelay: Duration?

    init(_ side: Side, _ events: [Event] = []) {
        self.side = side
        self.events = events
    }

    func setListError(_ e: Error?) { listError = e }
    func setWriteError(_ e: Error?) { writeError = e }
    func setListDelay(_ d: Duration?) { listDelay = d }

    func list(from start: Date, to end: Date) async throws -> [Event] {
        listCalls += 1
        if let listDelay { try await Task.sleep(for: listDelay) }
        if let listError { throw listError }
        return events
    }

    func create(from source: Event, settings: SyncSettings) async throws {
        if let writeError { throw writeError }
        writes.append("create \(source.key)")
    }

    func update(_ copy: Event, from source: Event, settings: SyncSettings) async throws {
        if let writeError { throw writeError }
        writes.append("update \(copy.id)")
    }

    func delete(_ copy: Event) async throws {
        if let writeError { throw writeError }
        writes.append("delete \(copy.id)")
    }
}

final class LogCollector: @unchecked Sendable {
    private let lock = NSLock()
    private var _lines: [String] = []
    var lines: [String] { lock.withLock { _lines } }
    func append(_ s: String) { lock.withLock { _lines.append(s) } }
}
