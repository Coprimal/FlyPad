# FlyPad for Windows

The Windows port of FlyPad: C# on .NET 10 with WinUI 3 (Windows App SDK) and WebView2, for Windows 10 1809+ (build 17763) and Windows 11, on x64 and ARM64. The macOS app lives in [`../App`](../App). Both apps host the same editor bundle, [`../App/EditorWeb`](../App/EditorWeb), which is built from [`../editor`](../editor).

## Layout

| Path | What |
|---|---|
| `FlyPad.slnx` | The solution. |
| `global.json` | Pins the .NET 10 SDK (`10.0.100`, `latestFeature`). |
| `Directory.Build.props` | Shared settings: nullable on, warnings are errors, the shared app `<Version>`. |
| `Directory.Packages.props` | Central package versions. |
| `src/FlyPad.Core` | `net10.0`, no Windows APIs: the editor bridge (`Bridge/EditorBridge.cs`, and `Bridge/bridge-shim.js` embedded as a resource). Builds and tests on macOS. |
| `src/FlyPad.App` | The WinUI 3 app (assembly `FlyPad`), unpackaged and self-contained. `Program.cs` is the entry point (Velopack, single instance, `FlyPad.exe <path>…` opens files). `Panel/` holds the panel window (tabs, toolbar, editor area) and its model, `Float/` the floating button, the panel's placement and the displays, `Editor/EditorHost.cs` hosts the editor in WebView2, `Services/` the tray icon, the global hotkey, the shell actions, log, settings and the WebView2 Runtime check. `AboutWindow` is About FlyPad. `Debug/Spike.cs` is the Debug-only spike harness (`FlyPad.exe --spike <seconds>`). |
| `tests/FlyPad.Core.Tests` | xUnit v3 tests for Core. |
| `scripts/vm-build.sh` | Builds (and with `-Test`, tests) the app in the Windows VM from this checkout. See "Local build in the Windows VM". |
| `scripts/vm-build.ps1` | The in-VM half of `vm-build.sh`. It mirrors the sources onto `C:\Build\FlyPad\src`, publishes, checks the app folder and runs the tests. |

Project graph: `App → Core`, `Tests → Core`. In Debug builds, the namespace `FlyPad.Debug` shadows `System.Diagnostics.Debug` inside `namespace FlyPad`, so App code writes `System.Diagnostics.Debug` out in full.

## Floating button, panel and virtual desktops

The floating button is a tool window (`WS_EX_TOOLWINDOW`), and Windows shows tool windows on every virtual desktop, so the button is there after a switch with no extra code (spike item 13). The panel is a normal window that belongs to one desktop. Windows has no public API to pin a window to every desktop.

## Local checks (macOS)

The app builds only on Windows, because WinUI's XAML compiler, `makepri.exe` and `mt.exe` are Windows-only. On a Mac you can build Core and run its tests with the .NET 10 SDK in `~/.dotnet`:

```sh
cd windows
~/.dotnet/dotnet build src/FlyPad.Core/FlyPad.Core.csproj
~/.dotnet/dotnet test tests/FlyPad.Core.Tests/FlyPad.Core.Tests.csproj
```

The editor smoke test (`cd editor && npm run smoke`) runs every case in WebKit (the macOS host) and in Chromium (the WebView2 host). The Chromium-only "bridge shim round trip" case loads `bridge-shim.js` the way WebView2 injects it.

## Local build in the Windows VM

The maintainer builds and tests the app in the Windows VM (Windows 11, ARM64) with `scripts/vm-build.sh`, run on the Mac. This README names the VM only by its role. Its VMPal name is in the maintainer's global CLAUDE.md ("The VMs") and is the script's default; `FLYPAD_WIN_VM=<name>` overrides it, and `FLYPAD_WIN_LOCK=<path>` overrides its lock file (by default `~/.vmpal-locks/windows.lock` for the first Windows VM, `~/.vmpal-locks/windows-<VM name>.lock` for any other). The VM needs the .NET SDK 10.0.402 installed machine-wide.

```sh
windows/scripts/vm-build.sh                                 # Debug app, arm64
windows/scripts/vm-build.sh -Arch x64                       # x64 cross-build (runs emulated)
windows/scripts/vm-build.sh -Arch both -Test                # both apps, then the tests
windows/scripts/vm-build.sh -NoApp -Test                    # tests only
windows/scripts/vm-build.sh -Configuration Release
FLYPAD_LOCK_SESSION=<session> windows/scripts/vm-build.sh -Launch   # build, then start the app in the VM
```

The script does this:

