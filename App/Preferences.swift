import Foundation

/// The app's settings: UserDefaults keys and typed reads. A missing value reads as the default.
/// (`AppearanceMode.storageKey` holds the appearance.)
enum Preferences {
    /// System key: the delay before a tooltip shows, in milliseconds.
    static let initialToolTipDelayKey = "NSInitialToolTipDelay"

    /// Defaults that apply until the user changes them; registered once at launch, never written.
    static func registerDefaults() {
        // Fast tooltips for the whole app: 0.25 s instead of 1.5 s.
        UserDefaults.standard.register(defaults: [initialToolTipDelayKey: 250])
    }
}
