# Contributing to FlyPad

## Setup

Needs macOS 15 or later, Xcode 27, [XcodeGen](https://github.com/yonaskolb/XcodeGen) and Node 22 (only for the web editor, see "Editor bundle"). The Xcode project is generated from `project.yml` and is not in git: run `xcodegen generate` again after you add, remove or move a file, or edit `project.yml`.

```sh
brew install xcodegen
xcodegen generate
open FlyPad.xcodeproj
```

## Build and test

```sh
xcodegen generate
xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug build
xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug test
```

- **Signing**: Debug is signed with Developer ID (team `86H6CNLN4C` in `project.yml`), so the Files and Folders grants for restored tabs survive rebuilds and the Debug app also runs in a VM. Without that certificate, add these overrides to `build` and `test`:

  ```sh
  CODE_SIGN_IDENTITY=- CODE_SIGN_STYLE=Automatic DEVELOPMENT_TEAM=
  ```

  An ad hoc build changes its signature on every rebuild, so macOS asks again for access to restored files in Desktop, Documents or Downloads after each one.
- **Tests** are hostless: `FlyPadTests` compiles `App/Core` (pure Foundation and CoreGraphics files, no AppKit, WebKit or app state) directly, so tests never launch FlyPad. Keep logic you want to test in `App/Core`.
- **Intel**: release builds are universal (`arm64 x86_64`, set for Release in `project.yml`). Debug builds only the active architecture.

## Editor bundle

The web editor (Milkdown Crepe and CodeMirror 6) is built from `editor/` with esbuild. Its output in `App/EditorWeb/` (`editor.js`, `editor.css`, `editor-licenses.txt`, next to `editor.html`) is committed, so Xcode never runs npm. After a change in `editor/`, rebuild it and commit the sources and the outputs together:

```sh
cd editor
npm ci
npm run check          # TypeScript
npm run dedupe-check   # one version each of @codemirror/state and @codemirror/view
npm run build          # writes App/EditorWeb/
npm run smoke          # headless WebKit checks of the committed bundle
```

`npm run smoke` runs Playwright's WebKit. Its browsers are looked up in `PLAYWRIGHT_BROWSERS_PATH`, which defaults to `/Volumes/Thi2TB/cache/ms-playwright` (the maintainer's disk). Elsewhere, set it to a folder of your own for both the install and the run:

```sh
PLAYWRIGHT_BROWSERS_PATH=<dir> npx playwright install webkit
PLAYWRIGHT_BROWSERS_PATH=<dir> npm run smoke
```

`scripts/ship.sh` rebuilds the bundle and stops when `App/EditorWeb/` differs from the committed files, so a release always ships the bundle built from the committed sources.

## Project layout

```
App/                    App delegate, menu bar item, preferences, hotkey, updater (Sparkle), logs, Debug hooks
App/Core/               Pure logic, unit tested: documents, session store, file sync, edge snapping, link policy
App/Documents/          Tab store, file reads and writes, file watcher (FSEvents)
App/Float/              Floating button, editor panel and its controller
App/Panel/              Panel content: tab bar, editor web view and its bridge, Settings tab
App/EditorWeb/          Committed web editor bundle (built from editor/)
editor/                 Web editor sources (TypeScript), build script and smoke test
scripts/                Icon, debug, measurement and release scripts
Tests/FlyPadTests/      Hostless unit tests
docs/RELEASING.md       Release guide (maintainer only)
```

## Things to know

