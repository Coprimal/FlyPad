# Changelog

All notable changes to FlyPad are listed here. `scripts/publish-release.sh` uses the `## [X.Y.Z]` section of the version being released as the GitHub Release notes.

## [Unreleased]

## [0.4.1] - 2026-12-29

### Fixed
- Reopening the panel keeps the scroll position of the file you were reading, also after the panel was hidden for a long time. It used to go back to the top.

## [0.4.0] - 2026-12-22

### Added
- Open Folder (⇧⌘O): a whole folder opens in an Explorer sidebar on the left, as in VS Code. ⇧⌘E (or the button at the left of the tab row) shows or hides the sidebar; the sidebar takes its width from the editor, the panel keeps its size, and its divider can be dragged.
- Preview tabs: a single click on a file opens it in an italic preview tab that the next single click replaces. A double click, the first edit, pinning, Save As, a rename or a move keeps it.
- File operations in the sidebar: New File, New Folder, inline rename, Delete (to the Trash), drag-and-drop move, Copy, Cut and Paste, Copy Path, Copy Relative Path and Reveal in Finder. Typing filters the tree, and it refreshes when files change on disk.
- Colored file-type icons in the sidebar, from the Material Icon Theme.
- Search in the open folder (⇧⌘F), as in VS Code: Match Case, Whole Word and regular expressions, files to include and exclude, and "Use Exclude Settings and Ignore Files" (.gitignore files, node_modules and version-control folders such as .git). Results are grouped by file and update as you type; a click opens the file as a preview at the match, a double click keeps the tab.

### Fixed
- Typing `---` in the editor now leaves the cursor on a new line below the horizontal rule.

## [0.3.2] - 2026-12-21

### Added
- Find and replace in the open tab, as in VS Code: ⌘F finds, ⌥⌘F also replaces, Enter and ⇧Enter (or ⌘G and ⇧⌘G) go to the next and previous match. Match Case (⌥⌘C), Match Whole Word (⌥⌘W) and regular expressions (⌥⌘R), Replace and Replace All (⌥⌘Enter). It works in WYSIWYG, inside code blocks, in Source mode and in code files. Esc closes it.

## [0.3.1] - 2026-12-20

### Changed
- The floating button can be dragged into the empty strip beside the Dock, below the usable screen area, where it used to stop at the Dock's top edge. Dropped over the Dock, it can cover its icons. The panel still opens inside the usable area.

## [0.3.0] - 2026-12-19

No changes on macOS; this version ships with the Windows and Linux updates.

## [0.2.1] - 2026-12-17

### Added
- About FlyPad: the standard macOS About window, with the version, author, GitHub repository and license. Open it from the menu bar icon or by right-clicking the floating button.

## [0.2.0] - 2026-12-17

### Added
- Drop files on the tab row to open them at that spot: a blue line shows where their tabs go.
- The toolbar shows the active file's path on its left.
- Right-click the floating button to quit FlyPad.
- ⌘S on an untitled tab opens the save sheet (File > Save…).

### Changed
- The floating button and the panel move anywhere on the screen, no longer only along the top or bottom edge. The panel opens next to the button, on the side with room.
- The toolbar and the editor reach the panel's edges; the toolbar band is darker, and so is the WYSIWYG/Source switch.
- Quotes are indented less.
- While an update waits, a green Update button shows next to New Tab, instead of in the toolbar.
- A real file is no longer saved as you type: ⌘S writes it. A tab with unsaved changes shows an orange dot in place of its close button; its changes are kept and come back after a relaunch.
- ⌘S on the tab of a missing file opens the save sheet, to save its text as a new file.
- Closing a file tab with unsaved changes asks to Save, Don't Save or Cancel.
- The tab of a missing file has its name struck through, instead of "Missing".
- Untitled tabs are named "Untitled 1", "Untitled 2", … instead of taking their first line as title. Rename still names them.

### Fixed
- Edits are saved on volumes whose free space macOS reports as 0, such as WebDAV servers and some small disks. They failed as if the disk was full.

### Removed
- The formatting toolbar that showed over selected text.

## [0.1.0] - 2026-12-17

### Added
- A small floating button that stays above every window. Drag it along the bottom or top edge of the screen; its place is kept per display.
- Click it, or press the global hotkey ⌃⇧Space, to open a glass panel with the editor.
- Tabs, one file per tab. Drop files on the panel to open them in new tabs.
- Close a tab with ⌘W or a middle click on it. ⌘⇧T reopens the tabs you closed, the last one first (up to 20 per launch).
- Markdown files open in WYSIWYG or Source mode, chosen per tab. The default mode is a setting.
- Code files (Swift, Python, JavaScript, TypeScript, Rust, Go, JSON, YAML, shell and more) open with syntax highlighting.
- Code blocks in Markdown have syntax highlighting, a copy button and their own word-wrap toggle (off by default).
- Word wrap is on by default; toggle it from the panel toolbar or in Settings.
- Edits are saved on their own, a moment after you stop typing.
- Open files reload when another app changes them. A deleted or moved file keeps its tab, marked "Missing", with its last text.
- Untitled tabs and the open tabs are restored after quitting FlyPad or restarting the Mac.
- Settings opens in a tab: floating button, global hotkey, default Markdown mode, word wrap, theme, launch at login and update checks.
- A menu bar icon with Show/Hide Panel, New Tab, Settings, Check for Updates and Quit.
- Updates through Sparkle, checked daily in the background. When one is available, the menu bar icon gets a download badge and the panel shows an Update button, with no dialog.
