# Changelog

All notable changes to FlyPad for Windows are documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). macOS and Windows share one version and one GitHub release:
each version has a section here and one with the same `## [X.Y.Z] - YYYY-MM-DD` heading in `../CHANGELOG.md`, and
`scripts/publish-release.sh` puts both in the release body (this one under `## Windows`).

## [Unreleased]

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
