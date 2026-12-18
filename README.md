<div align="center">

<img src="assets/logo.png" width="128" alt="FlyPad logo">

# FlyPad

A floating scratchpad for code and Markdown, always one click away on macOS and Windows.

[![Download for macOS](https://img.shields.io/badge/Download-macOS-black?style=for-the-badge&logo=apple)](https://github.com/Coprimal/FlyPad/releases/latest)
[![Download for Windows](https://img.shields.io/badge/Download-Windows-0078D4?style=for-the-badge&logo=windows)](https://github.com/Coprimal/FlyPad/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue?style=for-the-badge)](LICENSE)

<img src="website/poster.gif" width="800" alt="FlyPad opening over a full-size Safari window: a click on the floating button shows the panel, a quick checklist and a code block are typed in, and a second click hides it">

<sub>The background is blurred and dimmed in this demo to keep the focus on FlyPad. On your computer, the windows behind it stay as they are.</sub>

</div>

## Features

- A small button that floats above every window. Drag it along the bottom or top edge of the screen.
- Click it to open a WYSIWYG Markdown editor. Type ```` ``` ```` and press Enter for a code block.
- Syntax highlighting, a copy button and word wrap for code blocks.
- Tabs, one file per tab. Drop files on the panel to open them.
- Untitled tabs are saved on their own and survive quitting and restarts.
- Open files reload when another app changes them.

## Install

**macOS:** download the `.dmg` from [Releases](https://github.com/Coprimal/FlyPad/releases/latest), or:

```sh
brew install --cask coprimal/tap/flypad
```

Needs macOS 15 or later (Apple silicon or Intel).

**Windows:** download `FlyPad-win-x64-Setup.exe` (most PCs) or `FlyPad-win-arm64-Setup.exe` (Arm PCs) from [Releases](https://github.com/Coprimal/FlyPad/releases/latest). It installs for your user only, no administrator rights. `FlyPad-win-<arch>-Portable.zip` needs no install. FlyPad is not code-signed yet, so SmartScreen asks once: click **More info**, then **Run anyway**.

Needs Windows 10 (1809) or later, x64 or Arm64; tested on Windows 11. Shortcuts use Ctrl where macOS uses Cmd.

## Build

macOS needs Xcode 27 and [XcodeGen](https://github.com/yonaskolb/XcodeGen). See [CONTRIBUTING.md](CONTRIBUTING.md); the Windows version is in [windows/README.md](windows/README.md).

```sh
xcodegen generate
xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug build
```

## License

[MIT](LICENSE)
