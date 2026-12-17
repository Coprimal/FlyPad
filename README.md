<div align="center">

<img src="assets/logo.png" width="128" alt="FlyPad logo">

# FlyPad

A floating scratchpad for code and Markdown, always one click away on macOS.

[![Download](https://img.shields.io/badge/Download-macOS-black?style=for-the-badge&logo=apple)](https://github.com/Coprimal/FlyPad/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue?style=for-the-badge)](LICENSE)

<img src="website/poster.gif" width="800" alt="FlyPad opening over a full-size Safari window: a click on the floating button shows the panel, a quick checklist and a code block are typed in, and a second click hides it">

<sub>The background is blurred and dimmed in this demo to keep the focus on FlyPad. On your Mac, the windows behind it stay as they are.</sub>

</div>

> FlyPad is in early development: there is no release yet.

## Features

- A small button that floats above every window. Drag it anywhere along the bottom or top edge of the screen.
- Click it to open a panel with a WYSIWYG Markdown editor. Type ```` ``` ```` and press Enter to get a code block.
- Code blocks with syntax highlighting, a copy button and their own word-wrap toggle (off by default).
- Word wrap in the editor is on by default; toggle it at any time.
- Syntax highlighting for common code files (Swift, Python, JavaScript, TypeScript, Rust, Go, JSON, YAML, shell and more).
- Tabs, one file per tab. Drop files on the panel to open them in new tabs.
- Untitled tabs are saved on their own, so they survive quitting FlyPad and restarting the Mac.
- Open files reload when another app changes them.
- A menu bar icon while FlyPad runs; Settings opens in a tab.

## Install

There is no release yet. Once there is, download the `.dmg` from [Releases](https://github.com/Coprimal/FlyPad/releases/latest)
and drag FlyPad to `/Applications`, or install it with [Homebrew](https://brew.sh):

```sh
brew install --cask coprimal/tap/flypad
```

## Requirements

- macOS 15 or later, on Apple silicon or Intel.

## Build

Needs Xcode 27, [XcodeGen](https://github.com/yonaskolb/XcodeGen) and Node 22 (only to rebuild the web editor).

```sh
xcodegen generate
xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug build
```

Without the Developer ID certificate, add `CODE_SIGN_IDENTITY=- CODE_SIGN_STYLE=Automatic DEVELOPMENT_TEAM=`. More in [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[MIT](LICENSE)
