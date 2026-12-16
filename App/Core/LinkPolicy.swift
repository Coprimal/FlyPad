// Which links from the editor page may open outside FlyPad. Pure Foundation (compiled into the test target).
import Foundation

/// A link the editor posts (`openLink{url}`, the raw href) reaches `NSWorkspace` only when this allows it: http and
/// https with a host, mailto with an address. Everything else (`file:`, `javascript:`, `data:`, custom schemes,
/// relative links, hrefs with whitespace or control characters) is refused.
enum LinkPolicy {
    enum Decision: Equatable {
        case open(URL)
        /// `scheme` is for the log only: the lowercased scheme, or `none` when the href has no valid one.
        case refuse(scheme: String)
    }

    static func decide(_ href: String) -> Decision {
        // On the raw string: `URL(string:)` would percent-encode these instead of failing.
        let forbidden = CharacterSet.whitespacesAndNewlines.union(.controlCharacters).union(.illegalCharacters)
        guard !href.unicodeScalars.contains(where: forbidden.contains) else {
            return .refuse(scheme: scheme(of: href))
        }
        guard let components = URLComponents(string: href), let scheme = components.scheme?.lowercased(),
              let url = URL(string: href, encodingInvalidCharacters: false) else {
            return .refuse(scheme: scheme(of: href))
        }
        switch scheme {
        case "http", "https":
            guard let host = components.host, !host.isEmpty else { return .refuse(scheme: scheme) }
        case "mailto":
            guard !components.path.isEmpty else { return .refuse(scheme: scheme) }
        default:
            return .refuse(scheme: scheme)
        }
        return .open(url)
    }

    /// The href's scheme, lowercased, or `none`. Never the rest of the href (it may be user text).
    private static func scheme(of href: String) -> String {
        guard let colon = href.firstIndex(of: ":") else { return "none" }
        let candidate = href[..<colon]
        let valid = candidate.first?.isASCII == true && candidate.first?.isLetter == true
            && candidate.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber || "+-.".contains($0)) }
        return valid ? candidate.lowercased() : "none"
    }
}
