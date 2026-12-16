// One tab's document. Pure Foundation (compiled into the test target).
import Foundation

struct Document: Identifiable, Equatable, Codable, Sendable {
    enum Kind: String, Codable, Sendable {
        /// An untitled tab whose text lives in `<base>/Scratch/<id>.md`.
        case scratch
        /// A real file at `path`.
        case file
        /// The Settings tab.
        case settings
    }

    /// The Markdown editor's view. Meaningless (nil) for code files and the Settings tab.
    enum Mode: String, Codable, Sendable {
        case wysiwyg
        case source
    }

    enum UnavailableReason: String, Codable, Sendable {
        case notUTF8
        case tooLarge
        case unreadable
        /// Not there when opened or restored. A loaded file that disappears later is `State.missing` instead.
        case missing
    }

    enum State: Equatable, Codable, Sendable {
        case ok
        case missing
        case unavailable(UnavailableReason)
    }

    let id: UUID
    var kind: Kind
    /// The file's path, only for the `file` kind.
    var path: String?
    var mode: Mode?
    var title: String = ""
    var state: State = .ok

    init(id: UUID = UUID(), kind: Kind, path: String? = nil, mode: Mode? = nil, title: String = "",
         state: State = .ok) {
        self.id = id
        self.kind = kind
        self.path = path
        self.mode = mode
        self.title = title
        self.state = state
    }

    // The session keeps only what rebuilds the tab: the title comes from the text and the state from re-reading the
    // file at launch, so both are left out and decode to their defaults.
    private enum CodingKeys: String, CodingKey {
        case id, kind, path, mode
    }
}
