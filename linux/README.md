# FlyPad for Linux

The Linux port of FlyPad: C# on .NET 10 with GirCore (GTK 4, libadwaita, WebKitGTK 6). It hosts the same editor bundle as macOS and Windows, [`../App/EditorWeb`](../App/EditorWeb), and will share the pure logic of [`../windows/src/FlyPad.Core`](../windows/src/FlyPad.Core).

## Install

Download from [GitHub Releases](https://github.com/Coprimal/FlyPad/releases) or see [flypad.coprimal.dev](https://flypad.coprimal.dev).

- **AppImage:** `chmod +x FlyPad-*.AppImage`, then run it. It updates itself from a signed feed.
- **.deb:** `sudo apt install ./flypad_*.deb`. It adds the apt source below, so later versions arrive with `apt upgrade`.
- **apt:** import the key to `/etc/apt/keyrings/flypad-archive-keyring.pgp` and add [`packaging/deb/flypad.sources`](packaging/deb/flypad.sources) (`https://apt.coprimal.dev/flypad`, suite `stable`, `amd64` and `arm64`) to `/etc/apt/sources.list.d/`, then `sudo apt install flypad`.

## Updates

AppImage: FlyPad checks `https://flypad.coprimal.dev/linux/update-feed.json` (Ed25519-signed, `.sig` next to it) once a day, when "Automatically check for updates" is on in Settings. `.deb`: apt.

## Layout

| Path | What |
|---|---|
| `FlyPad.Linux.slnx` | The solution. |
| `global.json` | Pins the .NET SDK (`10.0.402`, `latestFeature`). |
| `Directory.Build.props` | Imports the Windows props (the one app `<Version>`, nullable, warnings are errors). |
| `Directory.Packages.props` | Central package versions. |
| `src/FlyPad.Linux` | The app (assembly `FlyPad`). `--version` and `--self-check` run before any GTK init. |
| `src/FlyPad.Linux.Core` | Linux pure logic, no GTK. |
| `scripts/vmlock.sh` | The shared Linux VM lock. |
| `scripts/buildvm.sh` | Setup, gate and publish in the Linux build VMs. |
| `scripts/vm-deploy.sh` | Copies a build into the Linux test VM and launches it. |

## Build and test

The Mac compiles with `~/.dotnet/dotnet build linux/FlyPad.Linux.slnx -c Debug -warnaserror`. Everything that must run on Linux runs in the VMs, with `FLYPAD_SESSION=<session name>` set:

```sh
linux/scripts/buildvm.sh <arm64|amd64> setup             # once: apt packages and the .NET SDK
linux/scripts/buildvm.sh <arm64|amd64> gate              # build with -warnaserror, run the tests; ends "gate OK <arch>"
linux/scripts/buildvm.sh <arm64|amd64> publish [--debug] # self-contained publish, then --self-check
linux/scripts/vm-deploy.sh publish --name <name> [--launch] [--env K=V]...
```

The build VMs are Ubuntu 22.04, so they have no WebKitGTK 6 and an old GTK: they build and run `--self-check` (the native libraries may be reported missing there), but never the GUI. The GUI runs only in the Linux test VM, through `vm-deploy.sh`, which copies into `~/Downloads/flypad-<name>/` and starts the unit `flypad-<name>`. The VMs are named by role (`build-arm64`, `build-amd64`, `test`) in `/Volumes/Thi2TB/vmpal-build/linux-vms.conf`, outside the repo.

## The Linux lock

Only one Linux VM runs at a time, across all projects. Every script takes `~/.vmpal-locks/linux.lock` through `vmlock.sh acquire` (exit 75: someone else holds it, wait and re-run; exit 76: a Linux VM runs outside any lock) and never releases it. Release it yourself when you are done, which also stops the VMs this session started:

```sh
FLYPAD_SESSION=<session name> linux/scripts/vmlock.sh release
```

## Build output

Everything lives on the SSD: `/Volumes/Thi2TB/vmpal-build/FlyPad` on the Mac (logs, copied-in tars, publish folders) and `/build/FlyPad` in the build VMs (sources, SDK, caches, artifacts). The Mac-side `bin/` and `obj/` are gitignored and never synced to a VM. `buildvm.sh <arch> clean` empties a VM's artifacts and publish folders.

## Scripts

In `scripts/`: `vmlock.sh`, `buildvm.sh`, `vm-deploy.sh` (above), `sign-feed.sh` (signs the AppImage feed), `sign-apt.sh` and `apt-publish.sh` (the apt repository). Releases are maintainer-only; see [../CONTRIBUTING.md](../CONTRIBUTING.md).

## Supported systems

Ubuntu 24.04 or newer with GNOME (WebKitGTK 6 and libadwaita 1.5 set the floor). GUI-tested on Ubuntu 26.04 arm64 only; x64 is not GUI-tested.

x86_64 and aarch64, as AppImage and `.deb`.

## Known differences

- FlyPad runs on X11 (XWayland under GNOME Wayland), so the floating button can sit above other windows. It needs `DISPLAY`.
- The panel hides when it loses focus, unless it is pinned (or a dialog or popover is open).
- The global shortcut uses the GlobalShortcuts portal; GNOME asks once to allow it. If the portal is unavailable, bind a custom shortcut in the system keyboard settings to the command `flypad --toggle`.
- The tray icon needs AppIndicator support: stock Ubuntu shows it; stock GNOME needs the AppIndicator extension. Without it FlyPad runs without a tray icon, and Settings and Quit stay in the More menu.
