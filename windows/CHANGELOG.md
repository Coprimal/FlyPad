# Changelog

All notable changes to FlyPad for Windows are documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). macOS and Windows share one version and one GitHub release:
each version has a section here and one with the same `## [X.Y.Z] - YYYY-MM-DD` heading in `../CHANGELOG.md`, and
`scripts/publish-release.sh` puts both in the release body (this one under `## Windows`).

## [Unreleased]

## [0.4.1] - 2026-12-29

### Fixed
- Reopening the panel keeps the scroll position of the file you were reading. It used to go back to the top.

## [0.4.0] - 2026-12-22

### Added
- Open Folder (Ctrl+Shift+O): a whole folder opens in an Explorer sidebar on the left, as in VS Code. Ctrl+Shift+E (or the button at the left of the tab row) shows or hides the sidebar; the sidebar takes its width from the editor, the panel keeps its size, and its divider can be dragged.
- Preview tabs: a single click on a file opens it in an italic preview tab that the next single click replaces. A double click, the first edit, pinning, Save As, a rename or a move keeps it.
- File operations in the sidebar: New File, New Folder, rename (F2), Delete (to the Recycle Bin), drag-and-drop move, Copy, Cut and Paste, Copy Path, Copy Relative Path and Reveal in File Explorer. Enter opens the selected file, typing filters the tree, and it refreshes when files change on disk.
- Colored file-type icons in the sidebar, from the Material Icon Theme.
- Search in the open folder (Ctrl+Shift+F), as in VS Code: Match Case, Whole Word and regular expressions, files to include and exclude, and "Use Exclude Settings and Ignore Files" (.gitignore files, node_modules and version-control folders such as .git). Results are grouped by file and update as you type; a click opens the file as a preview at the match, a double click or Enter keeps the tab.

### Fixed
- Typing `---` in the editor now leaves the cursor on a new line below the horizontal rule.

## [0.3.2] - 2026-12-21

### Added
- Find and replace in the open tab, as in VS Code: Ctrl+F finds, Ctrl+H also replaces, Enter and Shift+Enter (or F3 and Shift+F3) go to the next and previous match. Match Case (Alt+C), Match Whole Word (Alt+W) and regular expressions (Alt+R), Replace and Replace All (Ctrl+Alt+Enter). It works in WYSIWYG, inside code blocks, in Source mode and in code files. Esc closes it.

## [0.3.1] - 2026-12-20

### Changed
- The floating button can be dragged onto the taskbar's strip, below the usable screen area, where it used to stop at the taskbar's top edge. Dropped over the taskbar, it can cover its icons. The panel still opens inside the usable area.

## [0.3.0] - 2026-12-19

### Added
- FlyPad for Windows: the floating button and panel with tabs, the WYSIWYG and Source Markdown editor, and code blocks you can copy, like on macOS, with Ctrl in place of Cmd.
- Untitled tabs and unsaved changes survive quit and restart.
- Installer (`Setup.exe`, per user, no administrator rights) and Portable zip, for x64 and Arm64.
- Automatic updates from GitHub Releases.
