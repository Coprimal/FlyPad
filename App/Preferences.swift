import Foundation

/// The app's settings: UserDefaults keys and typed reads. A missing value reads as the default.
/// (`AppearanceMode.storageKey`, `AppearanceMode`, holds the theme; KeyboardShortcuts stores the hotkey itself.)
enum Preferences {
    /// System key: the delay before a tooltip shows, in milliseconds.
    static let initialToolTipDelayKey = "NSInitialToolTipDelay"

    /// The floating button's placement per display: a dictionary keyed by display UUID, each value
    /// `{xFraction = 0...1; yFraction = 0...1; edge = top|bottom}`. Written only when the user drops the button (or
    /// the panel). An entry from before free placement has no `yFraction`: its `edge` is the top or bottom of the screen.
    static let buttonPlacementsKey = "buttonPlacements"
    /// The UUID of the display the button was last dropped on; missing means the main display.
    static let buttonDisplayKey = "buttonDisplay"

    /// The saved placement on the display `uuid`, or nil when none (or an unreadable one) is saved.
    static func buttonPlacement(forDisplay uuid: String) -> ButtonPlacement? {
        let all = UserDefaults.standard.dictionary(forKey: buttonPlacementsKey) ?? [:]
        guard let entry = all[uuid] as? [String: Any], let x = entry["xFraction"] as? Double,
              let edge = (entry["edge"] as? String).flatMap(ButtonEdge.init(rawValue:)) else { return nil }
        let y = entry["yFraction"] as? Double ?? (edge == .top ? 1 : 0)
        return ButtonPlacement(xFraction: x, yFraction: y, edge: edge)
    }

    /// Saves `placement` for the display `uuid` and makes it the button's display.
    static func setButtonPlacement(_ placement: ButtonPlacement, forDisplay uuid: String) {
        let defaults = UserDefaults.standard
        var all = defaults.dictionary(forKey: buttonPlacementsKey) ?? [:]
        all[uuid] = ["xFraction": Double(placement.xFraction), "yFraction": Double(placement.yFraction),
                     "edge": placement.edge.rawValue]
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

    /// Whether the floating button shows; on by default (registered in `registerDefaults`).
    static let showFloatingButtonKey = "showFloatingButton"
    /// Wrap for all Source-mode and code tabs; the toolbar toggle writes it too. On by default (registered in
    /// `registerDefaults`).
    static let wordWrapKey = "wordWrap"

    static var showFloatingButton: Bool { UserDefaults.standard.bool(forKey: showFloatingButtonKey) }
    static var wordWrap: Bool { UserDefaults.standard.bool(forKey: wordWrapKey) }

    /// Defaults that apply until the user changes them; registered once at launch, never written.
    static func registerDefaults() {
        UserDefaults.standard.register(defaults: [
            // Fast tooltips for the whole app: 0.25 s instead of 1.5 s.
            initialToolTipDelayKey: 250,
            showFloatingButtonKey: true,
            wordWrapKey: true,
        ])
    }
}

/// Calls `onChange` on the main thread when one of `keys` changes in the standard defaults: from this app (Settings'
/// `@AppStorage`) or another process (`defaults write`), through KVO, so nothing polls. It may also fire when a value is
/// written unchanged; handlers compare. Stops at `deinit`.
final class DefaultsObserver: NSObject {
    private let keys: [String]
    private let onChange: @MainActor @Sendable (String) -> Void

    init(keys: [String], onChange: @escaping @MainActor @Sendable (String) -> Void) {
        self.keys = keys
        self.onChange = onChange
        super.init()
        for key in keys { UserDefaults.standard.addObserver(self, forKeyPath: key, options: [], context: nil) }
    }

    deinit {
        for key in keys { UserDefaults.standard.removeObserver(self, forKeyPath: key) }
    }

    override func observeValue(forKeyPath keyPath: String?, of object: Any?,
                               change: [NSKeyValueChangeKey: Any]?, context: UnsafeMutableRawPointer?) {
        guard let keyPath else { return }
        let onChange = onChange
        // A change from another process may be reported off the main thread.
        Task { @MainActor in onChange(keyPath) }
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
