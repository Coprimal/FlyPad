// The floating button: a small always-on-top panel, anywhere on the screen, that opens the editor panel.
import AppKit
import ImageIO
import os

/// The floating button: a borderless, non-activating panel showing the logo on a light disc, on every Space and over
/// full-screen apps. A press that moves less than `clickSlop` is a click (`onClick`); a longer one drags the button
/// freely (`onDragStart` fires once), and on mouse-up it stays where it was dropped, kept inside the screen under the
/// cursor, Dock strip included (`EdgeSnap`), and saves the placement for that display (`Preferences`). It sits on the display it was last dropped
/// on, or on the main display (bottom-right by default), and is re-placed when the screens change. A right click opens
/// a menu with About FlyPad and Quit FlyPad.
///
/// Static: the picture is rendered once into a bitmap held by one layer; no timer, no animation.
@MainActor
final class FloatingButton: NSObject {
    static let size = CGSize(width: 44, height: 44)
    /// Movement under this, in points, between press and release is a click.
    static let clickSlop: CGFloat = 3

    /// A click on the button. Task 3.3 wires the panel toggle here.
    var onClick: (() -> Void)?
    /// A drag starts (the press moved `clickSlop` or more). An open panel goes along with the button.
    var onDragStart: (() -> Void)?
    /// The dragged button followed the cursor (not called while the panel's tab row moves it).
    var onDragMove: (() -> Void)?
    /// The dragged button was dropped.
    var onDragEnd: (() -> Void)?

    /// The button's frame in screen coordinates.
    var frame: CGRect { panel.frame }
    /// The button's side of the panel (as last placed or dropped).
    private(set) var edge: ButtonEdge = ButtonPlacement.defaultPlacement.edge
    /// The visible frame of the screen the button sits on.
    private(set) var visibleFrame: CGRect = .zero

    private let panel: ButtonPanel
    private var screenObserverAdded = false

    override init() {
        panel = ButtonPanel(
            contentRect: CGRect(origin: .zero, size: Self.size),
            styleMask: [.nonactivatingPanel, .borderless], backing: .buffered, defer: false)
        panel.isFloatingPanel = true
        // After `isFloatingPanel`, which sets its own level.
        panel.level = .statusBar
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        panel.hidesOnDeactivate = false
        panel.isReleasedWhenClosed = false
        panel.isOpaque = false
        panel.backgroundColor = .clear
        // The shadow is part of the picture.
        panel.hasShadow = false
        panel.isMovable = false
        panel.animationBehavior = .none
        let view = ButtonView(frame: CGRect(origin: .zero, size: Self.size))
        panel.contentView = view
        super.init()
        view.onClick = { [weak self] in self?.click() }
        view.onDragStart = { [weak self] in self?.dragStarted() }
        view.onDrag = { [weak self] origin in
            self?.drag(to: origin)
            self?.onDragMove?()
        }
        view.onDrop = { [weak self] in
            self?.drop()
            self?.onDragEnd?()
        }
    }

    /// Places the button on its display and starts following screen changes. It is on screen unless `isHidden`.
    func show() {
        if !screenObserverAdded {
            NotificationCenter.default.addObserver(
                self, selector: #selector(screensChanged),
                name: NSApplication.didChangeScreenParametersNotification, object: nil)
            screenObserverAdded = true
        }
        place()
        applyVisibility()
    }

    /// The `showFloatingButton` setting, turned off. A hidden button is still placed and follows screen changes, so
    /// the panel (hotkey, status menu) opens where the button would be.
    var isHidden = false {
        didSet {
            guard isHidden != oldValue, screenObserverAdded else { return }
            applyVisibility()
        }
    }

    private func applyVisibility() {
        if isHidden {
            panel.orderOut(nil)
            Log.panel.notice("button hidden")
        } else {
            panel.orderFrontRegardless()
            Log.panel.notice("button shown")
        }
    }

    /// Hides the button and stops following screen changes; `show()` brings it back.
    func remove() {
        if screenObserverAdded {
            NotificationCenter.default.removeObserver(
                self, name: NSApplication.didChangeScreenParametersNotification, object: nil)
            screenObserverAdded = false
        }
        panel.orderOut(nil)
    }

    // MARK: Placement

    @objc private func screensChanged(_ notification: Notification) {
        place()
    }

    /// Puts the button at its saved placement on its display: the display it was last dropped on while it is
    /// connected, else the main display; the default placement where none is saved.
    private func place() {
        let screens = NSScreen.screens
        guard let main = screens.first else { return }
        let saved = Preferences.buttonDisplay
        let screen = screens.first { $0.displayUUID == saved && saved != nil } ?? main
        let placement = screen.displayUUID.flatMap(Preferences.buttonPlacement(forDisplay:))
            ?? .defaultPlacement
        apply(placement, on: screen)
    }

