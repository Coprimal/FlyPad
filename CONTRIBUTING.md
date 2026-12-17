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
npm run smoke    # headless WebKit; set PLAYWRIGHT_BROWSERS_PATH to a folder of your own
```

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

`editor.js` must stay under 5 MB and be ready in under 300 ms. Never relax a budget without a measurement to back it. Do not run another Debug FlyPad during a measurement: `debug-send` commands go to all of them.

## Update feed

Installed copies read `https://flypad.coprimal.dev/appcast.xml`, served from the root `appcast.xml` on `main` by GitHub Pages. Never move or rename that file, change the Pages source or remove the custom domain. The updater stays off while `SUPublicEDKey` in `App/Info.plist` is empty.

## Pull requests

- Keep each change small and match the surrounding style.
- Commit messages are one line: `<type>(<scope>): <summary>` (`feat`, `fix`, `docs`, `style`, `refactor`, `test`, `chore`).
- Add user-facing changes under `## [Unreleased]` in `CHANGELOG.md`.
- Make sure `build` and `test` pass. For panel, editor or watcher changes, include the `measure.sh` output.
- Say which macOS version you tested on.

Releases are maintainer-only: see [docs/RELEASING.md](docs/RELEASING.md).
