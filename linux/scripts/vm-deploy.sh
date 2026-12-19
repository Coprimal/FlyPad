#!/usr/bin/env bash
# Copies a FlyPad Linux build into the Linux test VM's ~/Downloads, and optionally launches it.
#
#   vm-deploy.sh <publish|dir|.AppImage|.deb> --name <name> [--launch [--launcher]] [--env K=V]...
#
# <publish> is the last arm64 publish folder ($OUT/publish/linux-arm64); <dir> is any publish folder holding
# the FlyPad executable. The build is zipped on the Mac, copied in with vmpal cp and unzipped into
# ~/Downloads/flypad-<name>/; every older flypad-* zip and folder there is deleted first, and the units
# flypad-* are stopped. --launch runs a folder or an AppImage in the user session as the transient unit
# flypad-<name> (systemd-run --user, KillMode=process so an in-app relaunch outlives the unit, as it does in
# GNOME's app scope) and prints its journal. --env K=V (repeatable) sets an environment variable of the
# unit, for Debug options. --launcher (with --launch) names the unit app-gnome-com.math2it.flypad-1, as GNOME's launcher
# does, so the GlobalShortcuts portal accepts the app id (Registry.Register; spikes/decisions.md S3). A .deb is only copied: installing it needs root (by hand in the VM).
#
# The VM id comes from the registry linux-vms.conf, line test= (FLYPAD_LINUX_VMS_CONF overrides its path).
# The script takes the Linux lock (vmlock.sh acquire + switch, which stops a build VM this session started)
# and never releases it. FLYPAD_SESSION is required. Exit codes: 2 usage, 1 not ready, 75 lock held,
# 76 a Linux VM runs without a lock.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
VMLOCK="$SCRIPT_DIR/vmlock.sh"
SSD=/Volumes/Thi2TB
REGISTRY="${FLYPAD_LINUX_VMS_CONF:-$SSD/vmpal-build/linux-vms.conf}"
PUBLISH_DEFAULT="$SSD/vmpal-build/FlyPad/publish/linux-arm64"
VMPAL_MACHINE='/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine'
APP_EXE=FlyPad

usage() {
  echo "usage: FLYPAD_SESSION=<session> vm-deploy.sh <publish|dir|.AppImage|.deb> --name <name> [--launch [--launcher]] [--env K=V]..." >&2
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

# vm_user <script>: run a bash script in the test VM as its account (exec's default there), from home.
# systemctl --user needs XDG_RUNTIME_DIR, which exec may not set.
vm_user() {
  # shellcheck disable=SC2016
  vmpal exec "$VM" --timeout 10m -- /bin/bash -lc \
    'export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}"; set -eo pipefail; cd ~; '"$1"
}

# --- arguments, checked before the lock or a VM is touched ---------------------------------------

INPUT=""
NAME=""
LAUNCH=0
LAUNCHER=0
ENVS=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --launch) LAUNCH=1 ;;
    --launcher) LAUNCHER=1 ;;
    --name)
      [[ $# -ge 2 ]] || usage
      NAME="$2"
      shift
      ;;
    --env)
      [[ $# -ge 2 && $2 =~ ^[A-Za-z_][A-Za-z0-9_]*=.*$ ]] || usage
      ENVS+=("$2")
      shift
      ;;
    -*) usage ;;
    *) [[ -z $INPUT ]] || usage; INPUT="$1" ;;
  esac
  shift
done
[[ -n $INPUT && -n $NAME ]] || usage
[[ $NAME =~ ^[A-Za-z0-9._-]+$ ]] || { echo "deploy: --name must be letters, digits, . _ -" >&2; exit 2; }
SESSION="${FLYPAD_SESSION:-}"
[[ -n $SESSION ]] || { echo "FLYPAD_SESSION is required" >&2; exit 2; }

[[ $INPUT != publish ]] || INPUT="$PUBLISH_DEFAULT"
INPUT="${INPUT%/}"
if [[ -d $INPUT ]]; then
  KIND=dir
  [[ -f $INPUT/$APP_EXE ]] || { echo "deploy: no $APP_EXE in $INPUT" >&2; exit 2; }
elif [[ -f $INPUT && $INPUT == *.AppImage ]]; then
  KIND=appimage
elif [[ -f $INPUT && $INPUT == *.deb ]]; then
  KIND=deb
else
  echo "deploy: $INPUT is not a folder, an .AppImage or a .deb" >&2
  exit 2
fi
if [[ $KIND == dir ]]; then
  INPUT="$(cd "$INPUT" && pwd)"
else
  INPUT="$(cd "$(dirname "$INPUT")" && pwd)/$(basename "$INPUT")"
fi
BASE="$(basename "$INPUT")"
# Every name this script creates in ~/Downloads starts with flypad-, so the cleanup finds them all.
ZIP_NAME="flypad-$NAME.zip"
DEST="Downloads/flypad-$NAME"
UNIT="flypad-$NAME"
[[ $LAUNCHER -eq 0 ]] || UNIT="app-gnome-com.math2it.flypad-1"
if [[ $KIND == dir ]]; then
  APP="$DEST/$BASE/$APP_EXE"
else
  APP="$DEST/$BASE"
fi
# The unit's --setenv arguments, quoted once for the VM's shell.
SETENV=""
for e in ${ENVS[@]+"${ENVS[@]}"}; do
  SETENV="$SETENV --setenv=$(printf '%q' "$e")"
done

[[ -f $REGISTRY ]] || not_ready "no test in linux-vms.conf"
VM="$(sed -n 's/^test=//p' "$REGISTRY" | head -n 1)"
[[ -n $VM ]] || not_ready "no test in linux-vms.conf"

# --- preflight ------------------------------------------------------------------------------------

# info works on a stopped VM (status --json exits 1 with no output there).
INFO="$(vmpal info "$VM" --json 2>/dev/null)" || not_ready "VMPal does not know the test VM"
PROBLEM="$(jq -r '[
    (if .guest != "linux" then "not a Linux VM" else empty end),
    (if .agentControl != true then "agent control is off" else empty end),
    (if .problem != null then "problem " + (.problem | tostring) else empty end),
    (if .activity != null then "activity " + (.activity | tostring) else empty end)
  ] | join(", ")' <<<"$INFO")"
