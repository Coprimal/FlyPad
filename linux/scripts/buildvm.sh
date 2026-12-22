#!/usr/bin/env bash
# Builds FlyPad for Linux in the shared Linux build VMs (VMPal Agent OS, ubuntu:22.04).
#
#   buildvm.sh <arm64|amd64> setup             apt packages + .NET SDK (idempotent); no sync
#   buildvm.sh <arm64|amd64> sync              copy this checkout's Linux sources into /build/FlyPad/src
#   buildvm.sh <arm64|amd64> gate              sync, build linux/FlyPad.Linux.slnx with -warnaserror, run the Linux
#                                               test projects and windows/tests/FlyPad.Core.Tests; last line "gate OK <arch>"
#   buildvm.sh <arm64|amd64> publish [--debug] sync, self-contained publish, the self-check, then copy the result back
#                                               to $OUT/publish/linux-<rid>
#   buildvm.sh <arm64|amd64> self-check        run FlyPad --self-check on the last publish in the VM
#   buildvm.sh <arm64|amd64|all> package [--ref <sha>] [--debug] [--version <x.y.z>]
#                                               publish, then make the AppImage and the .deb in $OUT/release/<x.y.z> (v<x.y.z> with --ref)
#                                               (x.y.z = <Version> of windows/Directory.Build.props, the one version source;
#                                               with --debug or --version, test builds, in $OUT/release/test-<x.y.z>).
#                                               Default: this working tree's tracked and unignored files (the sync tar);
#                                               --ref packages that commit instead. --debug (a Debug publish with the DEBUGCMD
#                                               hooks) and --version (update rehearsals) are refused with --ref of a tag.
#                                               all: deletes both arches' old files, runs arm64, then amd64 (one VM at a
#                                               time), then writes SHA256SUMS-linux.txt over the four files. One arch: the
#                                               other arch's files stay and SHA256SUMS-linux.txt is not written. The last
#                                               line of an arch is "package OK <arch>".
#   buildvm.sh <arm64|amd64> clean             empty the VM's build output (artifacts/, publish/), keep its caches and
#                                               SDK; prints the size before and after. No sync
#
# VM ids come from the registry linux-vms.conf (FLYPAD_LINUX_VMS_CONF overrides its path). The script
# takes the Linux lock (vmlock.sh acquire + switch) and never releases it. FLYPAD_SESSION is required.
# Exit codes: 75 lock held, 76 a Linux VM runs without a lock, 124 a VM command timed out.
#
# The VM runs everything under /build/FlyPad. Root only installs apt packages and makes folders; builds and
# tests run as BUILD_USER through setpriv.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
VMLOCK="$SCRIPT_DIR/vmlock.sh"
SSD=/Volumes/Thi2TB
REGISTRY="${FLYPAD_LINUX_VMS_CONF:-$SSD/vmpal-build/linux-vms.conf}"
OUT="$SSD/vmpal-build/FlyPad"
VMPAL_MACHINE='/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine'
TIMEOUT="${FLYPAD_GATE_TIMEOUT:-1800}s"

ROOT=/build/FlyPad
BUILD_USER="${BUILD_USER:-builder}"
DOTNET_SDK=10.0.402 # keep equal to linux/global.json
APP_PROJECT=linux/src/FlyPad.Linux/FlyPad.Linux.csproj
APP_EXE=FlyPad
# The AppImage tools, sha256 per arch below (the tags are releases, but GitHub does not lock their assets).
APPIMAGETOOL_RELEASE=https://github.com/AppImage/appimagetool/releases/download/1.9.1
APPIMAGE_RUNTIME_RELEASE=https://github.com/AppImage/type2-runtime/releases/download/20251108
APP_ID=com.math2it.flypad
# apt packages: what the .NET SDK, the build and the packaging need.
APT_PACKAGES=(curl ca-certificates rsync libicu70 file desktop-file-utils appstream dpkg-dev)