1. Takes the lock.
2. Checks that the VM is ready, starting it when it is stopped or suspended.
3. Mirrors `windows/`, `App/EditorWeb/` and `assets/logo.png` to `~/Downloads/FlyPadBuild-src` (the VM's `Z:\Downloads\FlyPadBuild-src`). It keeps timestamps so MSBuild stays incremental.
4. Runs `scripts/vm-build.ps1` in the VM.

Folders in the VM. Everything is on `C:`, never on `Z:`:

| Path | What |
|---|---|
| `C:\Build\FlyPad\src` | The sources, mirrored with `robocopy /MIR` (never a clone). `bin` and `obj` live here. |
| `C:\Build\FlyPad\nuget` | The NuGet package cache (`NUGET_PACKAGES`). |
| `C:\Build\FlyPad\app\<arch>` | The published app (`FlyPad.exe`), checked for its PE machine type, its `*.pri` file and `EditorWeb\editor.html`. |
| `C:\FlyPadQA` | Manual-test fixtures. |

**Lock contract.** Other sessions and projects share the VM, so every run holds the VM's lock on the Mac: `~/.vmpal-locks/windows.lock` for the first Windows VM, `~/.vmpal-locks/windows-<VM name>.lock` for any other, or the file `FLYPAD_WIN_LOCK` names:

- **Standalone** (no `FLYPAD_LOCK_SESSION`): the lock must be absent. The script takes it. On exit, it stops the VM if it started it, then removes the lock.
- **Orchestrated** (`FLYPAD_LOCK_SESSION=<session>`): the caller already holds the lock (`project=FlyPad`, `session=<session>`). The script reuses it. It never deletes the lock and never stops the VM; it only appends `started_vm=` when it starts the VM. `-Launch` needs this mode.

**Exit status:**

| Code | Meaning |
|---|---|
| `0` | Success. |
| `75` | The VM is busy: someone else holds the lock, an agent or mask is on the VM, or another build is running. Wait, then re-run. Never take the lock over. |
| `3` | Lock contract misuse. |
| `2` | Bad flags. |
| Anything else | A build or test failure, or a hard not-ready case: the SSD is not mounted, the VM is missing, or VMPal is not running. |

## Release leg (Windows VM)

`scripts/ship.sh` builds Windows first through `windows/scripts/vm-release.sh`, then macOS, then publishes one shared release. Releases are unsigned; the SmartScreen note lives in `windows/scripts/install-notes.md`, never in `windows/CHANGELOG.md`.

```
windows/scripts/vm-release.sh ready
windows/scripts/vm-release.sh build vX.Y.Z --sha <40-hex sha> [--qa] [--out DIR]
windows/scripts/vm-release.sh check X.Y.Z --sha <40-hex sha> [--qa] [DIR]
```

- Exit codes: `0` ok, `75` VM busy (re-run later), `3` lock misuse, `64` bad usage. `ready` never starts the VM.
- Output: `release/windows/X.Y.Z/` (8 assets plus `built-from.txt`, two lines: `sha=<40 hex>` and `qa=0|1`); `--qa` writes `release/windows/qa-X.Y.Z/` (`--out` must be named `qa-*`; a release build refuses such a name), never published. `check` requires `qa=0`, `check --qa` requires `qa=1`; `publish-release.sh --windows` runs `check` for HEAD first. A stale `release/windows/X.Y.Z` makes `build` refuse: `ship.sh` moves it to `X.Y.Z.stale-<time>` first. Only the 8 assets are uploaded.
- `--qa` is the only way to get the `FlyPadUpdateOverride` build; a non-QA build refuses to run when that variable is set on the host or in the guest.
- VM folders: `C:\Build\FlyPad\release\{src,publish,pack,out}` (deleted after each build) and `C:\Build\FlyPad\tools` (vpk 1.2.161, kept). Mac side: `~/Downloads/FlyPadRelease-src`, `FlyPadRelease-tools`.
- `windows/scripts/vm-install.ps1` (`-Setup`, `-Portable`, `-Uninstall`, `-Launch`; run it with `powershell -ExecutionPolicy Bypass -File`, the VM blocks scripts) installs a build for QA under `C:\FlyPadQA`. Setup runs with `--silent`; the uninstall path was exercised in the Phase 9 QA.
- `scripts/bump-version.sh` keeps `<Version>` in `windows/Directory.Build.props` equal to `MARKETING_VERSION`.
- Release body = `## macOS` + `## Windows` + install notes.

## Data folders

Settings and logs live under `%APPDATA%\FlyPad` (`settings.json`, `Logs\`); the WebView2 profile is `%LOCALAPPDATA%\FlyPadData\WebView2`. Launch at login is the `HKCU\...\Run` value `FlyPad`.

## QA (2026-12-18)

Installed QA builds 0.0.901 and 0.0.902 (`vm-release.sh build ... --qa`, Windows 11 24H2 arm64 VM, one display) from the Phase 9 commit. Fixtures in `C:\FlyPadQA`.

Passed on the installed arm64 build:
- Setup `--silent`, shortcut, launch from `%LOCALAPPDATA%\FlyPad\current`; the button shows about 3 s after the first launch.
- Button opens the panel toward free space without covering it; the panel takes focus; Esc, outside click (pin off) and pin on; dragging the button with the panel open moves both.
- Tabs: new, switch, Ctrl+W, Ctrl+Shift+Tab; untitled tabs and a file draft survive quit and relaunch; Quit from the button's menu; hotkey.
- Files: LF and CRLF (Ctrl+S keeps CRLF), `.py` code view, 10 MB+ and non-UTF-8 show "unavailable", external edit reloads, a deleted file's tab is struck through; close asks Save / Don't Save / Cancel (Cancel and Don't Save tried; the file stays unchanged).
- Real Ctrl-click on a link opens the browser once; a plain click only shows the link bubble.
- TOC, WYSIWYG/Source, Alt+Z, slash menu inside the panel, theme System/Light/Dark, Settings, tray menu (Check for Updates is enabled), About shows 0.0.901.
- 9.2 release-source tolerance: with `FLYPAD_UPDATE_URL` unset the check reads `Coprimal/FlyPad` and ends "up to date", no exception.
- 9.3 updater 0.0.901 to 0.0.902 through a local feed: the Update button appears, the app restarts as 0.0.902, tabs, untitled text and settings survive; the Run value (`%LOCALAPPDATA%\FlyPad\FlyPad.exe`, the Velopack stub) starts `current\FlyPad.exe`. `vm-install.ps1 -Uninstall` removes the install, the shortcut and the Run value.
- 9.4 x64 (PE 0x8664, emulated): panel, typing, quit, relaunch, text restored.
- 9.5 missing WebView2 runtime (`WEBVIEW2_BROWSER_EXECUTABLE_FOLDER` to a missing folder): the "needs the Microsoft Edge WebView2 Runtime" window with its link, no crash.

Fixed during QA:
- The Update button sat in the TabView footer and was cut off when the tab row was full. It now sits beside the TabView in the tab row.
- `vm-release.ps1` splatted a one-element array that PowerShell had unrolled to a string, so `-p:FlyPadUpdateOverride=...` reached MSBuild as single characters; the value is now typed `[string[]]`, and the guest leaves the sources folder before deleting it.

Not re-run on the installed build (checked in Phases 5 to 7 on the Debug build, same code): Ctrl+S on a missing file's tab, an outside change under unsaved edits, drop to open, per-display placement (the VM has one display), the code language list, click timings.

Observed, not fixed: a second launch with file arguments sent before the first instance has finished starting (about 10 s) opened nothing. Launching again once it is up works.

## Spike results (2026-12-17)

These are the Phase 2 hard-gate runs of `FlyPad.exe --spike <seconds>` (Debug), on the Windows VM:

| | |
|---|---|
| OS | Windows 11 ARM64, build 26300 |
| WebView2 Runtime | 159.0.4402.55 |
| Package | Windows App SDK component packages at the 2.5.1 metapackage's versions (WinUI 2.3.9), WebView2 SDK 1.0.3719.77 |

The harness writes `%APPDATA%\FlyPad\Probes\spike-<ts>.json`, plus `run-`, `keys-` and `events-<ts>.log` and `display-key.txt`.

**Automated items.** Every one passed (`"pass": true`) on arm64 (`spike-20261217-170346.json`) and on x64 under emulation (`spike-20261217-170550.json`), and again on the final Phase 2 build (`spike-20261217-173017.json` arm64, `spike-20261217-172910.json` x64). The timings below are from the first two:

1. **Runtime and system:** the runtime version is non-empty, and the OS build and process arch (Arm64 / X64) are logged.
2. **Page load:** `editor.html` loads with its CSP unchanged (`default-src 'none'; script-src 'self'; ...`), and `ready` arrives 41 ms after `open` (142 ms on x64).
3. **Shim:** the shim runs under that CSP. `ready` comes through it, and `typeof window.webkit.messageHandlers.flypad.postMessage` is `"function"`.
4. **No awaited promise results:** a raw `ExecuteScriptAsync("Promise.resolve(1)")` returns `{}`. This confirms the request-id call/reply design over `postMessage`.
5. **Bridge calls:** `activate` returns true, `flush` returns a list, and `headings` on `# A\n## B` returns 2 headings.
6. **Large document:** a 10 MiB document survives `open` → `debugInsert` → `flush` byte for byte. `open` → `ready` takes 1.0 s on arm64 and 1.05 s on x64; `flush` takes 85–921 ms on arm64 and 960 ms on x64. Both stay under the 2 s target.
7. **Change events:** `debugInsert` raises `changed` with rev+1, and a host `replace` raises none within 1 s.
8. **Navigation lock:** `location.href = 'https://example.com/'` is cancelled in `NavigationStarting`, and the page stays on `https://flypad.example/editor.html`. `window.open` returns `null` (`NewWindowRequested` refused).
12. **Probe window:** it has ex-style `0x08000088` (NOACTIVATE | TOOLWINDOW | TOPMOST) at DPI 96. The display key `\\?\DISPLAY#VMP0001#4&10a3d2f9&0&UID0#{e6f07b5f-...}` comes from `EnumDisplayDevices(EDD_GET_DEVICE_INTERFACE_NAME)` and is equal across launches (arm64, x64, arm64).
15. **WebView2 data folder:** the folder in use is `%LOCALAPPDATA%\FlyPadData\WebView2`. WebView2's default for an unpackaged app would be `<exe dir>\FlyPad.exe.WebView2`, which is never created.

**Manual items.** These were done with VMPal screen tools and real input, on arm64:

- **9. Transparency.** Pass. The page paints transparent (`editor/src/style.css`) over `MicaBackdrop`, and the content area takes Mica's tint like the title bar does. When `MicaController.IsSupported()` is false, the panel uses a solid `#202020`.
- **10. Shortcuts with WebView2 focused.** Failed as designed, then passed with the fallback.
  - With the editor focused (typed text landed in it), Ctrl+T, Ctrl+W, Ctrl+Tab, Ctrl+1 and Alt+Z never reached the XAML host: `PreviewKeyDown`/`KeyDown` with `handledEventsToo` logged nothing.
  - The fallback is a capture-phase `keydown` listener in `bridge-shim.js` that forwards exactly these keys as `{type:"key"}` to `EditorBridge.Key`: Ctrl+T, Ctrl+Shift+T, Ctrl+W, Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+1–9 and Alt+Z.
  - T, W and Z match by the character typed (`event.key`), as on macOS, so AZERTY's Ctrl+Z is not taken as Ctrl+W and is left to the editor. `event.code` stands in only when the key types no a-z letter (Cyrillic, Greek and similar layouts). Digits and Tab always match by `event.code`, because AZERTY types its digits with Shift.
  - Re-verified with the final matching (`keys-20261217-173017.log`, US layout, arm64): all 8 combos tried (Ctrl+T, Ctrl+Shift+T, Ctrl+W, Ctrl+Tab, Ctrl+Shift+Tab, Ctrl+1, Ctrl+9, Alt+Z) arrived, and a plain letter went to the editor only.
  - Phase 5 maps `EditorKey` to the tab actions and wrap.
- **11. File drop on the editor.** Pass without the fallback.
  - The test dragged `C:\Build\FlyPad\qa\drop-test.md` (since moved to `C:\FlyPadQA`) from Explorer onto the editor.
  - The XAML host got `DragEnter` (with the `FileDrop` format), accepted the drag as a copy, and received the path in `Drop`.
  - No navigation followed, and `AllowExternalDrop` is left at its default.
- **12. Click on the probe** (the manual half of item 12). Pass. A click on the probe while full-screen Edge was in the foreground logged `probe click: foreground 0x4905E6 (probe 0x4A05E8, panel 0x79057E)`: the probe did not take the foreground, and Edge stayed full screen.
- **13. Full screen and virtual desktops.** Recorded.
  - The probe stays visible over F11 full-screen Edge.
  - After Win+Ctrl+D to a new virtual desktop, the probe (a `WS_EX_TOOLWINDOW` window) still shows, but the panel (a normal window) stays on its own desktop. So a tool-window floating button is on every virtual desktop with no extra code.
- **14. OS support for build 17763.** Docs check, not tested on a real 1809 machine.
  - **Windows App SDK:** the API pages (`MddBootstrapInitialize2`, `IWindowNative`, `RuntimeInformation`) give "Minimum supported client: Windows 10, version 1809".
  - **Mica:** it needs Windows 11. On Windows 10 it falls back to a solid color, while Desktop Acrylic works from 1809.
  - **.NET 10:** its supported-OS list (dotnet/core `release-notes/10.0/supported-os.md`) includes Windows 10 1809 (E), 1607 (E), 21H2 (E/IoT) and Windows 11 23H2+, on Arm64, x64 and x86. It also supports x64 emulation on Windows 11 Arm64.
  - **WebView2 Runtime:** it is pre-installed on Windows 11 and on Windows 10 1803+ with the November 2022 update. It can be missing on clean Windows 10, Server and LTSC installs, which is why the app checks `CoreWebView2Environment.GetAvailableBrowserVersionString()` at startup (Phase 5).
  - No switch to the 1.8.x metapackage is needed.