    private func apply(_ placement: ButtonPlacement, on screen: NSScreen) {
        let visible = screen.visibleFrame
        let frame = EdgeSnap.buttonFrame(for: placement, buttonSize: Self.size, in: visible,
                                         limit: EdgeSnap.buttonArea(screen: screen.frame, visible: visible))
        panel.setFrame(frame, display: true)
        edge = placement.edge
        visibleFrame = visible
        Log.panel.notice("""
            button placed edge=\(placement.edge.rawValue, privacy: .public) \
            frame=\(NSStringFromRect(frame), privacy: .public) \
            visible=\(NSStringFromRect(visible), privacy: .public)
            """)
    }

    // MARK: Click and drag

    private func click() {
        Log.panel.notice("button clicked")
        onClick?()
    }

    private func dragStarted() {
        Log.panel.notice("button drag started")
        onDragStart?()
    }

    /// Follows the cursor, kept inside the screen under it, Dock strip included, below the menu bar. Also used while
    /// the panel's tab row moves the panel (`PanelController`).
    func drag(to origin: CGPoint) {
        var frame = CGRect(origin: origin, size: Self.size)
        if let screen = screenUnderCursor() {
            frame = EdgeSnap.clamp(frame, to: EdgeSnap.buttonArea(screen: screen.frame, visible: screen.visibleFrame))
        }
        panel.setFrameOrigin(frame.origin)
    }

    /// Stays where it is, kept `EdgeSnap.screenInset` inside the screen under the cursor, on `edge` of the panel (when
    /// nil, the side facing the screen's middle), and saves the placement for that display.
    func drop(edge: ButtonEdge? = nil) {
        guard let screen = screenUnderCursor() ?? NSScreen.screens.first else { return }
        let visible = screen.visibleFrame
        let placement = EdgeSnap.placement(droppedFrame: panel.frame, in: visible, edge: edge,
                                           limit: EdgeSnap.buttonArea(screen: screen.frame, visible: visible))
        if let uuid = screen.displayUUID {
            Preferences.setButtonPlacement(placement, forDisplay: uuid)
        }
        apply(placement, on: screen)
    }

    /// The screen whose frame holds the cursor; the one holding the button's centre at the screens' outer edges.
    private func screenUnderCursor() -> NSScreen? {
        let mouse = NSEvent.mouseLocation
        let center = CGPoint(x: panel.frame.midX, y: panel.frame.midY)
        return NSScreen.screens.first { NSMouseInRect(mouse, $0.frame, false) }
            ?? NSScreen.screens.first { $0.frame.contains(center) }
    }
}

/// Never key or main: a press on the button leaves the keyboard focus where it is.
private final class ButtonPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

/// The button's content: one static layer holding the pre-rendered picture, and the press tracking. A press shrinks
/// the picture at once and a release springs it back (Reduce Motion: it dims instead); nothing moves while idle.
private final class ButtonView: NSView {
    var onClick: (() -> Void)?
    var onDragStart: (() -> Void)?
    /// The window origin the cursor asks for, in screen coordinates.
    var onDrag: ((CGPoint) -> Void)?
    var onDrop: (() -> Void)?

    /// The cursor and the window origin at the press, in screen coordinates.
    private var pressMouse: CGPoint?
    private var pressOrigin: CGPoint = .zero
    private var dragging = false
    private let picture = CALayer()
    private static let pressedScale: CGFloat = 0.86