# Exported in every build-user command inside the VM.
ENV_PROLOGUE="export HOME=$ROOT/home DOTNET_ROOT=$ROOT/dotnet NUGET_PACKAGES=$ROOT/nuget/ \
DOTNET_CLI_HOME=$ROOT/home XDG_CACHE_HOME=$ROOT/cache PATH=$ROOT/dotnet:/usr/local/bin:/usr/bin:/bin \
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1"

usage() {
  echo "usage: FLYPAD_SESSION=<session> buildvm.sh <arm64|amd64> <setup|sync|gate|publish [--debug]|self-check|clean>" >&2
  echo "       FLYPAD_SESSION=<session> buildvm.sh <arm64|amd64|all> package [--ref <sha>] [--debug] [--version <x.y.z>]" >&2
  exit 2
}

not_ready() {
  echo "not ready: $*" >&2
  exit 1
}

vmpal() {
  if type -P vmpal >/dev/null 2>&1; then
    command vmpal "$@"
  else
    "$VMPAL_MACHINE" --cli "$@"
  fi
}

# vm_root <script>: run a bash script in the VM as root (apt, mkdir, chown only).
vm_root() {
  vmpal exec "$VM" --timeout "$TIMEOUT" -- /bin/bash -lc "set -eo pipefail; $1"
}

# vm_build <script>: run a bash script in the VM as BUILD_USER, with ENV_PROLOGUE. It starts in $ROOT:
# exec's working directory is /root, which BUILD_USER can't read.
vm_build() {
  local inner
  inner="$(printf '%q' "$ENV_PROLOGUE; set -eo pipefail; $1")"
  vmpal exec "$VM" --timeout "$TIMEOUT" -- /bin/bash -lc \
    "cd $ROOT && setpriv --reuid=$BUILD_USER --regid=$BUILD_USER --init-groups env HOME=$ROOT/home /bin/bash -lc $inner"
}

# Fails when the build would run as root (expanded in the VM, hence the single quotes).
# shellcheck disable=SC2016
NOT_ROOT='[ "$(id -u)" != 0 ] || { echo "refusing to build as root" >&2; exit 1; }; echo "build user: $(whoami)"'

# --- arguments, checked before the lock or a VM is touched ---------------------------------------

ARCH="${1:-}"
MODE="${2:-}"
[[ $# -ge 2 ]] || usage
shift 2
case "$ARCH" in
  arm64)
    ROLE=build-arm64 RID=linux-arm64
    APPIMAGE_ARCH=aarch64
    APPIMAGETOOL_SHA256=f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158
    APPIMAGE_RUNTIME_SHA256=00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444
    ELF_MACHINE=ARM
    ;;
  amd64)
    ROLE=build-amd64 RID=linux-x64
    APPIMAGE_ARCH=x86_64
    APPIMAGETOOL_SHA256=ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0
    APPIMAGE_RUNTIME_SHA256=2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d
    ELF_MACHINE=x86-64
    ;;
  all)
    [[ $MODE == package ]] || usage
    ;;
  *) usage ;;