- **Permission prompts for restored files**: FlyPad reads the files of restored tabs at launch. For a file in Desktop, Documents, Downloads, iCloud Drive or on a removable volume, macOS asks once whether FlyPad may access that folder. This is expected. If access is denied, the tab stays open and shows "This file cannot be read."
- **Icons**: `swift scripts/make-icons.swift` writes `App/AppIcon.icns` and the menu bar template `App/StatusIcon.png` / `App/StatusIcon@2x.png` from `assets/logo.png`. The outputs are committed: run it again after you change the logo.
- **Debug launch arguments** (Debug builds only, read from the launch arguments and never saved; `App/DebugHooks.swift`):

  | Argument | Effect |
  | --- | --- |
  | `-FlyPadDataDir <dir>` | Use `<dir>` instead of `~/Library/Application Support/FlyPad` for the session and untitled tabs |
  | `-FlyPadNoHotkey YES` | Do not register the global hotkey |
  | `-FlyPadShowWithoutKey YES` | Show the panel without making it key, so it does not take the keyboard |
  | `-FlyPadOpenPanelOnLaunch YES` | Open the panel at launch |
  | `-FlyPadIdleReleaseSeconds <n>` | Release the web view `<n>` seconds after the panel hides, instead of 10 minutes |

  For example, to run the Debug build against a scratch data folder without touching your own tabs or hotkey:

  ```sh
  APP="$(xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug -showBuildSettings | awk '/ BUILT_PRODUCTS_DIR /{print $3}')/FlyPad.app"
  open -n "$APP" --args -FlyPadDataDir /tmp/flypad-data -FlyPadNoHotkey YES -FlyPadOpenPanelOnLaunch YES
  ```

- **debug-send**: `scripts/debug-send.swift` drives a running Debug build through a distributed notification (`show`, `hide`, `newTab`, `selectTab <i>`, `insert <text>`, `open <path>`, `settings`, `fakeUpdate <version>`, `quit` and more; the full list is at the top of the file). Release builds do not listen for it. It is broadcast to every running Debug FlyPad.

  ```sh
  swiftc -O scripts/debug-send.swift -o /tmp/debug-send
  /tmp/debug-send --wait show
  ```

- **Logs**: subsystem `com.math2it.flypad`, categories `panel`, `tabs`, `io`, `watch`, `bridge`, `hotkey`, `update`. In zsh, `log` is a shell builtin: use the full path.

  ```sh
  /usr/bin/log stream --predicate 'subsystem == "com.math2it.flypad"'
  ```

## Performance

FlyPad runs all day, so it must stay light and must not grow. `scripts/measure.sh` launches the Debug app with a fresh data folder under its scratch folder (`-FlyPadDataDir`, `-FlyPadNoHotkey YES`, `-FlyPadShowWithoutKey YES`, `-FlyPadIdleReleaseSeconds`), drives it with the compiled `debug-send`, and prints PASS or FAIL per budget. Memory is `footprint` (phys_footprint) of FlyPad plus the `com.apple.WebKit.*` processes started for its web view. CPU and idle wakeups come from `top`. Each scenario appends its lines to `$SCRATCH/measure/results.txt`. `SCRATCH` defaults to `${TMPDIR:-/tmp}/flypad-measure`; set it to use another folder (it must be owned by you).

```sh
scripts/measure.sh --help
scripts/measure.sh idle          # 60 s after launch, panel never opened
scripts/measure.sh idle-file     # 60 s with one file tab (~/.flypad-measure-idle-XXXXXX.md, deleted after), web view released
scripts/measure.sh open          # panel open, 3 tabs (untitled, .md, .swift)
scripts/measure.sh soak          # 300 cycles; run in the background, it can take longer than 10 minutes
scripts/measure.sh release       # right after soak: same process, after the idle release; quits the app
scripts/measure.sh all           # all five in turn; run in the background
```

`idle`, `idle-file`, `open` and `release` each finish in under 10 minutes. `soak` and `all` can take longer, so run them in the background and read `results.txt` when they end. Once every cycle has run, `soak` leaves its app running for `release` (a failed step quits it). The script refuses to start while another FlyPad is running.

`debug-send` commands, `quit` and `insert` included, are broadcast to every running Debug FlyPad, not only the one the script launched. So do not run another Debug FlyPad (from Xcode, say) during a measurement, nor while `soak` has left its app running for `release`. Before each command the script checks that its own app is the only FlyPad; if another one appears, it sends nothing, fails the scenario and stops only its own app (SIGTERM, then SIGKILL).