[[ -z $PROBLEM ]] || not_ready "test VM: $PROBLEM"

"$VMLOCK" acquire "deploy"
"$VMLOCK" switch "$VM"

# Busy: another controller, a mask, or no command execution (the CLI status has no exec-jobs field).
STATUS="$(vmpal status "$VM" --json)" || not_ready "test VM has no status"
BUSY="$(jq -r '[
    (if .controller != "free" then "controller " + (.controller | tostring) else empty end),
    (if (.mask.state // "off") != "off" then "mask " + .mask.state else empty end),
    (if .executionAvailable != true then "no command execution" else empty end)
  ] | join(", ")' <<<"$STATUS")"
[[ -z $BUSY ]] || not_ready "test VM is busy: $BUSY"

# --- deploy ---------------------------------------------------------------------------------------

TMP="$(mktemp -d)"
trap 'rm -rf -- "$TMP"' EXIT

# Stop the previous runs before their files go, then delete older flypad-* zips and folders. No rm in
# the VM: find -depth -delete removes each folder's content first.
vm_user "systemctl --user stop 'flypad-*' 'app-*-com.math2it.flypad-*' >/dev/null 2>&1 || true
mkdir -p Downloads
echo \"~/Downloads before cleanup: \$(du -sh Downloads | cut -f1)\"
find Downloads -mindepth 1 -maxdepth 1 -name 'flypad-*' -printf 'deleting ~/%p\n'
find Downloads -mindepth 1 -depth -path 'Downloads/flypad-*' -delete
echo \"~/Downloads after cleanup: \$(du -sh Downloads | cut -f1)\""

# A folder keeps its own name in the zip (--keepParent); a single file would get its parent's name
# with --keepParent, so it goes in alone.
if [[ $KIND == dir ]]; then
  ditto -c -k --norsrc --keepParent "$INPUT" "$TMP/$ZIP_NAME"
else
  ditto -c -k --norsrc "$INPUT" "$TMP/$ZIP_NAME"
fi
vmpal cp "$TMP/$ZIP_NAME" "$VM:Downloads" >/dev/null

# python3's zipfile drops the file modes, so only the app's own exec bit is restored there: other
# bundled executables (e.g. createdump) stay non-executable on that path.
CHMOD=""
[[ $KIND == deb ]] || CHMOD="chmod +x $(printf '%q' "$APP")"
vm_user "mkdir -p $(printf '%q' "$DEST")
if command -v unzip >/dev/null 2>&1; then
  unzip -q -o $(printf '%q' "Downloads/$ZIP_NAME") -d $(printf '%q' "$DEST")
else
  python3 -m zipfile -e $(printf '%q' "Downloads/$ZIP_NAME") $(printf '%q' "$DEST")
fi
[ -f $(printf '%q' "$APP") ] || { echo $(printf '%q' "deploy: no $APP after unzip") >&2; exit 1; }
$CHMOD
echo \"deployed: \$HOME/\"$(printf '%q' "$APP")"

if [[ $KIND == deb ]]; then
  echo "note: the .deb is only copied; installing it needs root (pkexec/apt in the VM)"
  [[ $LAUNCH -eq 0 ]] || echo "note: --launch skipped for a .deb"
  exit 0
fi
[[ $LAUNCH -eq 1 ]] || exit 0

# --- launch ---------------------------------------------------------------------------------------

# The unit inherits the user manager's environment. Right after a cold start the GNOME session may
# not have imported DISPLAY/WAYLAND_DISPLAY yet: wait up to 60 s, then fall back to DISPLAY=:0
# (XWayland), which FlyPad's X11 backend uses. The journal is read from the launch on, so an earlier
# run's lines don't show.
vm_user "for i in \$(seq 30); do
  env=\"\$(systemctl --user show-environment 2>/dev/null || true)\"
  grep -qE '^(DISPLAY|WAYLAND_DISPLAY)=' <<<\"\$env\" && break
  sleep 2
done
display=''
grep -q '^DISPLAY=' <<<\"\$env\" || display='--setenv=DISPLAY=:0'
systemctl --user stop $UNIT >/dev/null 2>&1 || true
systemctl --user reset-failed $UNIT >/dev/null 2>&1 || true
since=\"\$(date '+%Y-%m-%d %H:%M:%S')\"
systemd-run --user --collect --unit $UNIT --property=KillMode=process \$display$SETENV \"\$HOME/\"$(printf '%q' "$APP")
sleep 5
echo \"$UNIT: \$(systemctl --user is-active $UNIT 2>/dev/null || true)\"
journalctl --user -u $UNIT --since \"\$since\" -n 80 --no-pager"
