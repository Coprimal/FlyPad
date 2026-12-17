import AppKit

/// The standard macOS About window (name, version, copyright, credits), shared by the status menu and the floating
/// button's menu.
@MainActor
enum AboutPanel {
    static let repositoryURL = "https://github.com/Coprimal/FlyPad"
    static let authorURL = "https://coprimal.dev"

    static func show() {
        NSApp.activate()
        NSApp.orderFrontStandardAboutPanel(options: [
            .credits: credits(),
            NSApplication.AboutPanelOptionKey(rawValue: "Copyright"): "© 2026 Coprimal",
        ])
        // The editor panel floats: keep the About window above it.
        for window in NSApp.windows where window.isVisible && String(describing: type(of: window)).contains("About") {
            window.level = .floating
        }
    }

    private static func credits() -> NSAttributedString {
        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = .center
        paragraph.lineSpacing = 2
        let attributes: [NSAttributedString.Key: Any] = [
            .font: NSFont.systemFont(ofSize: NSFont.smallSystemFontSize),
            .foregroundColor: NSColor.secondaryLabelColor,
            .paragraphStyle: paragraph,
        ]
        let text = NSMutableAttributedString()
        func line(_ label: String, _ value: String, link: String? = nil) {
            text.append(NSAttributedString(string: "\(label): ", attributes: attributes))
            var valueAttributes = attributes
            if let link {
                valueAttributes[.link] = URL(string: link)
                valueAttributes[.foregroundColor] = NSColor.linkColor
            }
            text.append(NSAttributedString(string: value, attributes: valueAttributes))
        }
        line("Author", "Coprimal", link: authorURL)
        text.append(NSAttributedString(string: "\n", attributes: attributes))
        line("GitHub", "Coprimal/FlyPad", link: repositoryURL)
        text.append(NSAttributedString(string: "\n", attributes: attributes))
        line("License", "MIT", link: repositoryURL + "/blob/main/LICENSE")
        return text
    }
}
