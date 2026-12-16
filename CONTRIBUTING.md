# Contributing to FlyPad

## Setup

Needs macOS 15 or later, Xcode and [XcodeGen](https://github.com/yonaskolb/XcodeGen). The Xcode project is generated from `project.yml` and is not in git: run `xcodegen generate` again after you add, remove or move a file, or edit `project.yml`.

```sh
brew install xcodegen
xcodegen generate
open FlyPad.xcodeproj
```

## Build and test

```sh
xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug build
xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug test
```

- **Editor bundle**: the web editor's sources are in `editor/`; its output in `App/EditorWeb/` is committed, so Xcode never runs npm. After a change in `editor/`: `cd editor && npm ci && npm run check && npm run build`, and `npm run smoke` for the headless WebKit checks.
- **Logs**: subsystem `com.math2it.flypad`, categories `panel`, `tabs`, `io`, `watch`, `bridge`, `hotkey`, `update`.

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

## Pull requests

- Keep each change small and focused, and match the style of the code around it.
- Commit messages are one line: `<type>(<scope>): <summary>`, with `feat`, `fix`, `docs`, `style`, `refactor`, `test` or `chore`.
- Make sure `build` and `test` pass. For changes to the panel, editor or watcher, include the `measure.sh` output.
