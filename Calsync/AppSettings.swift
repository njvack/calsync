import CalsyncCore
import Foundation
import Observation

/// Everything that used to live in config.toml, stored in UserDefaults.
@Observable
final class AppSettings {
    @ObservationIgnored private let defaults = UserDefaults.standard

    var googleClientID: String { didSet { defaults.set(googleClientID, forKey: "googleClientID") } }
    var googleCalendarID: String { didSet { defaults.set(googleCalendarID, forKey: "googleCalendarID") } }
    var microsoftClientID: String { didSet { defaults.set(microsoftClientID, forKey: "microsoftClientID") } }
    var microsoftTenantID: String { didSet { defaults.set(microsoftTenantID, forKey: "microsoftTenantID") } }
    var daysBack: Int { didSet { defaults.set(daysBack, forKey: "daysBack") } }
    var daysAhead: Int { didSet { defaults.set(daysAhead, forKey: "daysAhead") } }
    var settleSeconds: Int { didSet { defaults.set(settleSeconds, forKey: "settleSeconds") } }
    var minPrefix: Int { didSet { defaults.set(minPrefix, forKey: "minPrefix") } }
    var privateTitle: String { didSet { defaults.set(privateTitle, forKey: "privateTitle") } }
    /// Replaces calsync.py's `-v`: log network failures as one line.
    var logNetworkFailures: Bool { didSet { defaults.set(logNetworkFailures, forKey: "logNetworkFailures") } }
    /// Off on first launch, so the app doesn't race the launchd job before
    /// you've switched over.
    var syncAutomatically: Bool { didSet { defaults.set(syncAutomatically, forKey: "syncAutomatically") } }

    init() {
        let d = UserDefaults.standard
        let base = SyncSettings()
        googleClientID = d.string(forKey: "googleClientID") ?? ""
        googleCalendarID = d.string(forKey: "googleCalendarID") ?? base.googleCalendarID
        microsoftClientID = d.string(forKey: "microsoftClientID") ?? ""
        microsoftTenantID = d.string(forKey: "microsoftTenantID") ?? ""
        daysBack = d.object(forKey: "daysBack") as? Int ?? base.daysBack
        daysAhead = d.object(forKey: "daysAhead") as? Int ?? base.daysAhead
        settleSeconds = d.object(forKey: "settleSeconds") as? Int ?? base.settleSeconds
        minPrefix = d.object(forKey: "minPrefix") as? Int ?? base.minPrefix
        privateTitle = d.string(forKey: "privateTitle") ?? base.privateTitle
        logNetworkFailures = d.bool(forKey: "logNetworkFailures")
        syncAutomatically = d.bool(forKey: "syncAutomatically")
    }

    /// Problems that stop syncing, or nil if the sync settings are usable.
    var syncSettingsProblem: String? {
        if daysBack < 0 { return "Days back can't be negative." }
        if daysAhead < 1 { return "Days ahead must be at least 1." }
        if settleSeconds < 0 { return "Settle time can't be negative." }
        if minPrefix < 1 { return "Minimum prefix must be at least 1." }
        if trimmed(googleCalendarID).isEmpty { return "Google calendar ID is empty." }
        return nil
    }

    var syncSettings: SyncSettings {
        var s = SyncSettings()
        s.daysBack = daysBack
        s.daysAhead = daysAhead
        s.settleSeconds = settleSeconds
        s.minPrefix = minPrefix
        s.privateTitle = privateTitle
        s.googleCalendarID = trimmed(googleCalendarID)
        return s
    }

    func googleConfig() throws -> OAuthConfig {
        try .google(clientID: trimmed(googleClientID))
    }

    func microsoftConfig() throws -> OAuthConfig {
        try .microsoft(clientID: trimmed(microsoftClientID), tenantID: trimmed(microsoftTenantID),
                       bundleID: Bundle.main.bundleIdentifier ?? "calsync")
    }
}

func trimmed(_ s: String) -> String {
    s.trimmingCharacters(in: .whitespacesAndNewlines)
}
