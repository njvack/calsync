import AppKit
import SwiftUI

@main
struct CalsyncApp: App {
    @State private var model: AppModel

    init() {
        let model = AppModel()
        model.start()
        WindowPresence.shared.start()
        _model = State(initialValue: model)
    }

    var body: some Scene {
        MenuBarExtra {
            MenuContent()
                .environment(model)
        } label: {
            Image(systemName: model.needsAttention
                  ? "exclamationmark.arrow.triangle.2.circlepath"
                  : "arrow.triangle.2.circlepath")
        }

        Window("Preview", id: "preview") {
            PreviewView()
                .environment(model)
        }
        .defaultSize(width: 640, height: 420)
        .defaultLaunchBehavior(.suppressed)

        Window("Calsync Copies", id: "copies") {
            CopiesView()
                .environment(model)
        }
        .defaultSize(width: 640, height: 420)
        .defaultLaunchBehavior(.suppressed)

        Settings {
            SettingsView()
                .environment(model)
        }
    }
}

struct MenuContent: View {
    @Environment(AppModel.self) private var model
    @Environment(\.openWindow) private var openWindow
    @Environment(\.openSettings) private var openSettings

    var body: some View {
        Text(model.statusLine)
        Divider()
        ForEach(Account.allCases) { account in
            if model.accounts[account] != nil {
                Button("Sign Out from \(account.serviceName)") { model.signOut(account) }
            } else {
                Button("Sign In to \(account.serviceName)…") { signIn(account) }
            }
        }
        Divider()
        Button("Sync Now") {
            Task { await model.syncNow() }
        }
        .disabled(model.isSyncing || !model.isSignedIn)
        Button("Preview…") { show("preview") }
            .disabled(!model.isSignedIn)
        Button("Show Copies…") { show("copies") }
            .disabled(!model.isSignedIn)
        Button("Remove All Copies…") {
            model.removeAllRequested = true
            show("copies")
        }
        .disabled(!model.isSignedIn)
        Divider()
        Toggle("Start at Login", isOn: Binding(
            get: { model.launchesAtLogin },
            set: { model.setLaunchAtLogin($0) }
        ))
        Button("Open Log") { model.openLog() }
        Button("Settings…") {
            NSApp.activate()
            openSettings()
        }
        .keyboardShortcut(",")
        Divider()
        Button("Quit Calsync") { NSApp.terminate(nil) }
            .keyboardShortcut("q")
    }

    /// Opens Settings instead when the account isn't set up yet.
    private func signIn(_ account: Account) {
        NSApp.activate()
        if model.canSignIn(account) {
            Task { await model.signInFromMenu(account) }
        } else {
            openSettings()
        }
    }

    private func show(_ id: String) {
        NSApp.activate()
        openWindow(id: id)
    }
}
