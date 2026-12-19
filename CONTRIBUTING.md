# Contributing to FlyPad

## Setup

Needs macOS 15 or later, Xcode 27, [XcodeGen](https://github.com/yonaskolb/XcodeGen) and Node 22 (only for the web editor). The Xcode project is generated from `project.yml` and is not in git: run `xcodegen generate` again after you add, remove or move a file.

```sh
brew install xcodegen
xcodegen generate
xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug build
xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug test
```

Debug is signed with the maintainer's Developer ID. Without that certificate, add `CODE_SIGN_IDENTITY=- CODE_SIGN_STYLE=Automatic DEVELOPMENT_TEAM=` to both commands.

Tests are hostless: they compile `App/Core` (pure Foundation and CoreGraphics code) directly. Keep testable logic there.

## Editor bundle

The web editor (Milkdown Crepe and CodeMirror 6) is built from `editor/`. Its output in `App/EditorWeb/` is committed, so Xcode never runs npm. After a change in `editor/`, rebuild and commit sources and outputs together:

```sh
cd editor
npm ci
npm run check && npm run dedupe-check
npm run build
npm run smoke    # headless WebKit and Chromium; set PLAYWRIGHT_BROWSERS_PATH to a folder of your own
```

Install both browsers once with `npx playwright install webkit chromium` (into `PLAYWRIGHT_BROWSERS_PATH`, on the SSD for the maintainer). Chromium runs as the full Chrome for Testing build (`channel: chromium`), which is the closest to WebView2.

## Windows

The Windows app lives in `windows/` (C# on .NET 10, WinUI 3 and WebView2; see [windows/README.md](windows/README.md)). It builds only on Windows, so the maintainer builds it in a Windows VM:

- On a Mac, build and test the platform-free code with the .NET 10 SDK: `cd windows && dotnet test tests/FlyPad.Core.Tests/FlyPad.Core.Tests.csproj`.
- `windows/scripts/vm-build.sh` mirrors `windows/` to the Windows VM and builds (and with `-Test`, tests) it there. It takes the VM's lock `~/.vmpal-locks/windows-<VM>.lock`; exit 75 means the VM is busy, so wait and re-run.
- Build only in the Windows VM, and keep sources, caches and build output under `C:\Build\FlyPad\` there. Never clone or build in any other VM, and never touch a lock another session holds.
- The Windows version is `<Version>` in `windows/Directory.Build.props`; `scripts/bump-version.sh` keeps it equal to `MARKETING_VERSION`.
- A change to the shared editor (`editor/`, `App/EditorWeb`) must work on both platforms: run `npm run smoke`.

## Linux

The Linux app lives in `linux/` (C# on .NET 10, GTK 4, libadwaita and WebKitGTK 6; see [linux/README.md](linux/README.md)). On a Mac it only compiles; everything that runs on Linux runs in the Linux VMs:

- Build on the Mac: `~/.dotnet/dotnet build linux/FlyPad.Linux.slnx -c Debug -warnaserror`.
- `linux/scripts/buildvm.sh <arm64|amd64> gate` builds with `-warnaserror` and runs the tests in a Linux build VM; `publish` makes the self-contained build and `package` the AppImage and `.deb`. `linux/scripts/vm-deploy.sh` runs a build in the Linux test VM.
- Linux builds go only into the Linux build VMs through `buildvm.sh`, never into OrbStack or another VM. Every script takes `~/.vmpal-locks/linux.lock`; exit 75 means it is held, so wait and re-run, and release it when you are done (`linux/scripts/vmlock.sh release`).
- The Linux version is the shared `<Version>` (`scripts/bump-version.sh`).

## Project layout

```
App/             App delegate, menu bar, preferences, hotkey, updater
App/Core/        Pure logic, unit tested
App/Documents/   Tab store, file I/O, file watcher
App/Float/       Floating button and panel
App/Panel/       Tab bar, editor web view, Settings tab
App/EditorWeb/   Committed web editor bundle
editor/          Web editor sources
scripts/         Icon, debug, measurement and release scripts
Tests/           Unit tests
```

## Debugging

- **Launch arguments** (Debug only, see `App/DebugHooks.swift`): `-FlyPadDataDir <dir>` (scratch data folder), `-FlyPadNoHotkey YES`, `-FlyPadShowWithoutKey YES`, `-FlyPadOpenPanelOnLaunch YES`, `-FlyPadIdleReleaseSeconds <n>`.
- **debug-send**: `scripts/debug-send.swift` drives a running Debug build (`show`, `hide`, `newTab`, `insert <text>`, `open <path>`, `quit`, ...; full list at the top of the file). It is broadcast to every running Debug FlyPad.
- **Logs**: `/usr/bin/log stream --predicate 'subsystem == "com.math2it.flypad"'`
- **Icons**: `swift scripts/make-icons.swift` rebuilds the app and menu bar icons from `assets/logo.png`. Commit the outputs.
- **Restored files**: for files in Desktop, Documents, Downloads or iCloud Drive, macOS asks once for access at launch. If denied, the tab shows "This file cannot be read."

## Performance

FlyPad runs all day, so it must stay light and must not grow. `scripts/measure.sh` checks the budgets and prints PASS or FAIL (run `scripts/measure.sh --help`):

| Scenario | Budget |
| --- | --- |
| `idle` (panel never opened) | FlyPad ≤ 40 MB, CPU ≤ 0.1 %, no WebKit process |
| `idle-file` (one file tab, web view released) | CPU ≤ 0.1 %, ≤ 1 wakeup/s |
| `open` (panel open, 3 tabs) | FlyPad + WebKit ≤ 200 MB |
| `soak` (300 open/hide cycles) | WebKit at cycle 300 ≤ +20 % of cycle 30 |
| `release` (after the idle release) | FlyPad ≤ baseline + 10 MB |

`editor.js` must stay under 5 MB and be ready in under 300 ms. Never relax a budget without a measurement to back it. On Linux, measured in the test VM as PSS (FlyPad plus every WebKit process): idle with the WebView released ≤ 200 MB, no WebKit process within 10 s, CPU ≤ 0.1 %, ≤ 1 wakeup/s; panel open with 3 tabs ≤ 472 MB in total; soak: WebKit at cycle 300 ≤ +20 % of cycle 30, FlyPad ≤ +15 MB. Do not run another Debug FlyPad during a measurement: `debug-send` commands go to all of them.

## Update feed

Installed copies read `https://flypad.coprimal.dev/appcast.xml`, served from the root `appcast.xml` on `main` by GitHub Pages. Never move or rename that file, change the Pages source or remove the custom domain. The updater stays off while `SUPublicEDKey` in `App/Info.plist` is empty.

The Linux AppImage reads `https://flypad.coprimal.dev/linux/update-feed.json` (with its `.sig`), staged from `linux/update-feed.json` by the same Pages workflow; both files or none. The `.deb` updates through apt (`https://apt.coprimal.dev/flypad`).

## Pull requests

- Keep each change small and match the surrounding style.
- Commit messages are one line: `<type>(<scope>): <summary>` (`feat`, `fix`, `docs`, `style`, `refactor`, `test`, `chore`).
- Add user-facing changes under `## [Unreleased]` in `CHANGELOG.md` (macOS) and `windows/CHANGELOG.md` (Windows) and `linux/CHANGELOG.md` (Linux); a feature on one platform needs its counterpart on the others, unless it is OS-specific.
- Make sure `build` and `test` pass. For panel, editor or watcher changes, include the `measure.sh` output.
- Say which macOS version you tested on.

Releases are maintainer-only: see [docs/RELEASING.md](docs/RELEASING.md).
