import AppKit

/// FlyPad's menu bar item: the template logo and a plain AppKit menu (Show/Hide Panel, New Tab, Settings…, About, Check for
/// Updates…, Quit FlyPad). While an update waits (`Updater.availableUpdateVersion`), the logo has a download badge at its
/// bottom-right corner and "Check for Updates…" reads "Update to FlyPad <version>…". `remove()` takes it out of the
/// menu bar.
@MainActor
final class StatusItemController: NSObject, NSMenuItemValidation {
    private let updater: Updater
    private let onTogglePanel: () -> Void
    private let onNewTab: () -> Void
    private let onShowSettings: () -> Void
    private let statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
    private let logo: NSImage?
    private var appearanceObservation: NSKeyValueObservation?
    private lazy var updatesItem = item("Check for Updates…", #selector(checkForUpdates))

    init(updater: Updater, onTogglePanel: @escaping () -> Void, onNewTab: @escaping () -> Void,
         onShowSettings: @escaping () -> Void) {
        self.updater = updater
        self.onTogglePanel = onTogglePanel
        self.onNewTab = onNewTab
        self.onShowSettings = onShowSettings
        // Template silhouette of the app logo (StatusIcon.png + @2x), so it follows the menu bar's light/dark tint.
        let logo = NSImage(named: "StatusIcon")
        logo?.isTemplate = true
        logo?.accessibilityDescription = "FlyPad"
        self.logo = logo
        super.init()
        let menu = NSMenu()
        menu.addItem(item("Show/Hide Panel", #selector(togglePanel)))
        menu.addItem(item("New Tab", #selector(newTab)))
        menu.addItem(item("Settings…", #selector(showSettings)))
        menu.addItem(.separator())
        menu.addItem(item("About FlyPad", #selector(showAbout)))
        menu.addItem(updatesItem)
        menu.addItem(.separator())
        menu.addItem(item("Quit FlyPad", #selector(quit), key: "q"))
        statusItem.menu = menu
        updater.onAvailableUpdateChange = { [weak self] in self?.refreshUpdateState() }
        // The badged logo is drawn in the menu bar's tint: redraw it when the menu bar turns light or dark.
        appearanceObservation = statusItem.button?.observe(\.effectiveAppearance) { [weak self] _, _ in
            MainActor.assumeIsolated { self?.refreshUpdateState() }
        }
        refreshUpdateState()
    }

    /// Takes the item out of the menu bar and drops its observers; the controller is done after this.
    func remove() {
        appearanceObservation?.invalidate()
        appearanceObservation = nil
        updater.onAvailableUpdateChange = nil
        NSStatusBar.system.removeStatusItem(statusItem)
    }

    /// The template logo and "Check for Updates…", or, while an update waits, the logo with a download badge at its
    /// bottom-right corner and "Update to FlyPad <version>…".
    private func refreshUpdateState() {
        guard let button = statusItem.button else { return }
        guard let version = updater.availableUpdateVersion, let logo else {
            button.image = logo
            button.setAccessibilityLabel("FlyPad")
            updatesItem.title = "Check for Updates…"
            return
        }
        // Read now: KVO redraws on every appearance change.
        let appearance = button.effectiveAppearance
        let badged = NSImage(size: logo.size, flipped: false) { rect in
            // A template image drawn here would come out black: fill its shape with the menu bar's text colour.
            appearance.performAsCurrentDrawingAppearance {
                let context = NSGraphicsContext.current?.cgContext
                context?.beginTransparencyLayer(auxiliaryInfo: nil)
                logo.draw(in: rect)
                NSColor.labelColor.setFill()
                rect.fill(using: .sourceAtop)
                context?.endTransparencyLayer()
            }
            let badge = NSRect(x: rect.maxX - 9, y: rect.minY, width: 9, height: 9)
            // A white disc, then a bold arrow in a deep green (the system green, 45 % of the way to black).
            NSColor.white.setFill()
            NSBezierPath(ovalIn: badge).fill()
            let green = NSColor.systemGreen.blended(withFraction: 0.45, of: .black) ?? .systemGreen
            let configuration = NSImage.SymbolConfiguration(pointSize: 9, weight: .black)
                .applying(NSImage.SymbolConfiguration(paletteColors: [green]))
            if let arrow = NSImage(systemSymbolName: "arrow.down", accessibilityDescription: nil)?
                .withSymbolConfiguration(configuration) {
                // Aspect-fit in the disc's inner square, centred.
                let inner = badge.insetBy(dx: 1, dy: 1)
                let size = arrow.size
                let scale = min(inner.width / size.width, inner.height / size.height)
                let fitted = NSSize(width: size.width * scale, height: size.height * scale)
                arrow.draw(in: NSRect(x: badge.midX - fitted.width / 2, y: badge.midY - fitted.height / 2,
                                      width: fitted.width, height: fitted.height))
            }
            return true
        }
        badged.accessibilityDescription = "FlyPad, update available"
        button.image = badged
        button.setAccessibilityLabel("FlyPad, update available")
        updatesItem.title = "Update to FlyPad \(version)…"
    }

    private func item(_ title: String, _ action: Selector, key: String = "") -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
        item.target = self
        return item
    }

    /// Runs each time the menu opens: the updates item is disabled while the updater is off.
    func validateMenuItem(_ menuItem: NSMenuItem) -> Bool {
        menuItem.action == #selector(checkForUpdates) ? updater.canCheck : true
    }

    @objc private func togglePanel() { onTogglePanel() }
    @objc private func newTab() { onNewTab() }
    @objc private func showSettings() { onShowSettings() }
    @objc private func showAbout() { AboutPanel.show() }
    @objc private func checkForUpdates() { updater.checkForUpdates() }
    @objc private func quit() { NSApp.terminate(nil) }
}
