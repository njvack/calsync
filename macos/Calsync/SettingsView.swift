import AuthenticationServices
import CalsyncCore
import ServiceManagement
import SwiftUI

struct SettingsView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        @Bindable var settings = model.settings
        Form {
            Section {
                TextField("Client ID", text: $settings.googleClientID,
                          prompt: Text("1234-abcd.apps.googleusercontent.com"))
                TextField("Calendar ID", text: $settings.googleCalendarID)
                AccountRow(account: .google, config: { try settings.googleConfig() })
            } header: {
                Text("Google")
            } footer: {
                Text("Use an OAuth client of type iOS, with this app's bundle ID.")
                    .foregroundStyle(.secondary)
            }

            Section {
                TextField("Client ID", text: $settings.microsoftClientID)
                TextField("Tenant ID", text: $settings.microsoftTenantID)
                AccountRow(account: .microsoft, config: { try settings.microsoftConfig() })
            } header: {
                Text("Microsoft")
            } footer: {
                Text("Add the redirect URI under Mobile and desktop applications in the app registration.")
                    .foregroundStyle(.secondary)
            }

            Section("Sync") {
                Toggle("Sync automatically every 90 seconds", isOn: $settings.syncAutomatically)
                TextField("Days back", value: $settings.daysBack, format: .number)
                TextField("Days ahead", value: $settings.daysAhead, format: .number)
                TextField("Settle time (seconds)", value: $settings.settleSeconds, format: .number)
                TextField("Shortest title for prefix match", value: $settings.minPrefix, format: .number)
                TextField("Title for private events", text: $settings.privateTitle)
                Toggle("Log network failures", isOn: $settings.logNetworkFailures)
                if let problem = settings.syncSettingsProblem {
                    Text(problem).foregroundStyle(.red)
                }
            }

            Section("General") {
                Toggle("Launch at login", isOn: Binding(
                    get: { model.launchAtLoginStatus == .enabled || model.launchAtLoginStatus == .requiresApproval },
                    set: { model.setLaunchAtLogin($0) }
                ))
                if model.launchAtLoginStatus == .requiresApproval {
                    HStack {
                        Text("Allow Calsync in Login Items to finish turning this on.")
                            .foregroundStyle(.secondary)
                        Button("Open Login Items") { SMAppService.openSystemSettingsLoginItems() }
                    }
                }
            }
        }
        .formStyle(.grouped)
        .textFieldStyle(.roundedBorder)
        .frame(width: 560)
        .frame(minHeight: 520)
        .onAppear { model.refreshLaunchAtLogin() }
    }
}

private struct AccountRow: View {
    @Environment(AppModel.self) private var model
    let account: Account
    let config: () throws -> OAuthConfig
    @State private var busy = false
    @State private var error: String?

    var body: some View {
        let configResult = Result { try config() }
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                if let email = model.accounts[account] {
                    Text("Signed in as \(email)")
                    Spacer()
                    Button("Sign Out") { model.signOut(account) }
                } else {
                    Text("Not signed in").foregroundStyle(.secondary)
                    Spacer()
                    Button(busy ? "Signing In…" : "Sign In") { signIn() }
                        .disabled(busy || (try? configResult.get()) == nil)
                }
            }
            switch configResult {
            case .success(let c):
                LabeledContent("Redirect URI") {
                    Text(c.redirectURI).textSelection(.enabled).font(.caption.monospaced())
                }
            case .failure(let e):
                Text((e as? SyncError)?.description ?? e.localizedDescription)
                    .font(.caption).foregroundStyle(.secondary)
            }
            if let error {
                Text(error).font(.caption).foregroundStyle(.red)
            }
        }
    }

    private func signIn() {
        busy = true
        error = nil
        Task {
            defer { busy = false }
            do {
                try await model.signIn(account)
            } catch let e as SyncError {
                error = e.description
            } catch let e as ASWebAuthenticationSessionError where e.code == .canceledLogin {
                // Canceled by the user.
            } catch {
                self.error = error.localizedDescription
            }
        }
    }
}
