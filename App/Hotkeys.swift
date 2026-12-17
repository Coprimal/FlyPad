// The global hotkey that shows or hides the panel.
import KeyboardShortcuts

extension KeyboardShortcuts.Name {
    /// ⌃⇧Space until the user records another one in Settings. KeyboardShortcuts stores it in UserDefaults
    /// (`KeyboardShortcuts_togglePanel`) the first time the name is used.
    static let togglePanel = Self("togglePanel", initial: .init(.space, modifiers: [.control, .shift]))
}

/// Registers `togglePanel`. KeyboardShortcuts has no public failure callback; when Carbon refuses the registration
/// the shortcut is left unregistered, which `isEnabled(for:)` reports, so the result is logged right after setup.
@MainActor
enum Hotkeys {
    /// `onToggle` runs on key down, like a click on the floating button.
    static func register(onToggle: @escaping () -> Void) {
        #if DEBUG
        // Before `.togglePanel` is touched: host checks neither grab ⌃⇧Space nor write its default.
        if DebugOptions.noHotkey {
            Log.hotkey.notice("hotkey skipped reason=FlyPadNoHotkey")
            return
        }
        #endif
        KeyboardShortcuts.onKeyDown(for: .togglePanel, action: onToggle)
        guard let shortcut = KeyboardShortcuts.getShortcut(for: .togglePanel) else {
            Log.hotkey.notice("hotkey none")
            return
        }
        let description = shortcut.description
        if KeyboardShortcuts.isEnabled(for: .togglePanel) {
            Log.hotkey.notice("hotkey registered \(description, privacy: .public)")
        } else {
            Log.hotkey.notice("hotkey failed shortcut=\(description, privacy: .public)")
        }
    }
}
