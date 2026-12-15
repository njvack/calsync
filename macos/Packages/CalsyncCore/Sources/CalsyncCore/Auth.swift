import CryptoKit
import Foundation
import Security

// MARK: - Provider configuration

/// How to talk to one OAuth provider.
public struct OAuthConfig: Sendable {
    public var name: String              // "Google" or "Microsoft", for messages
    public var authorizeURL: URL
    public var tokenURL: URL
    public var clientID: String
    public var redirectURI: String
    public var callbackScheme: String
    public var scopes: [String]
    public var extraAuthorizeParams: [(String, String)]

    /// Google with an iOS-type OAuth client. Its redirect uses the reversed
    /// client ID as the URL scheme, and it has no client secret.
    public static func google(clientID: String) throws -> OAuthConfig {
        let suffix = ".apps.googleusercontent.com"
        guard clientID.hasSuffix(suffix), clientID.count > suffix.count else {
            throw SyncError.notConfigured("Google client ID should end in \(suffix).")
        }
        let scheme = "com.googleusercontent.apps." + clientID.dropLast(suffix.count)
        return OAuthConfig(
            name: "Google",
            authorizeURL: URL(string: "https://accounts.google.com/o/oauth2/v2/auth")!,
            tokenURL: URL(string: "https://oauth2.googleapis.com/token")!,
            clientID: clientID,
            redirectURI: "\(scheme):/oauthredirect",
            callbackScheme: scheme,
            scopes: ["openid", "email", "https://www.googleapis.com/auth/calendar.events"],
            extraAuthorizeParams: [("access_type", "offline"), ("prompt", "consent")]
        )
    }

    /// Microsoft identity platform v2 with a public client and a custom-scheme
    /// redirect registered under "Mobile and desktop applications".
    public static func microsoft(clientID: String, tenantID: String, bundleID: String) throws -> OAuthConfig {
        guard UUID(uuidString: clientID) != nil else {
            throw SyncError.notConfigured("Microsoft client ID should be a GUID.")
        }
        let tenant = tenantID.trimmingCharacters(in: .whitespaces)
        guard !tenant.isEmpty else { throw SyncError.notConfigured("Microsoft tenant ID is missing.") }
        let scheme = "msauth.\(bundleID)"
        let base = "https://login.microsoftonline.com/\(tenant)/oauth2/v2.0"
        return OAuthConfig(
            name: "Microsoft",
            authorizeURL: URL(string: "\(base)/authorize")!,
            tokenURL: URL(string: "\(base)/token")!,
            clientID: clientID,
            redirectURI: "\(scheme)://auth",
            callbackScheme: scheme,
            scopes: ["openid", "profile", "email", "offline_access", "Calendars.ReadWrite", "User.Read"],
            extraAuthorizeParams: [("prompt", "select_account")]
        )
    }
}

// MARK: - Token storage

public struct TokenSet: Codable, Sendable, Hashable {
    public var refreshToken: String
    public var accessToken: String?
    public var expiresAt: Date?
    /// The signed-in account's email, for display.
    public var account: String?

    public init(refreshToken: String, accessToken: String? = nil, expiresAt: Date? = nil, account: String? = nil) {
        self.refreshToken = refreshToken
        self.accessToken = accessToken
        self.expiresAt = expiresAt
        self.account = account
    }
}

public protocol TokenStore: Sendable {
    func load(_ key: String) throws -> TokenSet?
    func save(_ tokens: TokenSet, for key: String) throws
    func delete(_ key: String) throws
}

/// One generic-password Keychain item per account, holding JSON.
///
/// Items live in the data protection keychain (the iOS-style one), where
/// access is granted by the app's keychain access group rather than by a
/// per-item list of signed binaries, so rebuilding the app never triggers a
/// Keychain password prompt. Items stay on this Mac; they aren't synced
/// through iCloud Keychain, so each computer signs in on its own.
///
/// Builds without the keychain-access-groups entitlement (unsigned, or no
/// team) can't use the data protection keychain, so they fall back to the
/// legacy file-based keychain. Items an older build left in the legacy
/// keychain are moved over the first time they're read.
public struct KeychainTokenStore: TokenStore {
    let service: String

