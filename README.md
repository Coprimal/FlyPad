<div align="center">

<img src="assets/logo.png" width="128" alt="FlyPad logo">

# FlyPad

A floating scratchpad for code and Markdown, always one click away on macOS, Windows and Linux.

[![Download for macOS](https://img.shields.io/badge/Download-macOS-black?style=for-the-badge&logo=apple)](https://github.com/Coprimal/FlyPad/releases/latest)
[![Download for Windows](https://img.shields.io/badge/Download-Windows-0078D4?style=for-the-badge&logo=windows)](https://github.com/Coprimal/FlyPad/releases/latest)
[![Download for Linux](https://img.shields.io/badge/Download-Linux-FCC624?style=for-the-badge&logo=linux&logoColor=black)](https://github.com/Coprimal/FlyPad/releases/latest)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue?style=for-the-badge)](LICENSE)

<img src="website/poster.gif" width="800" alt="FlyPad opening over a full-size Safari window: a click on the floating button shows the panel, a quick checklist and a code block are typed in, and a second click hides it">

<sub>The background is blurred and dimmed in this demo to keep the focus on FlyPad. On your computer, the windows behind it stay as they are.</sub>

</div>

## Features

- A small button that floats above every window. Drag it along the bottom or top edge of the screen.
- Click it to open a WYSIWYG Markdown editor. Type ```` ``` ```` and press Enter for a code block.
- Syntax highlighting, a copy button and word wrap for code blocks.
- Find and replace with Cmd+F (Ctrl+F on Windows and Linux): match case, whole word and regular expressions, as in VS Code.
- Tabs, one file per tab. Drop files on the panel to open them.
- Open a folder in a VS Code-style Explorer sidebar with preview tabs and file operations: Shift+Cmd+O opens a folder and Shift+Cmd+E shows or hides the sidebar (Ctrl+Shift+O and Ctrl+Shift+E on Windows and Linux).
- Colored file-type icons, and Search in the open folder as in VS Code with Shift+Cmd+F (Ctrl+Shift+F on Windows and Linux).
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

**Linux:** download from [Releases](https://github.com/Coprimal/FlyPad/releases/latest), or use apt.

- **AppImage:** download `FlyPad-<version>-x86_64.AppImage` or `FlyPad-<version>-aarch64.AppImage`, run `chmod +x` on it, then run it. It updates itself from a signed feed.
- **.deb:** `sudo apt install ./flypad_<version>_<arch>.deb` (`amd64` or `arm64`). It adds the apt source, so later versions arrive with `apt upgrade`.
- **apt:**

```sh
sudo install -d -m 0755 /etc/apt/keyrings && sudo curl -fsSL https://apt.coprimal.dev/flypad/flypad-archive-keyring.pgp -o /etc/apt/keyrings/flypad-archive-keyring.pgp
sudo curl -fsSL https://apt.coprimal.dev/flypad/flypad.sources -o /etc/apt/sources.list.d/flypad.sources
sudo apt update && sudo apt install flypad
```

Needs Ubuntu 24.04 or later with GNOME (tested on 24.04 and 26.04), x86_64 or aarch64. It runs through XWayland on Wayland sessions. On stock GNOME the tray icon needs the AppIndicator extension. Shortcuts use Ctrl where macOS uses Cmd.

Known differences on Linux:

- The button and the panel run under XWayland.
- An outside click hides the panel through focus loss, unless the panel is pinned.
- The global shortcut goes through the desktop portal, which needs a recent GNOME (for example 26.04). Otherwise Settings explains how to bind a custom shortcut to `flypad --toggle`.
- Closing a non-empty untitled tab moves its file to the trash.

## Build

macOS needs Xcode 27 and [XcodeGen](https://github.com/yonaskolb/XcodeGen). See [CONTRIBUTING.md](CONTRIBUTING.md); the Windows version is in [windows/README.md](windows/README.md) and the Linux version in [linux/README.md](linux/README.md).

```sh
xcodegen generate
xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug build
```

## License

[MIT](LICENSE)

## More apps from Coprimal

[Histq](https://histq.coprimal.dev) · [Dblore](https://dblore.coprimal.dev) · [Dotlore](https://dotlore.coprimal.dev) · [EchoDiar](https://echodiar.coprimal.dev) · [PopGuy](https://popguy.coprimal.dev) · [Memlore](https://memlore.app) · [Xpense](https://xpense.coprimal.dev) · [LocalChat](https://localchat.coprimal.dev) · [Coding Friend](https://cf.coprimal.dev) · [face-grouper](https://github.com/Coprimal/face-grouper) · [CmdTab](https://github.com/Coprimal/CmdTab) · [SimpleMapper](https://github.com/Coprimal/SimpleMapper) · [OpenDisplay](https://github.com/Coprimal/OpenDisplay) · [FastMoji](https://github.com/Coprimal/FastMoji) · [SegDown](https://github.com/Coprimal/SegDown) · [Quick Clear](https://github.com/Coprimal/quick-clear-chrome)
