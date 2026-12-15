import AppKit
import AuthenticationServices
import CalsyncCore
import Foundation
import Observation
import ServiceManagement

enum Account: String, CaseIterable, Identifiable {
    case google = "Google"
    case microsoft = "Microsoft"
    var id: String { rawValue }
    /// The name the menu uses.
    var serviceName: String { self == .google ? "Google Calendar" : "Office 365" }
}

/// App state and the sync schedule. Replaces calsync.py's commands and the
/// launchd job.
@Observable
final class AppModel {
    let settings = AppSettings()
    let log = FileLog()

    private(set) var isSyncing = false
    private(set) var lastSuccess: Date?
    /// The last non-transient error, cleared by the next successful pass.
    private(set) var lastError: String?
    /// Set when another computer held the lease on the last pass.
    private(set) var otherSyncer: String?
    private(set) var accounts: [Account: String] = [:]   // account -> email
    private(set) var launchAtLoginStatus: SMAppService.Status = SMAppService.mainApp.status
    /// Set by the menu's Remove All Copies item; the copies window asks to
    /// confirm once it has counted them.
    var removeAllRequested = false

    @ObservationIgnored private let transport = URLSessionTransport()
    @ObservationIgnored private let tokenStore = KeychainTokenStore(service: Bundle.main.bundleIdentifier ?? "calsync")
    @ObservationIgnored private let webAuth = WebAuth()
    /// Shared by every engine, so only one pass runs at a time.
    @ObservationIgnored private let passGate = PassGate()
    @ObservationIgnored private var timerTask: Task<Void, Never>?
    @ObservationIgnored private var wakeObserver: NSObjectProtocol?
    @ObservationIgnored private var sleepObserver: NSObjectProtocol?

    /// Identifies this computer in the shared lease.
    @ObservationIgnored private lazy var leaseOwner: LeaseOwner = {
        let d = UserDefaults.standard
        let id = d.string(forKey: "machineID") ?? {
            let new = UUID().uuidString
            d.set(new, forKey: "machineID")
            return new
        }()
        return LeaseOwner(id: id, name: Host.current().localizedName ?? "another Mac")
    }()

    static let interval: Duration = .seconds(90)

    init() {
        refreshAccounts()
    }

    // MARK: - Status

    var hasError: Bool { lastError != nil }

    /// Badge the menu bar icon: an error, or an account to sign in to.
    var needsAttention: Bool { hasError || !isSignedIn }

    var isSignedIn: Bool { Account.allCases.allSatisfy { accounts[$0] != nil } }

    var statusLine: String {
        if isSyncing { return "Syncing…" }
        if let lastError { return lastError }
        if let otherSyncer { return "\(otherSyncer) is syncing" }
        if !isSignedIn { return "Sign in to both calendars to sync" }
        if let lastSuccess {
            return "Synced at \(lastSuccess.formatted(date: .omitted, time: .shortened))"
        }
        return settings.syncAutomatically ? "Waiting for first sync" : "Automatic sync is off"
    }

    // MARK: - Schedule