    public init(service: String) {
        self.service = service
    }

    private func query(_ key: String, modern: Bool) -> [String: Any] {
        var q: [String: Any] = [kSecClass as String: kSecClassGenericPassword,
                                kSecAttrService as String: service,
                                kSecAttrAccount as String: key]
        if modern { q[kSecUseDataProtectionKeychain as String] = true }
        return q
    }

    /// The build lacks the entitlement the data protection keychain needs.
    private static func missingEntitlement(_ status: OSStatus) -> Bool {
        status == errSecMissingEntitlement
    }

    private func read(_ key: String, modern: Bool) throws -> (Data?, OSStatus) {
        var q = query(key, modern: modern)
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var out: CFTypeRef?
        let status = SecItemCopyMatching(q as CFDictionary, &out)
        if status == errSecItemNotFound || (modern && Self.missingEntitlement(status)) { return (nil, status) }
        guard status == errSecSuccess, let data = out as? Data else {
            throw SyncError.notConfigured("Keychain read failed (\(status)).")
        }
        return (data, status)
    }

    /// Reads a legacy item along with a persistent reference to exactly that
    /// item. A query without kSecUseDataProtectionKeychain can also match
    /// items in the data protection keychain, so deleting by query would
    /// take the migrated copy with it.
    private func readLegacy(_ key: String) -> (data: Data, ref: Data)? {
        var q = query(key, modern: false)
        q[kSecReturnData as String] = true
        q[kSecReturnPersistentRef as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var out: CFTypeRef?
        guard SecItemCopyMatching(q as CFDictionary, &out) == errSecSuccess,
              let dict = out as? [String: Any],
              let data = dict[kSecValueData as String] as? Data,
              let ref = dict[kSecValuePersistentRef as String] as? Data else { return nil }
        return (data, ref)
    }

    public func load(_ key: String) throws -> TokenSet? {
        let (modernData, modernStatus) = try read(key, modern: true)
        if let modernData { return try JSONDecoder().decode(TokenSet.self, from: modernData) }

        // A legacy item this build can't read (for example, made by an
        // unsigned build and access denied) just means signing in again.
        guard let legacy = readLegacy(key) else { return nil }
        let tokens = try JSONDecoder().decode(TokenSet.self, from: legacy.data)
        if !Self.missingEntitlement(modernStatus) {
            // Move it so later reads don't touch the legacy keychain.
            try write(legacy.data, key, modern: true)
            _ = SecItemDelete([kSecValuePersistentRef as String: legacy.ref] as CFDictionary)
        }
        return tokens
    }

    @discardableResult
    private func write(_ data: Data, _ key: String, modern: Bool) throws -> OSStatus {
        let update = [kSecValueData as String: data]
        var status = SecItemUpdate(query(key, modern: modern) as CFDictionary, update as CFDictionary)
        if status == errSecItemNotFound {
            var add = query(key, modern: modern)
            add[kSecValueData as String] = data
            add[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
            status = SecItemAdd(add as CFDictionary, nil)
        }
        if modern && Self.missingEntitlement(status) { return status }
        guard status == errSecSuccess else {
            throw SyncError.notConfigured("Keychain write failed (\(status)).")
        }
        return status
    }

    public func save(_ tokens: TokenSet, for key: String) throws {
        let data = try JSONEncoder().encode(tokens)
        if Self.missingEntitlement(try write(data, key, modern: true)) {
            try write(data, key, modern: false)
        }
    }

    public func delete(_ key: String) throws {
        for modern in [true, false] {
            let status = SecItemDelete(query(key, modern: modern) as CFDictionary)
            guard status == errSecSuccess || status == errSecItemNotFound
                || (modern && Self.missingEntitlement(status)) else {
                throw SyncError.notConfigured("Keychain delete failed (\(status)).")
            }
        }
    }
}

/// For tests and previews.
public final class InMemoryTokenStore: TokenStore, @unchecked Sendable {
    private var items: [String: TokenSet] = [:]
    private let lock = NSLock()

    public init(_ items: [String: TokenSet] = [:]) {
        self.items = items
    }

    public func load(_ key: String) throws -> TokenSet? {
        lock.withLock { items[key] }
    }

    public func save(_ tokens: TokenSet, for key: String) throws {
        lock.withLock { items[key] = tokens }
    }

    public func delete(_ key: String) throws {
        _ = lock.withLock { items.removeValue(forKey: key) }
    }
}

// MARK: - PKCE

public struct PKCE: Sendable {
    public let verifier: String
    public let challenge: String

    public init(verifier: String) {
        self.verifier = verifier
        challenge = base64URL(Data(SHA256.hash(data: Data(verifier.utf8))))
    }

    public static func random() -> PKCE {
        PKCE(verifier: randomURLSafeString(byteCount: 32))
    }
}

func base64URL(_ data: Data) -> String {
    data.base64EncodedString()
        .replacingOccurrences(of: "+", with: "-")
        .replacingOccurrences(of: "/", with: "_")
        .replacingOccurrences(of: "=", with: "")
}

func randomURLSafeString(byteCount: Int) -> String {
    var bytes = [UInt8](repeating: 0, count: byteCount)
    _ = SecRandomCopyBytes(kSecRandomDefault, byteCount, &bytes)
    return base64URL(Data(bytes))
}

/// Reads the `email` (Google) or `preferred_username` (Microsoft) claim from
/// an ID token without verifying it. It's only used as a display label.
func accountFromIDToken(_ idToken: String?) -> String? {
    guard let idToken else { return nil }
    let parts = idToken.split(separator: ".")
    guard parts.count >= 2 else { return nil }
    var b64 = parts[1].replacingOccurrences(of: "-", with: "+").replacingOccurrences(of: "_", with: "/")
    while b64.count % 4 != 0 { b64 += "=" }
    guard let data = Data(base64Encoded: b64),
          let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any]
    else { return nil }
    return (obj["email"] as? String) ?? (obj["preferred_username"] as? String)
}

// MARK: - Account auth

/// Opens the provider's sign-in page and returns the callback URL. The app
/// implements this with ASWebAuthenticationSession.
public typealias WebAuthenticator = @Sendable (_ url: URL, _ callbackScheme: String) async throws -> URL

/// Sign-in and token refresh for one account. Holds no state of its own; the
/// token store is the source of truth.
public struct AccountAuth: Sendable {
    public let config: OAuthConfig
    public let storeKey: String
    let store: TokenStore
    let transport: HTTPTransport
    let now: @Sendable () -> Date

