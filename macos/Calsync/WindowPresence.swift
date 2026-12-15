import AppKit

/// Calsync is a menu bar app (LSUIElement), so normally it has no Dock icon
/// and doesn't appear in Cmd-Tab. While one of its windows (Settings,
/// Preview, Copies) is open, this makes it a regular app so you can switch
/// back to that window, and returns it to the menu bar when the last one
/// closes.
final class WindowPresence {
    static let shared = WindowPresence()
    private var observers: [NSObjectProtocol] = []

    func start() {
        guard observers.isEmpty else { return }
        let center = NotificationCenter.default
        observers = [
            center.addObserver(forName: NSWindow.didBecomeKeyNotification, object: nil, queue: .main) { _ in
                MainActor.assumeIsolated { WindowPresence.shared.update(closing: nil) }
            },
            center.addObserver(forName: NSWindow.willCloseNotification, object: nil, queue: .main) { note in
                let closing = note.object as? NSWindow
                MainActor.assumeIsolated { WindowPresence.shared.update(closing: closing) }
            },
        ]
    }

    /// The menu bar extra's menu and other panels aren't titled, so only real
    /// windows count.
    private func update(closing: NSWindow?) {
        let hasWindow = NSApp.windows.contains { window in
            window !== closing && window.isVisible && window.styleMask.contains(.titled) && window.canBecomeMain
        }
        let policy: NSApplication.ActivationPolicy = hasWindow ? .regular : .accessory
        guard NSApp.activationPolicy() != policy else { return }
        NSApp.setActivationPolicy(policy)
        if hasWindow { NSApp.activate() }
    }
}
