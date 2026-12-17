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
    /// Pinned tabs sit first in the tab bar and cannot be closed from the UI.
    var pinned = false
    /// An untitled tab's title set with Rename; nil: the automatic title (first heading or line, else "Untitled N").
    var customTitle: String?

    init(id: UUID = UUID(), kind: Kind, path: String? = nil, mode: Mode? = nil, title: String = "",
         state: State = .ok, pinned: Bool = false, customTitle: String? = nil) {
        self.id = id
        self.kind = kind
        self.path = path
        self.mode = mode
        self.title = title
        self.state = state
        self.pinned = pinned
        self.customTitle = customTitle
    }

    // The session keeps only what rebuilds the tab: the title comes from the text and the state from re-reading the
    // file at launch, so both are left out and decode to their defaults.
    private enum CodingKeys: String, CodingKey {
        case id, kind, path, mode, pinned, customTitle
    }

    /// `pinned` and `customTitle` are optional, so a session written before they existed still loads (a synthesized
    /// decoder would throw and lose the whole tab list).
    init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        id = try container.decode(UUID.self, forKey: .id)
        kind = try container.decode(Kind.self, forKey: .kind)
        path = try container.decodeIfPresent(String.self, forKey: .path)
        mode = try container.decodeIfPresent(Mode.self, forKey: .mode)
        pinned = try container.decodeIfPresent(Bool.self, forKey: .pinned) ?? false
        customTitle = try container.decodeIfPresent(String.self, forKey: .customTitle)
    }

    /// Writes `pinned` only when true and `customTitle` only when set.
    func encode(to encoder: Encoder) throws {
        var container = encoder.container(keyedBy: CodingKeys.self)
        try container.encode(id, forKey: .id)
        try container.encode(kind, forKey: .kind)
        try container.encodeIfPresent(path, forKey: .path)
        try container.encodeIfPresent(mode, forKey: .mode)
        if pinned { try container.encode(true, forKey: .pinned) }
        try container.encodeIfPresent(customTitle, forKey: .customTitle)
    }
}
