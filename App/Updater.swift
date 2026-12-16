import AppKit
import Observation
import Sparkle

/// Sparkle updater, started only when `SUPublicEDKey` is set (an empty key would show a misconfiguration alert).
/// Background checks (at launch, then every `SUScheduledCheckInterval`, a day by default) pop no Sparkle dialog while
/// the menu bar item listens (gentle reminders). One source of truth, `availableUpdateVersion`, drives both the menu
/// bar badge with "Update to FlyPad <version>…" and the panel's Update button.
@MainActor
@Observable
final class Updater: NSObject {
    private(set) var canCheck = false

    /// Version of the update Sparkle found, until its update session ends, no update is found or it is skipped.
    private(set) var availableUpdateVersion: String?

    /// Called when `availableUpdateVersion` changes; set by the menu bar item. While it is set, scheduled updates
    /// show as the badge instead of Sparkle's alert.
    @ObservationIgnored var onAvailableUpdateChange: (() -> Void)?

    @ObservationIgnored private var controller: SPUStandardUpdaterController!

    override init() {
        super.init()
        controller = SPUStandardUpdaterController(startingUpdater: false, updaterDelegate: self, userDriverDelegate: self)
    }

    func start() {
        let key = Bundle.main.object(forInfoDictionaryKey: "SUPublicEDKey") as? String ?? ""
        guard !key.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            Log.update.notice("updater off reason=no-SUPublicEDKey")
            return
        }
        controller.startUpdater()
        canCheck = true
        if controller.updater.automaticallyChecksForUpdates { controller.updater.checkForUpdatesInBackground() }
    }

    /// Sparkle's own setting (`SUEnableAutomaticChecks`, on in Info.plist). Its settings exist before the updater
    /// starts, so with no `SUPublicEDKey` the choice is still read and saved, and applies once updates are on.
    /// Tracked by hand: a computed property is not observed otherwise.
    var automaticallyChecksForUpdates: Bool {
        get {
            access(keyPath: \.automaticallyChecksForUpdates)
            return controller.updater.automaticallyChecksForUpdates
        }
        set {
            withMutation(keyPath: \.automaticallyChecksForUpdates) {
                controller.updater.automaticallyChecksForUpdates = newValue
            }
        }
    }

    #if DEBUG
    /// Shows or clears an update without a feed, through the same setter Sparkle's callbacks use.
    func debugSetAvailableUpdate(_ version: String?) {
        setAvailableUpdateVersion(version)
    }
    #endif

    /// Sparkle's check, with its window in front: FlyPad is an LSUIElement app.
    func checkForUpdates() {
        NSApp.activate(ignoringOtherApps: true)
        controller.checkForUpdates(nil)
    }

    /// The single setter: notifies only on a real change.
    private func setAvailableUpdateVersion(_ version: String?) {
        guard version != availableUpdateVersion else { return }
        availableUpdateVersion = version
        Log.update.notice("available update version=\(version ?? "none", privacy: .public)")
        onAvailableUpdateChange?()
    }
}

// Sparkle calls both delegates on the main thread.

extension Updater: SPUUpdaterDelegate {
    /// Also called when automatic updates download in the background without any dialog.
    nonisolated func updater(_ updater: SPUUpdater, didFindValidUpdate item: SUAppcastItem) {
        let version = item.displayVersionString
        MainActor.assumeIsolated { setAvailableUpdateVersion(version) }
    }

    nonisolated func updaterDidNotFindUpdate(_ updater: SPUUpdater) {
        MainActor.assumeIsolated { setAvailableUpdateVersion(nil) }
    }

    nonisolated func updater(_ updater: SPUUpdater, userDidMake choice: SPUUserUpdateChoice,
                             forUpdate updateItem: SUAppcastItem, state: SPUUserUpdateState) {
        guard choice == .skip else { return }
        MainActor.assumeIsolated { setAvailableUpdateVersion(nil) }
    }
}

extension Updater: SPUStandardUserDriverDelegate {
    nonisolated var supportsGentleScheduledUpdateReminders: Bool { true }

    /// The menu bar badge stands in for Sparkle's dialog on background checks; without a menu bar item listening,
    /// Sparkle's own alert shows.
    nonisolated func standardUserDriverShouldHandleShowingScheduledUpdate(
        _ update: SUAppcastItem, andInImmediateFocus immediateFocus: Bool
    ) -> Bool {
        MainActor.assumeIsolated { onAvailableUpdateChange == nil }
    }

    nonisolated func standardUserDriverWillHandleShowingUpdate(
        _ handleShowingUpdate: Bool, forUpdate update: SUAppcastItem, state: SPUUserUpdateState
    ) {
        guard !handleShowingUpdate else { return }
        let version = update.displayVersionString
        MainActor.assumeIsolated { setAvailableUpdateVersion(version) }
    }

    /// Install, skip, "Remind Me Later" or an error: the badge goes away.
    nonisolated func standardUserDriverWillFinishUpdateSession() {
        MainActor.assumeIsolated { setAvailableUpdateVersion(nil) }
    }
}
