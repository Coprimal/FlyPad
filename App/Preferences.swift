import Foundation

/// The app's settings: UserDefaults keys and typed reads. A missing value reads as the default.
/// (`AppearanceMode.storageKey` holds the appearance.)
enum Preferences {
    /// System key: the delay before a tooltip shows, in milliseconds.
    static let initialToolTipDelayKey = "NSInitialToolTipDelay"

    /// The floating button's placement per display: a dictionary keyed by display UUID, each value
    /// `{edge = top|bottom; xFraction = 0...1}`. Written only when the user drops the button.
    static let buttonPlacementsKey = "buttonPlacements"
    /// The UUID of the display the button was last dropped on; missing means the main display.
    static let buttonDisplayKey = "buttonDisplay"

    /// The saved placement on the display `uuid`, or nil when none (or an unreadable one) is saved.
    static func buttonPlacement(forDisplay uuid: String) -> ButtonPlacement? {
        let all = UserDefaults.standard.dictionary(forKey: buttonPlacementsKey) ?? [:]
        guard let entry = all[uuid] as? [String: Any],
              let edge = (entry["edge"] as? String).flatMap(ButtonEdge.init(rawValue:)),
              let fraction = entry["xFraction"] as? Double else { return nil }
        return ButtonPlacement(edge: edge, xFraction: fraction)
    }

    /// Saves `placement` for the display `uuid` and makes it the button's display.
    static func setButtonPlacement(_ placement: ButtonPlacement, forDisplay uuid: String) {
        let defaults = UserDefaults.standard
        var all = defaults.dictionary(forKey: buttonPlacementsKey) ?? [:]
        all[uuid] = ["edge": placement.edge.rawValue, "xFraction": Double(placement.xFraction)]
        defaults.set(all, forKey: buttonPlacementsKey)
        defaults.set(uuid, forKey: buttonDisplayKey)
    }

    /// The UUID of the display the button was last dropped on.
    static var buttonDisplay: String? { UserDefaults.standard.string(forKey: buttonDisplayKey) }

    /// The editor panel's size `{width; height}`, saved at the end of a live resize; missing means
    /// `EdgeSnap.defaultPanelSize`.
    static let panelSizeKey = "panelSize"
    /// Whether the panel stays open on a click outside it.
    static let panelPinnedKey = "panelPinned"

    /// The saved panel size; nil sets it back to the default.
    static var panelSize: CGSize? {
        get {
            guard let entry = UserDefaults.standard.dictionary(forKey: panelSizeKey),
                  let width = entry["width"] as? Double, let height = entry["height"] as? Double else { return nil }
            return CGSize(width: width, height: height)
        }
        set {
            guard let newValue else { return UserDefaults.standard.removeObject(forKey: panelSizeKey) }
            UserDefaults.standard.set(["width": Double(newValue.width), "height": Double(newValue.height)],
                                      forKey: panelSizeKey)
        }
    }

    static var panelPinned: Bool {
        get { UserDefaults.standard.bool(forKey: panelPinnedKey) }
        set { UserDefaults.standard.set(newValue, forKey: panelPinnedKey) }
    }

    /// The view a newly opened Markdown file starts in (`wysiwyg` or `source`); missing means WYSIWYG.
    static let defaultMarkdownModeKey = "defaultMarkdownMode"

    static var defaultMarkdownMode: Document.Mode {
        UserDefaults.standard.string(forKey: defaultMarkdownModeKey).flatMap(Document.Mode.init(rawValue:)) ?? .wysiwyg
    }

    /// Defaults that apply until the user changes them; registered once at launch, never written.
    static func registerDefaults() {
        // Fast tooltips for the whole app: 0.25 s instead of 1.5 s.
        UserDefaults.standard.register(defaults: [initialToolTipDelayKey: 250])
    }
}

/// Where FlyPad keeps its files (session, scratch notes): `~/Library/Application Support/FlyPad`, or, in Debug
/// builds, the `-FlyPadDataDir <dir>` launch argument, so host checks never touch the real folder. The one place
/// later code reads it from; not created here.
enum AppPaths {
    static let dataDirectory: URL = {
        #if DEBUG
        if let directory = DebugOptions.dataDirectory { return directory }
        #endif
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        return support.appending(path: "FlyPad", directoryHint: .isDirectory)
    }()
}
