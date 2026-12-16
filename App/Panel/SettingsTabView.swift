// The Settings tab: General, Editor and Updates cards in the editor's place; each change is saved at once.
import AppKit
import KeyboardShortcuts
import ServiceManagement
import SwiftUI

/// Local SwiftUI, so it shows in the frame its tab is selected, with no placeholder.
struct SettingsTabView: View {
    let updater: Updater
    @AppStorage(Preferences.showFloatingButtonKey) private var showFloatingButton = true
    @AppStorage(Preferences.defaultMarkdownModeKey) private var defaultMode: Document.Mode = .wysiwyg
    @AppStorage(Preferences.wordWrapKey) private var wordWrap = true
    @AppStorage(AppearanceMode.storageKey) private var appearance = AppearanceMode.defaultMode
    /// A hotkey is set but Carbon refused it (another app holds it). `isEnabled(for:)` is not observable, so it is
    /// read again on appear, when the panel becomes key and after a recording.
    @State private var hotkeyFailed = false

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: SettingsMetrics.cardSpacing) {
                general
                editor
                updates
            }
            .padding(12)
        }
        .labeledContentStyle(.settingsRow)
    }

    private var general: some View {
        SettingsGroup("General") {
            LaunchAtLoginRow()
            SettingsDivider()
            LabeledContent("Show the floating button") {
                compactSwitch("Show the floating button", $showFloatingButton)
            }
            SettingsDivider()
            LabeledContent {
                hotkeyRecorder
            } label: {
                Text("Global hotkey")
                hint("Shows or hides the panel.")
                if hotkeyFailed {
                    hint("This shortcut could not be registered. Record another one.")
                }
            }
            .onAppear(perform: checkHotkey)
            .onReceive(NotificationCenter.default.publisher(for: NSWindow.didBecomeKeyNotification)) {
                if $0.object is EditorPanel { checkHotkey() }
            }
        }
    }

    private var editor: some View {
        SettingsGroup("Editor") {
            LabeledContent("Default Markdown mode") {
                CapsuleTabs(selection: $defaultMode, tabs: [Document.Mode.wysiwyg, .source],
                            title: { Text($0 == .wysiwyg ? "WYSIWYG" : "Source") }, compact: true)
                    .fixedSize()
            }
            SettingsDivider()
            LabeledContent {
                compactSwitch("Wrap long lines", $wordWrap)
            } label: {
                Text("Wrap long lines")
                hint("In Source mode and code files.")
            }
            SettingsDivider()
            LabeledContent("Theme") {
                CapsuleTabs(selection: $appearance, tabs: [AppearanceMode.system, .light, .dark],
                            title: { Text($0.title) }, compact: true)
                    .fixedSize()
            }
        }
    }

    private var updates: some View {
        SettingsGroup("Updates") {
            LabeledContent("Automatically check for updates") {
                compactSwitch("Automatically check for updates",
                              Binding(get: { updater.automaticallyChecksForUpdates },
                                      set: { updater.automaticallyChecksForUpdates = $0 }))
            }
            SettingsDivider()
            LabeledContent {
                Button("Check for Updates…") { updater.checkForUpdates() }
                    .buttonStyle(RowTextButtonStyle(formRow: true))
                    .disabled(!updater.canCheck)
            } label: {
                Text("FlyPad \(Self.version)")
                if !updater.canCheck {
                    hint("Updates are off in this build (no update signing key).")
                }
            }
        }
    }

    /// The recorder writes the hotkey's default to UserDefaults the first time it reads it; Debug host checks
    /// (`-FlyPadNoHotkey YES`) never touch it, like `Hotkeys.register`.
    @ViewBuilder private var hotkeyRecorder: some View {
        #if DEBUG
        if DebugOptions.noHotkey {
            Text("Off (FlyPadNoHotkey)")
                .foregroundStyle(.secondary)
        } else {
            KeyboardShortcuts.Recorder(for: .togglePanel) { _ in checkHotkeyAfterRecording() }
        }
        #else
        KeyboardShortcuts.Recorder(for: .togglePanel) { _ in checkHotkeyAfterRecording() }
        #endif
    }

    /// Whether the set hotkey failed to register. Debug host checks never touch `.togglePanel` (using the name writes
    /// its default), so this returns before it.
    private func checkHotkey() {
        #if DEBUG
        if DebugOptions.noHotkey { return }
        #endif
        hotkeyFailed = KeyboardShortcuts.getShortcut(for: .togglePanel) != nil
            && !KeyboardShortcuts.isEnabled(for: .togglePanel)
    }

    /// The recorder calls `onChange` right after it registers the new shortcut, while hot keys are still paused for
    /// the recording; it ends the recording one main-actor turn later, when Carbon registers them again (which can
    /// still fail). So the check runs two turns after `onChange`.
    private func checkHotkeyAfterRecording() {
        Task { @MainActor in
            Task { @MainActor in checkHotkey() }
        }
    }

    private func compactSwitch(_ title: String, _ isOn: Binding<Bool>) -> some View {
        Toggle(title, isOn: isOn)
            .toggleStyle(CompactSwitch())
            .labelsHidden()
    }

    /// The hint under a row's title.
    private func hint(_ text: String) -> some View {
        Text(text)
            .font(.settingsCaption)
            .foregroundStyle(.secondary)
    }

    /// "0.1.0".
    private static var version: String {
        Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "?"
    }
}

/// Launch at login through `SMAppService.mainApp`, with a `CompactSwitch` (which draws no label of its own). The
/// switch follows the login item's real status, which can also change in System Settings > General > Login Items. The
/// status is read on appear, when the app becomes active and when the panel becomes key, never in `body`.
private struct LaunchAtLoginRow: View {
    @State private var status = SMAppService.Status.notRegistered
    @State private var note: String?

    var body: some View {
        LabeledContent {
            Toggle("Launch at login", isOn: isOn)
                .toggleStyle(CompactSwitch())
                .labelsHidden()
        } label: {
            Text("Launch at login")
            if let hint = note ?? approvalHint {
                Text(hint)
                    .font(.settingsCaption)
                    .foregroundStyle(.secondary)
            }
        }
        .onAppear(perform: sync)
        // Catch a change made in System Settings when FlyPad comes back. The panel is non-activating, so a click on it
        // makes it key without activating the app, and a hide and show keeps this view (no new `onAppear`).
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in sync() }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didBecomeKeyNotification)) {
            if $0.object is EditorPanel { sync() }
        }
    }

    private var isOn: Binding<Bool> {
        Binding(get: { status == .enabled || status == .requiresApproval }, set: { set($0) })
    }

    private var approvalHint: String? {
        status == .requiresApproval ? "Approve FlyPad in System Settings > General > Login Items." : nil
    }

    private func set(_ enabled: Bool) {
        note = nil
        do {
            if enabled {
                try SMAppService.mainApp.register()
                if SMAppService.mainApp.status == .requiresApproval { SMAppService.openSystemSettingsLoginItems() }
            } else {
                try SMAppService.mainApp.unregister()
            }
        } catch {
            note = error.localizedDescription
        }
        sync()
    }

    private func sync() {
        status = SMAppService.mainApp.status
    }
}
