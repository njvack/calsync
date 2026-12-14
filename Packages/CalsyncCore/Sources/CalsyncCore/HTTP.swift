import Foundation

/// Sends HTTP requests. The real one wraps URLSession; tests use a fake.
public protocol HTTPTransport: Sendable {
    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse)
}

public struct URLSessionTransport: HTTPTransport {
    let session: URLSession

    /// calsync.py used a 10 s connect and 60 s read timeout. URLSession has no
    /// separate connect timeout, so this uses 60 s between bytes and caps the
    /// whole request at 2 minutes.
    public init() {
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 60
        config.timeoutIntervalForResource = 120
        config.waitsForConnectivity = false
        config.requestCachePolicy = .reloadIgnoringLocalCacheData
        session = URLSession(configuration: config)
    }

    public func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else { throw URLError(.badServerResponse) }
        return (data, http)
    }
}

/// Errors from a sync pass, classified the way calsync.py classifies them.
public enum SyncError: Error, Sendable, CustomStringConvertible {
    /// An API returned an error status.
    case http(status: Int, message: String)
    /// The account isn't signed in, or its refresh token was rejected.
    case signInRequired(account: String)
    /// Settings are missing or invalid (for example, no client ID).
    case notConfigured(String)
    /// A response didn't have the shape we expected.
    case badResponse(String)

    public var description: String {
        switch self {
        case .http(_, let message): return message
        case .signInRequired(let account): return "\(account) sign-in expired or missing; sign in again in Settings."
        case .notConfigured(let message): return message
        case .badResponse(let message): return message
        }
    }
}

/// Network failures (timeouts, connection errors, HTTP 429/5xx) are transient:
/// they're silent by default and the next pass catches up.
public func isTransient(_ error: Error) -> Bool {
    if let e = error as? SyncError, case .http(let status, _) = e {
        return status == 429 || status >= 500
    }
    if let e = error as? URLError {
        return e.code != .cancelled && e.code != .userAuthenticationRequired
    }
    return false
}

/// The type name and message, like calsync.py's `{type(e).__name__}: {e}`.
public func errorSummary(_ error: Error) -> String {
    switch error {
    case let e as SyncError:
        switch e {
        case .http: return "ApiError: \(e)"
        case .signInRequired: return "SignInRequired: \(e)"
        case .notConfigured: return "NotConfigured: \(e)"
        case .badResponse: return "BadResponse: \(e)"
        }
    case let e as URLError:
        return "URLError: \(e.localizedDescription) (\(e.code.rawValue))"
    default:
        return "\(type(of: error)): \(error.localizedDescription)"
    }
}

// MARK: - Helpers

func makeURL(_ base: String, query: [(String, String)] = []) -> URL {
    var comps = URLComponents(string: base)!
    if !query.isEmpty {
        comps.queryItems = query.map { URLQueryItem(name: $0.0, value: $0.1) }
        // URLComponents leaves "+" alone, but servers read it as a space.
        comps.percentEncodedQuery = comps.percentEncodedQuery?.replacingOccurrences(of: "+", with: "%2B")
    }
    return comps.url!
}

func jsonObject(_ data: Data) throws -> [String: Any] {
    guard let obj = try JSONSerialization.jsonObject(with: data) as? [String: Any] else {
        throw SyncError.badResponse("Expected a JSON object")
    }
    return obj
}

func jsonData(_ obj: [String: Any]) throws -> Data {
    try JSONSerialization.data(withJSONObject: obj, options: [.sortedKeys])
}

/// Form-encodes a token request body.
func formBody(_ fields: [(String, String)]) -> Data {
    var allowed = CharacterSet.alphanumerics
    allowed.insert(charactersIn: "-._~")
    let s = fields.map { k, v in
        "\(k.addingPercentEncoding(withAllowedCharacters: allowed)!)=\(v.addingPercentEncoding(withAllowedCharacters: allowed)!)"
    }.joined(separator: "&")
    return Data(s.utf8)
}

/// Sends an authorized request, retrying once with a fresh token on 401, and
/// throws `SyncError.http` for any status not in `okStatuses` or below 400.
func authorizedRequest(
    transport: HTTPTransport, auth: AccountAuth, label: String,
    method: String, url: URL, body: Data? = nil,
    headers: [String: String] = [:], allowedErrors: Set<Int> = []
) async throws -> Data {
    var forceRefresh = false
    while true {
        let token = try await auth.accessToken(forceRefresh: forceRefresh)
        var req = URLRequest(url: url)
        req.httpMethod = method
        req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        for (k, v) in headers { req.setValue(v, forHTTPHeaderField: k) }
        if let body {
            req.httpBody = body
            req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        }
        let (data, resp) = try await transport.send(req)
        if resp.statusCode == 401 && !forceRefresh {
            forceRefresh = true
            continue
        }
        if resp.statusCode >= 400 && !allowedErrors.contains(resp.statusCode) {
            let text = String(decoding: data.prefix(500), as: UTF8.self)
            throw SyncError.http(status: resp.statusCode,
                                 message: "\(label) \(method) \(url.absoluteString): \(resp.statusCode) \(text)")
        }
        return data
    }
}