| Scenario | Budget | Measured (Debug build, 2026-12-16) |
| --- | --- | --- |
| Idle, panel never opened | FlyPad ≤ 40 MB, avg CPU ≤ 0.1 %, no WebKit process | 25.0 MB, 0.02 %, 0 idle wakeups in 60 s, no web view |
| Idle, one file tab, web view released | avg CPU ≤ 0.1 %, ≤ 1 idle wakeup/s | 0.00 %, 0 wakeups/s (FlyPad 31.0 MB) |
| Panel open, 3 tabs | FlyPad + WebKit ≤ 200 MB | 116.7 MB (FlyPad 34.0, WebContent 62.0, GPU 16.0, Networking 4.7) |
| Soak, 300 cycles | WebKit total at cycle 300 ≤ +20 % of cycle 30 | 119.5 MB at cycle 30, 122.5 MB at cycle 300 (+2.5 %), 182 s |
| After the idle release, same process | FlyPad ≤ post-launch baseline + 10 MB | 33.0 MB vs 26.0 MB baseline (after the 300-cycle soak) |

These are Debug numbers from this Mac, from one run of each scenario on the same build (2026-12-16). WebContent varies between runs (38-62 MB for `open`). During the soak, WebContent's footprint sampled every 10 s varied between 97 and 129 MB in the first 30 cycles, then stayed between 101 and 110 MB from cycle 40 to cycle 300, and settled at 100 MB once the soak ended: no growth after warm-up.

The soak shows the panel on screen for most of every cycle. A click in another app would hide an unpinned panel, and the next scripted `hide` would then time out (`cycle N FAIL step=hide`). So `soak` (and `open`) launch the app with `-panelPinned YES`: the pin setting in the launch arguments' domain, never saved, so you can use the Mac during a soak and your own pin setting stays as it was. Debug builds log `panel outside click pinned=…` for every click in another app.

Editor bundle: `App/EditorWeb/editor.js` is 2,512,438 bytes (budget 5 MB). Its cold ready time is 151 ms (budget 300 ms): `performance.now()` at the first editor `ready`, from `npm run smoke` in headless WebKit, 2026-12-16.

Never relax a budget without a note here backed by a measurement.

## Update feed

- **Feed:** `SUFeedURL` in `App/Info.plist` is `https://flypad.coprimal.dev/appcast.xml`, served by GitHub Pages through `.github/workflows/pages.yml` (Pages source "GitHub Actions") and a Cloudflare CNAME `flypad` → `coprimal.github.io` (DNS only). Its source is the root `appcast.xml` on `main`, written by `scripts/publish-appcast.sh` at each release.
- **Before the first release:** the CNAME and the Pages domain are created by the first `/cf-ship`, so the feed is not live yet, and `appcast.xml` is an empty channel.
- **Updater off without a key:** `SUPublicEDKey` in `App/Info.plist` is empty until the release setup. While it is empty, the updater does not start (log `updater off reason=no-SUPublicEDKey`, category `update`) and "Check for Updates…" stays disabled.
- **Never:** move or rename the root `appcast.xml`, change the Pages source or remove the custom domain: installed copies read the feed from that URL.
- **Feed check** (after the first release): `curl -sI https://flypad.coprimal.dev/appcast.xml` shows HTTP 200 without `location`, and `curl -s https://flypad.coprimal.dev/appcast.xml | cmp - appcast.xml` prints nothing.

## Pull requests

- Keep each change small and focused, and match the style of the code around it.
- Commit messages are one line: `<type>(<scope>): <summary>`, with `feat`, `fix`, `docs`, `style`, `refactor`, `test` or `chore`.
- Add user-facing changes under `## [Unreleased]` in `CHANGELOG.md`.
- Make sure `build` and `test` pass. For changes to the panel, editor or watcher, include the `measure.sh` output.
- Say which macOS version you tested on.

Releases are maintainer-only, see [docs/RELEASING.md](docs/RELEASING.md).