    public init(config: OAuthConfig, storeKey: String, store: TokenStore,
                transport: HTTPTransport, now: @escaping @Sendable () -> Date = { Date() }) {
        self.config = config
        self.storeKey = storeKey
        self.store = store
        self.transport = transport
        self.now = now
    }

    public func authorizeURL(pkce: PKCE, state: String) -> URL {
        var q: [(String, String)] = [
            ("client_id", config.clientID),
            ("redirect_uri", config.redirectURI),
            ("response_type", "code"),
            ("scope", config.scopes.joined(separator: " ")),
            ("code_challenge", pkce.challenge),
            ("code_challenge_method", "S256"),
            ("state", state),
        ]
        q += config.extraAuthorizeParams
        return makeURL(config.authorizeURL.absoluteString, query: q)
    }

    /// Runs the whole browser sign-in and stores the tokens.
    @discardableResult
    public func signIn(using authenticate: WebAuthenticator) async throws -> TokenSet {
        let pkce = PKCE.random()
        let state = randomURLSafeString(byteCount: 16)
        let callback = try await authenticate(authorizeURL(pkce: pkce, state: state), config.callbackScheme)
        let items = URLComponents(url: callback, resolvingAgainstBaseURL: false)?.queryItems ?? []
        func item(_ name: String) -> String? { items.first { $0.name == name }?.value }
        if let error = item("error") {
            throw SyncError.notConfigured("\(config.name) sign-in failed: \(error) \(item("error_description") ?? "")")
        }
        guard item("state") == state else {
            throw SyncError.badResponse("\(config.name) sign-in returned an unexpected state.")
        }
        guard let code = item("code") else {
            throw SyncError.badResponse("\(config.name) sign-in returned no code.")
        }
        return try await exchange(code: code, pkce: pkce)
    }