    /// A pass now, every 90 seconds after, and one shortly after waking.
    func start() {
        guard timerTask == nil else { return }
        timerTask = Task { [weak self] in
            while !Task.isCancelled {
                await self?.runScheduledPass()
                try? await Task.sleep(for: Self.interval)
            }
        }
        wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification, object: nil, queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                // Give the network a moment to come back.
                try? await Task.sleep(for: .seconds(5))
                await self?.runScheduledPass()
            }
        }
        sleepObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.willSleepNotification, object: nil, queue: .main
        ) { [weak self] _ in
            // Hand the lease to another computer instead of making it wait.
            Task { @MainActor in
                guard let engine = try? self?.makeEngine() else { return }
                await engine.releaseLease()
            }
        }
    }

    private func runScheduledPass() async {
        guard settings.syncAutomatically else { return }
        await syncNow()
    }

    // MARK: - Sync

    private func auth(_ account: Account) throws -> AccountAuth {
        let config = account == .google ? try settings.googleConfig() : try settings.microsoftConfig()
        return AccountAuth(config: config, storeKey: account.rawValue.lowercased(), store: tokenStore,
                           transport: transport)
    }

    private func makeEngine() throws -> SyncEngine {
        if let problem = settings.syncSettingsProblem { throw SyncError.notConfigured(problem) }
        let sync = settings.syncSettings
        let google = GoogleCalendar(auth: try auth(.google), transport: transport, calendarID: sync.googleCalendarID)
        let outlook = GraphCalendar(auth: try auth(.microsoft), transport: transport)
        let lease = GoogleCalendarLease(auth: try auth(.google), transport: transport,
                                        calendarID: sync.googleCalendarID, owner: leaseOwner)
        let log = self.log
        return SyncEngine(google: google, outlook: outlook, lease: lease, gate: passGate, settings: sync,
                          verbose: settings.logNetworkFailures, log: { log.write($0) })
    }

    /// One pass. Skipped if one is already running.
    func syncNow() async {
        guard !isSyncing else { return }
        guard isSignedIn else { return }
        isSyncing = true
        defer { isSyncing = false }
        let engine: SyncEngine
        do {
            engine = try makeEngine()
        } catch {
            record(error)
            return
        }
        let result = await engine.runPass()
        switch result.outcome {
        case .success:
            lastSuccess = Date()
            lastError = nil
            otherSyncer = nil
        case .skipped(let holder):
            otherSyncer = holder
            lastError = nil
        case .transientFailure, .alreadyRunning:
            break  // Quiet; the next pass catches up.
        case .signInRequired(let account):
            lastError = "\(account) sign-in expired"
            refreshAccounts()
        case .failure(let message):
            lastError = message
        }
    }

    private func record(_ error: Error) {
        let message = (error as? SyncError)?.description ?? error.localizedDescription
        if lastError != message { log.write("error: \(message)") }
        lastError = message
    }

    /// A dry run: the actions a pass would take right now.
    func preview() async -> Result<PassResult, Error> {
        do {
            let engine = try makeEngine()
            let result = await engine.runPass(dryRun: true)
            switch result.outcome {
            case .success, .skipped, .alreadyRunning: return .success(result)
            case .transientFailure(let m), .failure(let m): return .failure(SyncError.badResponse(m))
            case .signInRequired(let a): return .failure(SyncError.signInRequired(account: a))
            }
        } catch {
            return .failure(error)
        }
    }

    func listCopies() async throws -> [OurCopy] {
        try await makeEngine().listCopies()
    }

    func deleteCopies(_ copies: [OurCopy]) async throws -> Int {
        try await makeEngine().deleteCopies(copies)
    }

    // MARK: - Accounts

    func refreshAccounts() {
        var out: [Account: String] = [:]
        for a in Account.allCases {
            do {
                if let tokens = try tokenStore.load(a.rawValue.lowercased()) {
                    out[a] = tokens.account ?? "signed in"
                }
            } catch {
                record(error)
            }
        }
        accounts = out
    }

    func signIn(_ account: Account) async throws {
        let auth = try auth(account)
        let web = webAuth
        try await auth.signIn { url, scheme in
            try await web.authenticate(url: url, callbackScheme: scheme)
        }
        log.write("\(account.rawValue): signed in")
        refreshAccounts()
        if lastError?.hasPrefix(account.rawValue) == true { lastError = nil }
    }

    /// Whether the client ID and such are filled in, so signing in can start.
    func canSignIn(_ account: Account) -> Bool {
        (try? auth(account)) != nil
    }

    /// Sign-in started from the menu, where there's no view to show an error.
    func signInFromMenu(_ account: Account) async {
        do {
            try await signIn(account)
            offerLaunchAtLogin()
        } catch let e as ASWebAuthenticationSessionError where e.code == .canceledLogin {
            // Canceled by the user.
        } catch {
            record(error)
        }
    }

    func signOut(_ account: Account) {
        try? tokenStore.delete(account.rawValue.lowercased())
        refreshAccounts()
    }

    // MARK: - Launch at login

    func setLaunchAtLogin(_ on: Bool) {
        do {
            if on {
                try SMAppService.mainApp.register()
            } else {
                try SMAppService.mainApp.unregister()
            }
        } catch {
            lastError = "Launch at login: \(error.localizedDescription)"
        }
        launchAtLoginStatus = SMAppService.mainApp.status
    }

    func refreshLaunchAtLogin() {
        launchAtLoginStatus = SMAppService.mainApp.status
    }

    var launchesAtLogin: Bool {
        launchAtLoginStatus == .enabled || launchAtLoginStatus == .requiresApproval
    }

    /// Asked once, the first time both accounts are signed in.
    private func offerLaunchAtLogin() {
        let key = "offeredLaunchAtLogin"
        refreshLaunchAtLogin()
        guard isSignedIn, !launchesAtLogin, !UserDefaults.standard.bool(forKey: key) else { return }
        UserDefaults.standard.set(true, forKey: key)
        let alert = NSAlert()
        alert.messageText = "Start Calsync when you log in?"
        alert.informativeText = "Calsync only syncs while it's running. You can change this later from the Calsync menu."
        alert.addButton(withTitle: "Start at Login")
        alert.addButton(withTitle: "Not Now")
        NSApp.activate()
        if alert.runModal() == .alertFirstButtonReturn {
            setLaunchAtLogin(true)
            if launchAtLoginStatus == .requiresApproval {
                SMAppService.openSystemSettingsLoginItems()
            }
        }
    }

    // MARK: - Misc

    func openLog() {
        if !FileManager.default.fileExists(atPath: log.url.path) {
            log.write("log started")
        }
        NSWorkspace.shared.open(log.url)
    }
}
