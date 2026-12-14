import Foundation

/// How a pass ended.
public enum PassOutcome: Sendable {
    case success
    /// Network trouble; the next pass catches up. Not shown as an error.
    case transientFailure(String)
    case signInRequired(account: String)
    case failure(String)
    /// Another computer holds the lease and is syncing instead.
    case skipped(holder: String)
    /// A pass was already running here, so this one didn't run.
    case alreadyRunning

    public var isError: Bool {
        switch self {
        case .success, .transientFailure, .skipped, .alreadyRunning: return false
        case .signInRequired, .failure: return true
        }
    }
}

public struct PlannedAction: Sendable, Hashable, Identifiable {
    public let id = UUID()
    public let destination: Side
    public let action: Action
    public var line: String { describe(action, destination: destination) }
}

public struct PassResult: Sendable {
    public var googleCount = 0
    public var outlookCount = 0
    public var actions: [PlannedAction] = []
    public var outcome: PassOutcome = .success
}

public struct OurCopy: Sendable, Hashable, Identifiable {
    public var id: String { event.key }
    public let event: Event
    public var line: String { "\(describe(event)) <- \(event.mark ?? "")" }
}

/// Lets one pass run at a time. Share one gate between every engine that
/// writes to the same calendars.
public actor PassGate {
    private var running = false

    public init() {}

    /// True if the caller may start a pass; it must call `leave()` after.
    func enter() -> Bool {
        if running { return false }
        running = true
        return true
    }

    func leave() {
        running = false
    }
}

/// Runs sync passes between a Google and an Outlook calendar, the way
/// calsync.py's `cmd_run` and `cmd_ours` do.
public struct SyncEngine: Sendable {
    let google: CalendarProvider
    let outlook: CalendarProvider
    let lease: SyncLease?
    let gate: PassGate
    let settings: SyncSettings
    let verbose: Bool
    let log: @Sendable (String) -> Void
    let now: @Sendable () -> Date

    /// With a `lease`, a pass that changes anything first makes sure no other
    /// computer is syncing the same calendars. Engines that share a `gate`
    /// never run two passes at once.
    public init(google: CalendarProvider, outlook: CalendarProvider, lease: SyncLease? = nil,
                gate: PassGate = PassGate(), settings: SyncSettings, verbose: Bool = false, log: @escaping @Sendable (String) -> Void,
                now: @escaping @Sendable () -> Date = { Date() }) {
        self.google = google
        self.outlook = outlook
        self.lease = lease
        self.gate = gate
        self.settings = settings
        self.verbose = verbose
        self.log = log
        self.now = now
    }

    /// One pass. Fetches both calendars before changing anything; any fetch
    /// error ends the pass with no writes. A dry run returns the planned
    /// actions without applying or logging them. A pass that would change
    /// anything returns `.alreadyRunning` right away if another is running;
    /// a dry run doesn't wait for or block other passes.
    public func runPass(dryRun: Bool = false) async -> PassResult {
        if dryRun { return await pass(dryRun: true) }
        guard await gate.enter() else {
            var result = PassResult()
            result.outcome = .alreadyRunning
            return result
        }
        let result = await pass(dryRun: false)
        await gate.leave()
        return result
    }

    private func pass(dryRun: Bool) async -> PassResult {
        var result = PassResult()
        do {
            let now = now()
            if !dryRun, let lease, case .heldByOther(let name, _) = try await lease.acquire(now: now) {
                result.outcome = .skipped(holder: name)
                return result
            }
            let (t0, t1) = syncWindow(settings, now: now)
            let ge = try await google.list(from: t0, to: t1)
            let oe = try await outlook.list(from: t0, to: t1)
            result.googleCount = ge.count
            result.outlookCount = oe.count
            let toOutlook = plan(sourceSide: .google, sources: ge, destination: oe, settings: settings, now: now)
            let toGoogle = plan(sourceSide: .outlook, sources: oe, destination: ge, settings: settings, now: now)
            result.actions = toOutlook.map { PlannedAction(destination: .outlook, action: $0) }
                + toGoogle.map { PlannedAction(destination: .google, action: $0) }
            if !dryRun {
                for a in result.actions {
                    log(a.line)
                    try await apply(a)
                }
            }
        } catch {
            result.outcome = classify(error)
            report(result.outcome)
        }
        return result
    }

    private func provider(_ side: Side) -> CalendarProvider {
        side == .google ? google : outlook
    }

    private func apply(_ a: PlannedAction) async throws {
        let dst = provider(a.destination)
        switch a.action {
        case .create(let s): try await dst.create(from: s, settings: settings)
        case .update(let c, let s): try await dst.update(c, from: s, settings: settings)
        case .delete(let c, _): try await dst.delete(c)
        }
    }

    /// Every copy this app (or calsync.py) made, on both calendars.
    public func listCopies() async throws -> [OurCopy] {
        let (t0, t1) = syncWindow(settings, now: now())
        var out: [OurCopy] = []
        for p in [google, outlook] {
            for e in try await p.list(from: t0, to: t1) where !(e.mark ?? "").isEmpty {
                out.append(OurCopy(event: e))
            }
        }
        return out
    }

    /// Gives up the lease so another computer can take over right away.
    public func releaseLease() async {
        try? await lease?.release()
    }

    /// Deletes the given copies. Returns how many were deleted before any error.
    public func deleteCopies(_ copies: [OurCopy]) async throws -> Int {
        var n = 0
        for c in copies {
            log("deleting: \(c.line)")
            try await provider(c.event.side).delete(c.event)
            n += 1
        }
        return n
    }

    public func classify(_ error: Error) -> PassOutcome {
        if case SyncError.signInRequired(let account)? = error as? SyncError {
            return .signInRequired(account: account)
        }
        if isTransient(error) {
            return .transientFailure(errorSummary(error))
        }
        return .failure(errorSummary(error))
    }

    private func report(_ outcome: PassOutcome) {
        switch outcome {
        case .success, .skipped, .alreadyRunning: break
        case .transientFailure(let msg): if verbose { log("skipped: \(msg)") }
        case .signInRequired(let account): log("error: \(account) sign-in expired or missing; sign in again in Settings.")
        case .failure(let msg): log("error: \(msg)")
        }
    }
}