    override init(frame: CGRect) {
        super.init(frame: frame)
        wantsLayer = true
        let scale = NSScreen.screens.map(\.backingScaleFactor).max() ?? 2
        picture.frame = bounds
        picture.contentsScale = scale
        picture.contentsGravity = .resizeAspect
        picture.contents = Self.renderPicture(size: frame.size, scale: scale)
        layer?.addSublayer(picture)
        setAccessibilityElement(true)
        setAccessibilityRole(.button)
        setAccessibilityLabel("FlyPad")
        // AppKit opens it on a right click or a Control-click.
        let menu = NSMenu()
        menu.addItem(withTitle: "About FlyPad", action: #selector(showAbout), keyEquivalent: "").target = self
        menu.addItem(.separator())
        menu.addItem(withTitle: "Quit FlyPad", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "")
            .target = NSApp
        self.menu = menu
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) { fatalError("init(coder:) is not used") }

    @objc private func showAbout() { AboutPanel.show() }

    /// The app is rarely active: the first press must reach the button.
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func mouseDown(with event: NSEvent) {
        pressMouse = NSEvent.mouseLocation
        pressOrigin = window?.frame.origin ?? .zero
        dragging = false
        setPressed(true)
    }

    override func mouseDragged(with event: NSEvent) {
        guard let pressMouse else { return }
        let mouse = NSEvent.mouseLocation
        let dx = mouse.x - pressMouse.x
        let dy = mouse.y - pressMouse.y
        if !dragging {
            guard hypot(dx, dy) >= FloatingButton.clickSlop else { return }
            dragging = true
            setPressed(false)
            onDragStart?()
        }
        onDrag?(CGPoint(x: pressOrigin.x + dx, y: pressOrigin.y + dy))
    }

    override func mouseUp(with event: NSEvent) {
        guard pressMouse != nil else { return }
        pressMouse = nil
        if dragging {
            dragging = false
            onDrop?()
        } else {
            setPressed(false)
            onClick?()
        }
    }

    /// Shrinks the picture on a press (quick ease-out) and springs it back on release.
    private func setPressed(_ pressed: Bool) {
        if NSWorkspace.shared.accessibilityDisplayShouldReduceMotion {
            CATransaction.begin()
            CATransaction.setDisableActions(true)
            picture.opacity = pressed ? 0.7 : 1
            CATransaction.commit()
            return
        }
        let from = picture.presentation()?.value(forKeyPath: "transform.scale") as? CGFloat
            ?? (pressed ? 1 : Self.pressedScale)
        let to: CGFloat = pressed ? Self.pressedScale : 1
        let animation: CABasicAnimation
        if pressed {
            animation = CABasicAnimation(keyPath: "transform.scale")
            animation.duration = 0.08
            animation.timingFunction = CAMediaTimingFunction(name: .easeOut)
        } else {
            let spring = CASpringAnimation(keyPath: "transform.scale")
            spring.mass = 1
            spring.stiffness = 420
            spring.damping = 18
            spring.duration = spring.settlingDuration
            animation = spring
        }
        animation.fromValue = from
        animation.toValue = to
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        picture.transform = CATransform3DMakeScale(to, to, 1)
        CATransaction.commit()
        picture.add(animation, forKey: "press")
    }

    override func accessibilityPerformPress() -> Bool {
        onClick?()
        return true
    }

    /// The logo on a light disc with a soft shadow, rendered once at `scale`. The disc keeps the blue logo visible
    /// over any wallpaper and gives the whole circle a hit area (fully transparent pixels let clicks through).
    private static func renderPicture(size: CGSize, scale: CGFloat) -> CGImage? {
        let width = Int(size.width * scale)
        let height = Int(size.height * scale)
        guard let context = CGContext(
            data: nil, width: width, height: height, bitsPerComponent: 8, bytesPerRow: 0,
            space: CGColorSpace(name: CGColorSpace.sRGB) ?? CGColorSpaceCreateDeviceRGB(),
            bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
        context.scaleBy(x: scale, y: scale)
        let bounds = CGRect(origin: .zero, size: size)
        // Room for the shadow inside the window.
        let disc = bounds.insetBy(dx: 4, dy: 4)

        // Shadow offsets and blur are in device pixels, not affected by the scale.
        context.saveGState()
        context.setShadow(offset: CGSize(width: 0, height: -1 * scale), blur: 3 * scale,
                          color: CGColor(gray: 0, alpha: 0.35))
        context.setFillColor(CGColor(gray: 1, alpha: 0.95))
        context.fillEllipse(in: disc)
        context.restoreGState()
        context.setStrokeColor(CGColor(gray: 0, alpha: 0.1))
        context.setLineWidth(0.5)
        context.strokeEllipse(in: disc.insetBy(dx: 0.25, dy: 0.25))

        // The logo file has its own transparent margin, so a small inset keeps it clear of the disc's edge.
        let logoRect = disc.insetBy(dx: 2, dy: 2)
        if let logo = loadLogo(maxPixelSize: Int(logoRect.width * scale)) {
            context.interpolationQuality = .high
            context.draw(logo, in: logoRect)
        }
        return context.makeImage()
    }

    /// The bundled colour logo, decoded straight to `maxPixelSize` (the file is far larger).
    private static func loadLogo(maxPixelSize: Int) -> CGImage? {
        guard let url = Bundle.main.url(forResource: "logo", withExtension: "png"),
              let source = CGImageSourceCreateWithURL(url as CFURL, nil) else { return nil }
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceThumbnailMaxPixelSize: maxPixelSize,
            kCGImageSourceCreateThumbnailWithTransform: true,
        ]
        return CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary)
    }
}

private extension NSScreen {
    /// The display's UUID, stable across reboots and reconnections (the display ID is not).
    var displayUUID: String? {
        guard let number = deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber,
              let uuid = CGDisplayCreateUUIDFromDisplayID(number.uint32Value)?.takeRetainedValue() else { return nil }
        return CFUUIDCreateString(nil, uuid) as String?
    }
}