esac
CONFIG=Release
VERSION=""
REF=""
COMMIT=""
RELEASE_PREFIX=""
PACKAGE_ARGS=() # of "all", for each arch
case "$MODE" in
  setup | sync | gate | self-check | clean) [[ $# -eq 0 ]] || usage ;;
  publish)
    [[ $# -eq 0 || ($# -eq 1 && $1 == --debug) ]] || usage
    [[ $# -eq 1 ]] && CONFIG=Debug
    ;;
  package)
    while [[ $# -gt 0 ]]; do
      case "$1" in
        --debug)
          CONFIG=Debug RELEASE_PREFIX=test-
          PACKAGE_ARGS+=(--debug)
          ;;
        --version)
          [[ $# -ge 2 && -n $2 ]] || usage
          VERSION="$2" RELEASE_PREFIX=test-
          PACKAGE_ARGS+=(--version "$2")
          shift
          ;;
        --ref)
          [[ $# -ge 2 && -n $2 && $2 != -* ]] || usage
          REF="$2"
          shift
          ;;
        *) usage ;;
      esac
      shift
    done
    ;;
  *) usage ;;
esac
SESSION="${FLYPAD_SESSION:-}"
[[ -n $SESSION ]] || { echo "FLYPAD_SESSION is required" >&2; exit 2; }

TOP="$(git -C "$SCRIPT_DIR" rev-parse --show-toplevel)"
if [[ -n $REF ]]; then
  # A commit is built from git, not from the working tree; it is resolved once and handed to both arches by "all".
  COMMIT="$(git -C "$TOP" rev-parse --verify --quiet "$REF^{commit}")" || { echo "$REF is not a commit in $TOP" >&2; exit 2; }
  git -C "$TOP" cat-file -e "$COMMIT:linux/scripts/buildvm.sh" 2>/dev/null ||
    { echo "--ref $REF has no Linux app (no linux/scripts/buildvm.sh)" >&2; exit 2; }
  if [[ $CONFIG == Debug || -n $VERSION ]] && git -C "$TOP" show-ref --verify --quiet "refs/tags/$REF"; then
    echo "--debug and --version are refused with --ref of a release tag ($REF)" >&2
    exit 2
  fi
  PACKAGE_ARGS+=(--ref "$COMMIT")
  # A --ref build is a release one: scripts/linux-leg.sh and release.sh read it in $OUT/release/v<x.y.z>.
  [[ -n $RELEASE_PREFIX ]] || RELEASE_PREFIX=v
fi
if [[ $MODE == package ]]; then
  if [[ -z $VERSION ]]; then
    # The version macOS, Windows and Linux share, from the sources do_sync copies.
    if [[ -n $COMMIT ]]; then PROPS="$(git -C "$TOP" show "$COMMIT:windows/Directory.Build.props")"; else PROPS="$(<"$TOP/windows/Directory.Build.props")"; fi
    VERSION="$(sed -n 's/^ *<Version>\(.*\)<\/Version> *$/\1/p' <<<"$PROPS" | head -n 1)"
  fi
  [[ $VERSION =~ ^(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}$ ]] || { echo "package: \"$VERSION\" is not a version x.y.z" >&2; exit 2; }
  RELEASE_DIR="$OUT/release/$RELEASE_PREFIX$VERSION"
  if [[ $ARCH == all ]]; then
    [[ -d $SSD ]] || not_ready "$SSD is not mounted"
    # The lock first: the files may be those of another session's run.
    "$VMLOCK" acquire "buildvm all package"
    # Both arches' files before either build: a run that fails half-way leaves no file of an earlier one.
    FILES=("FlyPad-$VERSION-"{aarch64,x86_64}.AppImage "flypad_${VERSION}_"{arm64,amd64}.deb)
    mkdir -p "$RELEASE_DIR"
    (cd "$RELEASE_DIR" && rm -f -- "${FILES[@]}" SHA256SUMS-linux.txt)
    for ARCH in arm64 amd64; do
      "${BASH_SOURCE[0]}" "$ARCH" package ${PACKAGE_ARGS[@]+"${PACKAGE_ARGS[@]}"}
    done
    SUMS="$(cd "$RELEASE_DIR" && shasum -a 256 -- "${FILES[@]}")"
    tee "$RELEASE_DIR/SHA256SUMS-linux.txt" <<<"$SUMS"
    echo "$RELEASE_DIR"
    exit
  fi
  APPIMAGE="FlyPad-$VERSION-$APPIMAGE_ARCH.AppImage"
  DEB="flypad_${VERSION}_$ARCH.deb"
fi
if [[ $MODE == publish && ! -f $TOP/$APP_PROJECT ]]; then
  echo "publish: $APP_PROJECT not found in $TOP" >&2
  exit 1
fi

# --- preflight ------------------------------------------------------------------------------------

[[ -d $SSD ]] || not_ready "$SSD is not mounted"
[[ -f $REGISTRY ]] || not_ready "no $ROLE in linux-vms.conf"
VM="$(sed -n "s/^$ROLE=//p" "$REGISTRY" | head -n 1)"
[[ -n $VM ]] || not_ready "no $ROLE in linux-vms.conf"
vmpal info "$VM" --json >/dev/null 2>&1 || not_ready "VMPal does not know the $ROLE VM"
mkdir -p "$OUT/incoming" "$OUT/logs" "$OUT/publish"

"$VMLOCK" acquire "buildvm $ARCH $MODE"
"$VMLOCK" switch "$VM"

# Busy: another controller, a mask, or no command execution. The CLI status has no exec-jobs field,
# so running exec jobs are left to the Linux lock and the caller's vmpal_status.
STATUS="$(vmpal status "$VM" --json)" || not_ready "$ROLE VM has no status"
BUSY="$(jq -r '[
    (if .controller != "free" then "controller " + (.controller | tostring) else empty end),
    (if (.mask.state // "off") != "off" then "mask " + .mask.state else empty end),
    (if .executionAvailable != true then "no command execution" else empty end)
  ] | join(", ")' <<<"$STATUS")"
[[ -z $BUSY ]] || not_ready "$ROLE VM is busy: $BUSY"

# --- modes ----------------------------------------------------------------------------------------

# sync: tar the files of this checkout that the Linux build needs, copy the tar in, mirror it into
# $ROOT/src, chown to BUILD_USER. Tracked and untracked-unignored files that exist, without build output,
# node_modules or dotenv files. With --ref (COMMIT set): the files of that commit instead.
do_sync() {
  local tar="$OUT/incoming/src-$ARCH.tar" list p name base="$TOP" snap=""
  list="$(mktemp)"
  if [[ -n $COMMIT ]]; then
    snap="$(mktemp -d)"
    git -C "$TOP" archive "$COMMIT" | tar -x -C "$snap"
    base="$snap"
  fi
  { if [[ -n $COMMIT ]]; then git -C "$TOP" ls-tree -r -z --name-only "$COMMIT"; else git -C "$TOP" ls-files -z -co --exclude-standard; fi; } |
    while IFS= read -r -d '' p; do
    [[ -e $base/$p || -L $base/$p ]] || continue
    name="${p##*/}"
    [[ /$p =~ /(bin|obj|node_modules)/ || $name == .env || $name == .env.* ]] && continue
    case "$p" in
      linux/* | App/EditorWeb/* | assets/logo_256.png | assets/file-icons/* | LICENSE | windows/*.props | windows/global.json) ;;
      windows/src/FlyPad.Core/* | windows/tests/FlyPad.Core.Tests/*) ;;
      *) continue ;;
    esac
    printf '%s\0' "$p"
  done >"$list"
  (cd "$base" && COPYFILE_DISABLE=1 tar -cf "$tar" --no-xattrs --no-mac-metadata --null -T "$list")
  rm -rf -- "$list" "$snap"
  vmpal cp "$tar" "$VM:$ROOT/incoming/src.tar" >/dev/null
  vm_root "mkdir -p $ROOT/incoming/tree $ROOT/src
find $ROOT/incoming/tree -mindepth 1 -delete
tar --warning=no-unknown-keyword -xf $ROOT/incoming/src.tar -C $ROOT/incoming/tree
rsync -a --delete $ROOT/incoming/tree/ $ROOT/src/
find $ROOT/incoming/tree -mindepth 1 -delete
chown -R $BUILD_USER:$BUILD_USER $ROOT
echo \"synced \$(find $ROOT/src -type f | wc -l) files into $ROOT/src\""
}

do_setup() {
  vm_root "id $BUILD_USER >/dev/null 2>&1 || { echo 'not ready: no build user $BUILD_USER in the VM' >&2; exit 1; }
missing=''
for p in ${APT_PACKAGES[*]}; do
  dpkg-query -W -f='\${Status}' \"\$p\" 2>/dev/null | grep -q 'install ok installed' || missing=\"\$missing \$p\"
done
if [ -z \"\$missing\" ]; then
  echo 'apt: already installed (${#APT_PACKAGES[@]} packages)'
else
  echo \"apt: installing\$missing\"
  apt-get update -q
  DEBIAN_FRONTEND=noninteractive apt-get install -y -q --no-install-recommends \$missing
fi
mkdir -p $ROOT/src $ROOT/dotnet $ROOT/nuget $ROOT/artifacts $ROOT/home $ROOT/cache $ROOT/publish $ROOT/incoming
chown -R $BUILD_USER:$BUILD_USER $ROOT"
  vm_build "$NOT_ROOT
if dotnet --list-sdks 2>/dev/null | grep -q '^$DOTNET_SDK '; then
  echo 'dotnet: SDK $DOTNET_SDK already installed'
else
  echo 'dotnet: installing SDK $DOTNET_SDK'
  curl --proto '=https' -fsSL https://dot.net/v1/dotnet-install.sh -o $ROOT/cache/dotnet-install.sh
  bash $ROOT/cache/dotnet-install.sh --version $DOTNET_SDK --install-dir $ROOT/dotnet --no-path
fi
dotnet --version"
}

do_gate() {
  local log="$OUT/logs/gate-$ARCH.log" rc=0
  do_sync
  vm_build "$NOT_ROOT
cpus=\$(nproc)
cd $ROOT/src/linux
dotnet build FlyPad.Linux.slnx --artifacts-path $ROOT/artifacts -warnaserror -nologo -v:minimal -maxcpucount:\$cpus" 2>&1 | tee "$log" || rc=$?
  [[ $rc -eq 0 ]] || { echo "gate: build failed ($rc), log $log" >&2; exit "$rc"; }
  vm_build "$NOT_ROOT
cpus=\$(nproc)
cd $ROOT/src
n=0
if [ -d linux/tests ]; then
  for p in \$(find linux/tests -name '*.csproj' | sort); do
    n=\$((n + 1))
    dotnet test \"\$p\" --artifacts-path $ROOT/artifacts -nologo -maxcpucount:\$cpus </dev/null
  done
fi
echo \"\$n Linux test project(s)\"
dotnet test windows/tests/FlyPad.Core.Tests/FlyPad.Core.Tests.csproj --artifacts-path $ROOT/artifacts -nologo \
  -maxcpucount:\$cpus </dev/null" 2>&1 | tee -a "$log" || rc=$?
  [[ $rc -eq 0 ]] || { echo "gate: tests failed ($rc), log $log" >&2; exit "$rc"; }
  echo "gate OK $ARCH"
}

# The build VM has no WebKitGTK 6 and an old GTK (Ubuntu 22.04), so the native libraries are expected to
# be reported missing there; what must hold is the version and the editor files. A FAILED line with
# editor=ok is reported as OK with a note (the raw output is printed first); any other failure stays one.
do_self_check() {
  local dir="${1:-$ROOT/publish/$RID}" out rc=0
  out="$(vm_build "$NOT_ROOT
cd $dir
[ -x ./$APP_EXE ] || { echo \"self-check: no $APP_EXE in $dir\" >&2; exit 1; }
rc=0
./$APP_EXE --self-check || rc=\$?
echo \"exit=\$rc\"" 2>&1)" || rc=$?
  printf '%s\n' "$out"
  [[ $rc -eq 0 ]] || { echo "self-check: could not run ($rc)" >&2; exit "$rc"; }
  if grep -q '^self-check OK ' <<<"$out"; then
    return 0
  elif grep -q '^self-check FAILED .* editor=ok$' <<<"$out"; then
    echo "self-check OK $(grep '^self-check FAILED' <<<"$out" | sed 's/^self-check FAILED //') (build VM: the native libraries above may be missing)"
  else
    echo "self-check: failed" >&2
    exit 1
  fi
}

# publish_script [<dotnet argument>]: the VM script that publishes the app into $ROOT/publish/$RID.
publish_script() {
  cat <<EOS
cpus=\$(nproc)
mkdir -p $ROOT/publish/$RID
find $ROOT/publish/$RID -mindepth 1 -delete
cd $ROOT/src
dotnet publish $APP_PROJECT -c $CONFIG -r $RID --self-contained true \\
  --artifacts-path $ROOT/artifacts -o $ROOT/publish/$RID -nologo -v:minimal -maxcpucount:\$cpus $*
EOS
}

do_publish() {
  do_sync
  vm_build "$NOT_ROOT
$(publish_script)
tar -C $ROOT/publish -cf $ROOT/publish/$RID.tar $RID"
  vmpal cp "$VM:$ROOT/publish/$RID.tar" "$OUT/incoming/$RID.tar" >/dev/null
  rm -rf -- "${OUT:?}/publish/${RID:?}"
  tar -xf "$OUT/incoming/$RID.tar" -C "$OUT/publish"
  echo "$OUT/publish/$RID"
  do_self_check
}

# fetch_pinned <sha256> <url> <file>, run in the VM: downloads <file> once, and checks its sha256 on every use.
fetch_pinned() {
  if ! echo "$1  $3" | sha256sum --check --status 2>/dev/null; then
    echo "downloading ${3##*/}"
    curl --proto '=https' -fsSL --retry 5 --retry-delay 5 --retry-all-errors --connect-timeout 30 -o "$3.part" "$2"
    echo "$1  $3.part" | sha256sum --check --quiet
    mv "$3.part" "$3"
  fi
}

# clear_appimage_magic <file>, run in the VM: zeroes the "AI\x02" in an AppImage's ELF header. With them the amd64 VM
# (Rosetta) can't run the file ("Exec format error"), probably because its binfmt entry expects zeros there.
clear_appimage_magic() {
  printf '\0\0\0' | dd of="$1" bs=1 seek=8 conv=notrunc status=none
}

# Run in the VM: makes $APPIMAGE and $DEB in $ROOT/publish/package from the published app ($ROOT/publish/$RID).
# GTK, libadwaita and WebKitGTK are the system's libraries (the .deb's Depends): nothing of them is bundled.
package_in_vm() {
  local work="$ROOT/publish/package" src="$ROOT/src" id=$APP_ID
  local tool="$ROOT/cache/appimagetool-${APPIMAGETOOL_RELEASE##*/}-$APPIMAGE_ARCH"
  local runtime="$ROOT/cache/appimage-runtime-${APPIMAGE_RUNTIME_RELEASE##*/}-$APPIMAGE_ARCH"
  local appdir="$work/AppDir" deb="$work/deb" app tree f list got
  local conffiles=(/etc/apt/sources.list.d/flypad.sources /etc/apt/keyrings/flypad-archive-keyring.pgp)
  app="$appdir/usr/lib/flypad"
  rm -rf "$work"
  mkdir -p "$appdir/usr/lib" "$deb/usr/lib" "$deb/usr/bin" "$deb/DEBIAN"

  got="$("$ROOT/publish/$RID/$APP_EXE" --version)"
  [[ $got == "$VERSION" ]] || { echo "package: the published app is $got, not $VERSION" >&2; exit 1; }
  [[ -f $ROOT/publish/$RID/EditorWeb/editor.html ]] || { echo "package: no EditorWeb/editor.html in the publish" >&2; exit 1; }
  file -b "$ROOT/publish/$RID/$APP_EXE" | grep -q "ELF 64-bit.*$ELF_MACHINE" ||
    { echo "package: $APP_EXE is not an $ELF_MACHINE ELF: $(file -b "$ROOT/publish/$RID/$APP_EXE")" >&2; exit 1; }

  cp -a "$ROOT/publish/$RID" "$app"
  [[ $CONFIG == Debug ]] || find "$app" -name '*.pdb' -delete
  cp -a "$app" "$deb/usr/lib/"
  for tree in "$appdir" "$deb"; do
    install -D "$src/linux/packaging/$id.desktop" "$tree/usr/share/applications/$id.desktop"
    install -D "$src/linux/packaging/$id.metainfo.xml" "$tree/usr/share/metainfo/$id.metainfo.xml"
    install -D "$src/assets/logo_256.png" "$tree/usr/share/icons/hicolor/256x256/apps/$id.png"
    install -D "$src/LICENSE" "$tree/usr/share/doc/flypad/copyright"
  done

  # The .deb: the wrapper, and its apt source and keyring as conffiles (dpkg keeps a user's edit, "Enabled: no" or deletion; a purge removes them).
  install "$src/linux/packaging/deb/flypad" "$deb/usr/bin/flypad"
  install -D -m 644 "$src/linux/packaging/deb/flypad.sources" "$deb/etc/apt/sources.list.d/flypad.sources"
  install -D -m 644 "$src/linux/packaging/deb/flypad-archive-keyring.pgp" "$deb/etc/apt/keyrings/flypad-archive-keyring.pgp"
  printf '%s\n' "${conffiles[@]}" >"$deb/DEBIAN/conffiles"
  sed -e "s/@VERSION@/$VERSION/" -e "s/@ARCH@/$ARCH/" -e "s/@INSTALLED_SIZE@/$(du -sk "$deb/usr" | cut -f1)/" \
    "$src/linux/packaging/deb/control.in" >"$deb/DEBIAN/control"

  # The AppImage: AppRun, and the desktop file and icon at the root; its Exec is AppRun.
  install "$src/linux/packaging/AppRun" "$appdir/AppRun"
  sed -i 's/^Exec=.*/Exec=AppRun %F/' "$appdir/usr/share/applications/$id.desktop"
  cp "$appdir/usr/share/applications/$id.desktop" "$appdir/usr/share/icons/hicolor/256x256/apps/$id.png" "$appdir/"

  for tree in "$appdir" "$deb"; do
    find "$tree" -type d -exec chmod 755 {} +
    find "$tree" -type f -exec chmod 644 {} +
    for f in AppRun usr/bin/flypad usr/lib/flypad/$APP_EXE usr/lib/flypad/createdump; do
      [[ ! -e $tree/$f ]] || chmod 755 "$tree/$f"
    done
    desktop-file-validate "$tree/usr/share/applications/$id.desktop"
    appstreamcli validate --no-net "$tree/usr/share/metainfo/$id.metainfo.xml"
  done

  cd "$work"
  dpkg-deb --build --root-owner-group deb "$DEB"
  dpkg-deb -I "$DEB"
  list="$(dpkg-deb -c "$DEB")"
  [[ "$(awk '{ print $2 }' <<<"$list" | sort -u)" == root/root ]] || { echo "package: $DEB has files not owned by root" >&2; exit 1; }
  for f in Package:flypad Version:$VERSION Architecture:$ARCH; do
    [[ "$(dpkg-deb -f "$DEB" "${f%%:*}")" == "${f#*:}" ]] || { echo "package: $DEB field ${f%%:*} is not ${f#*:}" >&2; exit 1; }
  done
  dpkg-deb -f "$DEB" Depends | grep -q 'libwebkitgtk-6.0-4' || { echo "package: $DEB has no WebKitGTK Depends" >&2; exit 1; }
  grep -q ' \./usr/lib/flypad/EditorWeb/editor.html$' <<<"$list" || { echo "package: $DEB has no EditorWeb/editor.html" >&2; exit 1; }
  grep -q ' \./usr/bin/flypad$' <<<"$list" || { echo "package: $DEB has no /usr/bin/flypad" >&2; exit 1; }
  if grep -Eq 'libgtk-4|libadwaita|libwebkitgtk|libjavascriptcoregtk' <<<"$list"; then echo "package: $DEB bundles GTK or WebKit" >&2; exit 1; fi
  [[ "$(dpkg-deb -I "$DEB" conffiles)" == "$(printf '%s\n' "${conffiles[@]}")" ]] ||
    { echo "package: $DEB conffiles are not ${conffiles[*]}" >&2; exit 1; }
  for f in "${conffiles[@]}"; do
    awk -v f=".$f" '$1 == "-rw-r--r--" && $2 == "root/root" && $6 == f { found = 1 } END { exit !found }' <<<"$list" ||
      { echo "package: $DEB lacks $f as -rw-r--r-- root/root" >&2; exit 1; }
  done
  dpkg-deb -x "$DEB" "$work/check"

  fetch_pinned "$APPIMAGETOOL_SHA256" "$APPIMAGETOOL_RELEASE/appimagetool-$APPIMAGE_ARCH.AppImage" "$tool"
  fetch_pinned "$APPIMAGE_RUNTIME_SHA256" "$APPIMAGE_RUNTIME_RELEASE/runtime-$APPIMAGE_ARCH" "$runtime"
  install "$tool" "$work/appimagetool"
  clear_appimage_magic "$work/appimagetool"
  # No FUSE in the VM. appstreamcli ran above: appimagetool looks only for *.appdata.xml.
  ARCH="$APPIMAGE_ARCH" APPIMAGE_EXTRACT_AND_RUN=1 ./appimagetool --no-appstream --runtime-file "$runtime" AppDir "$APPIMAGE"
  [[ -s $APPIMAGE ]] || { echo "package: no $APPIMAGE" >&2; exit 1; }
  file -b "$APPIMAGE" | grep -q "ELF 64-bit.*$ELF_MACHINE" || { echo "package: $APPIMAGE is not an $ELF_MACHINE ELF" >&2; exit 1; }
  ls -l "$APPIMAGE" "$DEB"
}

do_package() {
  local f
  # The other arch's files stay and may be from an older run, so one arch never leaves checksums: only "all" writes them.
  mkdir -p "$RELEASE_DIR"
  rm -f "$RELEASE_DIR/$APPIMAGE" "$RELEASE_DIR/$DEB" "$RELEASE_DIR/SHA256SUMS-linux.txt"
  do_setup
  do_sync
  vm_build "$NOT_ROOT
$(publish_script "-p:Version=$VERSION")"
  vm_build "$NOT_ROOT
$(declare -p ROOT RID ARCH CONFIG VERSION APP_EXE APP_ID APPIMAGE DEB APPIMAGE_ARCH ELF_MACHINE APPIMAGETOOL_RELEASE \
    APPIMAGETOOL_SHA256 APPIMAGE_RUNTIME_RELEASE APPIMAGE_RUNTIME_SHA256)
$(declare -f fetch_pinned clear_appimage_magic package_in_vm)
package_in_vm"
  for f in "$APPIMAGE" "$DEB"; do
    vmpal cp "$VM:$ROOT/publish/package/$f" "$RELEASE_DIR/$f" >/dev/null
  done
  # The self-check of the .deb's own tree (the build VM lacks the native libraries; the version and the editor files count).
  do_self_check "$ROOT/publish/package/check/usr/lib/flypad" | tee "$OUT/logs/package-$ARCH.log"
  grep -q "^self-check OK version=$VERSION editor=ok" "$OUT/logs/package-$ARCH.log" ||
    { echo "package: the self-check is not OK for version $VERSION" >&2; exit 1; }
  echo "$RELEASE_DIR"
  echo "package OK $ARCH"
}

do_clean() {
  vm_root "echo \"before: \$(du -sh $ROOT)\"
for d in $ROOT/artifacts $ROOT/publish; do
  [ ! -d \$d ] || find \$d -mindepth 1 -delete
done
echo \"after: \$(du -sh $ROOT)\""
}

case "$MODE" in
  setup) do_setup ;;
  sync) do_sync ;;
  gate) do_gate ;;
  publish) do_publish ;;
  package) do_package ;;
  self-check) do_self_check ;;
  clean) do_clean ;;
esac