    /// Exchanges an authorization code for tokens and stores them.
    @discardableResult
    public func exchange(code: String, pkce: PKCE) async throws -> TokenSet {
        let resp = try await tokenRequest([
            ("grant_type", "authorization_code"),
            ("client_id", config.clientID),
            ("code", code),
            ("redirect_uri", config.redirectURI),
            ("code_verifier", pkce.verifier),
        ])
        guard let refresh = resp["refresh_token"] as? String else {
            throw SyncError.badResponse("\(config.name) didn't return a refresh token.")
        }
        let tokens = TokenSet(
            refreshToken: refresh,
            accessToken: resp["access_token"] as? String,
            expiresAt: expiry(resp),
            account: accountFromIDToken(resp["id_token"] as? String)
        )
        try store.save(tokens, for: storeKey)
        return tokens
    }

    public func signOut() throws {
        try store.delete(storeKey)
    }

    public func currentTokens() throws -> TokenSet? {
        try store.load(storeKey)
    }

    /// A valid access token, refreshed if it has under 2 minutes left.
    public func accessToken(forceRefresh: Bool = false) async throws -> String {
        guard var tokens = try store.load(storeKey) else {
            throw SyncError.signInRequired(account: config.name)
        }
        if !forceRefresh, let token = tokens.accessToken, let exp = tokens.expiresAt,
           exp.timeIntervalSince(now()) > 120 {
            return token
        }
        var fields: [(String, String)] = [
            ("grant_type", "refresh_token"),
            ("client_id", config.clientID),
            ("refresh_token", tokens.refreshToken),
        ]
        if config.name == "Microsoft" {
            fields.append(("scope", config.scopes.joined(separator: " ")))
        }
        let resp: [String: Any]
        do {
            resp = try await tokenRequest(fields)
        } catch SyncError.http(let status, let message) where status == 400 || status == 401 {
            // invalid_grant: the refresh token was revoked or expired.
            if message.contains("invalid_grant") || status == 401 {
                throw SyncError.signInRequired(account: config.name)
            }
            throw SyncError.http(status: status, message: message)
        }
        guard let access = resp["access_token"] as? String else {
            throw SyncError.badResponse("\(config.name) token refresh returned no access token.")
        }
        tokens.accessToken = access
        tokens.expiresAt = expiry(resp)
        if let rotated = resp["refresh_token"] as? String {
            tokens.refreshToken = rotated  // Microsoft rotates refresh tokens.
        }
        try store.save(tokens, for: storeKey)
        return access
    }

    private func expiry(_ resp: [String: Any]) -> Date {
        let seconds = (resp["expires_in"] as? Double) ?? (resp["expires_in"] as? Int).map(Double.init) ?? 3600
        return now().addingTimeInterval(seconds)
    }

    private func tokenRequest(_ fields: [(String, String)]) async throws -> [String: Any] {
        var req = URLRequest(url: config.tokenURL)
        req.httpMethod = "POST"
        req.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        req.httpBody = formBody(fields)
        let (data, resp) = try await transport.send(req)
        if resp.statusCode >= 400 {
            let text = String(decoding: data.prefix(500), as: UTF8.self)
            throw SyncError.http(status: resp.statusCode,
                                 message: "\(config.name) token request: \(resp.statusCode) \(text)")
        }
        return try jsonObject(data)
    }
}
