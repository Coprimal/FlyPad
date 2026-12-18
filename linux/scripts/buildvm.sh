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
#   buildvm.sh <arm64|amd64> clean             empty the VM's build output (artifacts/, publish/), keep its caches and
#                                               SDK; prints the size before and after. No sync
#
# VM ids come from the registry linux-vms.conf (FLYPAD_LINUX_VMS_CONF overrides its path). The script
# takes the Linux lock (vmlock.sh acquire + switch) and never releases it. FLYPAD_SESSION is required.
# Exit codes: 75 lock held, 76 a Linux VM runs without a lock, 124 a VM command timed out.
#
# The VM runs everything under /build/FlyPad. Root only installs apt packages and makes folders; builds and
# tests run as BUILD_USER through setpriv. Package (AppImage, .deb) comes with task 10.2.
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
# apt packages: what the .NET SDK and the build need. The packaging tools join them with task 10.2.
APT_PACKAGES=(curl ca-certificates rsync libicu70 file)

# Exported in every build-user command inside the VM.
ENV_PROLOGUE="export HOME=$ROOT/home DOTNET_ROOT=$ROOT/dotnet NUGET_PACKAGES=$ROOT/nuget/ \
DOTNET_CLI_HOME=$ROOT/home XDG_CACHE_HOME=$ROOT/cache PATH=$ROOT/dotnet:/usr/local/bin:/usr/bin:/bin \
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1"

usage() {
  echo "usage: FLYPAD_SESSION=<session> buildvm.sh <arm64|amd64> <setup|sync|gate|publish [--debug]|self-check|clean>" >&2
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
  arm64) ROLE=build-arm64 RID=linux-arm64 ;;
  amd64) ROLE=build-amd64 RID=linux-x64 ;;
  *) usage ;;
esac
CONFIG=Release
case "$MODE" in
  setup | sync | gate | self-check | clean) [[ $# -eq 0 ]] || usage ;;
  publish)
    [[ $# -eq 0 || ($# -eq 1 && $1 == --debug) ]] || usage
    [[ $# -eq 1 ]] && CONFIG=Debug
    ;;
  *) usage ;;
esac
SESSION="${FLYPAD_SESSION:-}"
[[ -n $SESSION ]] || { echo "FLYPAD_SESSION is required" >&2; exit 2; }

TOP="$(git -C "$SCRIPT_DIR" rev-parse --show-toplevel)"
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
# node_modules or dotenv files.
do_sync() {
  local tar="$OUT/incoming/src-$ARCH.tar" list p name
  list="$(mktemp)"
  git -C "$TOP" ls-files -z -co --exclude-standard | while IFS= read -r -d '' p; do
    [[ -e $TOP/$p || -L $TOP/$p ]] || continue
    name="${p##*/}"
    [[ /$p =~ /(bin|obj|node_modules)/ || $name == .env || $name == .env.* ]] && continue
    case "$p" in
      linux/* | App/EditorWeb/* | assets/logo_256.png | windows/*.props | windows/global.json) ;;
      windows/src/FlyPad.Core/* | windows/tests/FlyPad.Core.Tests/*) ;;
      *) continue ;;
    esac
    printf '%s\0' "$p"
  done >"$list"
  (cd "$TOP" && COPYFILE_DISABLE=1 tar -cf "$tar" --no-xattrs --no-mac-metadata --null -T "$list")
  rm -f "$list"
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
  local dir="$ROOT/publish/$RID" out rc=0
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

do_publish() {
  do_sync
  vm_build "$NOT_ROOT
cpus=\$(nproc)
mkdir -p $ROOT/publish/$RID
find $ROOT/publish/$RID -mindepth 1 -delete
cd $ROOT/src
dotnet publish $APP_PROJECT -c $CONFIG -r $RID --self-contained true \
  --artifacts-path $ROOT/artifacts -o $ROOT/publish/$RID -nologo -v:minimal -maxcpucount:\$cpus
tar -C $ROOT/publish -cf $ROOT/publish/$RID.tar $RID"
  vmpal cp "$VM:$ROOT/publish/$RID.tar" "$OUT/incoming/$RID.tar" >/dev/null
  rm -rf -- "${OUT:?}/publish/${RID:?}"
  tar -xf "$OUT/incoming/$RID.tar" -C "$OUT/publish"
  echo "$OUT/publish/$RID"
  do_self_check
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
  self-check) do_self_check ;;
  clean) do_clean ;;
esac
