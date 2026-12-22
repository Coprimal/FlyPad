#!/usr/bin/env bash
# Builds the FlyPad Windows app in the Windows VM from this checkout (the WinUI build needs Windows: its XAML
# compiler, makepri.exe and mt.exe are Windows-only exes).
#
#   windows/scripts/vm-build.sh                                 # Debug app, arm64
#   windows/scripts/vm-build.sh -Arch x64                       # x64 cross-build (runs emulated)
#   windows/scripts/vm-build.sh -Arch both -Test                # both apps, then the tests
#   windows/scripts/vm-build.sh -NoApp -Test                    # tests only
#   windows/scripts/vm-build.sh -Configuration Release
#   FLYPAD_LOCK_SESSION=<session> windows/scripts/vm-build.sh -Launch   # build, then start the app in the VM
#
# Takes the VM's lock (see "Lock" below) first, then checks that the VM is ready (its SSD mounted,
# VMPal Tools connected, no agent or mask on it), starting it when it is stopped or suspended. Then mirrors
# the windows/ sources (tracked and untracked, not ignored) plus the files the App project links from outside
# windows/ (App/EditorWeb/, assets/logo.png, assets/file-icons/) to ~/Downloads/FlyPadBuild-src, the VM's Z:\Downloads\FlyPadBuild-src,
# keeping timestamps so MSBuild stays incremental, and runs vm-build.ps1 there. Arguments go to vm-build.ps1
# (-Arch arm64|x64|both, -Configuration Debug|Release, -Test, -NoApp), except -Launch: after a successful build it
# stops any running FlyPad in the VM and starts C:\Build\FlyPad\app\<arch>\FlyPad.exe (arm64 for -Arch both) in its
# own exec.
#
# Lock: with FLYPAD_LOCK_SESSION set, the caller already holds the lock (project=FlyPad, session=<that value>);
# this script reuses it and never deletes it or stops the VM (it only appends started_vm= when it starts the VM).
# Without it, the lock must be absent: this script takes it and, on exit, stops the VM if it started it and
# removes the lock. -Launch needs FLYPAD_LOCK_SESSION (the launched app keeps the VM in use after this script).
# Each Windows VM has its own lock file (global CLAUDE.md "The VMs"): ~/.vmpal-locks/windows.lock for WinVM1 (any
# case), ~/.vmpal-locks/windows-<VM>.lock for every other VM; FLYPAD_WIN_LOCK=<path> names another one.
#
# Exit status: 0 success; 75 the Windows VM is not available now (the lock is held by someone else, or the VM is
# busy: an agent or a mask on it, another build running in it), wait and re-run; 3 lock contract misuse; 2 bad
# flags; anything else a build or test failure, or a hard not-ready case (SSD unmounted, VM missing, VMPal not
# running).
set -euo pipefail

# The default is the Windows VM's name from the global CLAUDE.md "The VMs" list; FLYPAD_WIN_VM overrides it.
VM="${FLYPAD_WIN_VM:-WinVM2}"
if command -v vmpal >/dev/null; then
  VMPAL=(vmpal)
else
  VMPAL=('/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli)
fi

# The lock names come from the global CLAUDE.md "The VMs": the first Windows VM's is windows.lock, every other one's
# windows-<VM>.lock.
case "$(printf '%s' "$VM" | tr '[:upper:]' '[:lower:]')" in
  winvm1) default_lock="$HOME/.vmpal-locks/windows.lock" ;;
  *) default_lock="$HOME/.vmpal-locks/windows-$VM.lock" ;;
esac
lock="${FLYPAD_WIN_LOCK:-$default_lock}"
session="${FLYPAD_LOCK_SESSION:-}"
lock_taken=0 # 1 once this process created the lock (standalone run)
started=0    # 1 once this process asked VMPal to start the VM

lower() { printf '%s' "$1" | tr '[:upper:]' '[:lower:]'; }

# Prints the lock's value of key $1 (empty when absent).
lock_field() {
  awk -v k="$1" 'index($0, k "=") == 1 { print substr($0, length(k) + 2); exit }' "$lock" 2>/dev/null || true
}

held_by_other() {
  echo "busy: the Windows lock $lock is held by:" >&2
  sed 's/^/  /' "$lock" >&2 2>/dev/null || true
  exit 75
}

misuse() {
  echo "lock contract: $*" >&2
  exit 3
}

not_ready() {
  echo "not ready: $*" >&2
  exit 1
}

busy() {
  echo "busy: $*" >&2
  exit 75
}

bad_flags() {
  echo "$*" >&2
  echo "usage: vm-build.sh [-Arch arm64|x64|both] [-Configuration Debug|Release] [-Test] [-NoApp] [-Launch]" >&2
  exit 2
}

on_exit() {
  local rc=$?
  if [ "$lock_taken" = 1 ]; then
    if [ "$started" = 1 ]; then
      echo "==> stopping $VM (this run started it)" >&2
      "${VMPAL[@]}" stop "$VM" || echo "warning: could not stop $VM; stop it with: vmpal stop $VM" >&2
    fi
    if [ "$(lock_field session)" = "$session" ]; then
      rm -f "$lock"
    fi
  fi
  exit "$rc"
}
trap on_exit EXIT

launch=0
no_app=0
test=0
arch=arm64
configuration=Debug

# Sets option $1 (-arch or -configuration) to value $2, or exits 2 on a bad value.
set_option() {
  case "$1:$(lower "$2")" in
    -arch:arm64 | -arch:x64 | -arch:both) arch=$(lower "$2") ;;
    -configuration:debug) configuration=Debug ;;
    -configuration:release) configuration=Release ;;
    *) bad_flags "bad value for $1: '$2'" ;;
  esac
}

# Flags are checked here, before the lock, so a typo never touches the lock or the VM.
while [ $# -gt 0 ]; do
  low=$(lower "$1")
  case "$low" in
    -launch) launch=1 ;;
    -test) test=1 ;;
    -noapp) no_app=1 ;;
    -arch | -configuration)
      [ $# -ge 2 ] || bad_flags "$1 needs a value"
      set_option "$low" "$2"
      shift
      ;;
    -arch:* | -configuration:*) set_option "${low%%:*}" "${1#*:}" ;;
    *) bad_flags "unknown flag: $1" ;;
  esac
  shift
done
args=(-Arch "$arch" -Configuration "$configuration")
[ "$test" = 0 ] || args+=(-Test)
[ "$no_app" = 0 ] || args+=(-NoApp)
launch_arch=$arch
[ "$launch_arch" = both ] && launch_arch=arm64

repo=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)

# Lock, before anything else.
if [ "$launch" = 1 ] && [ -z "$session" ]; then
  misuse "-Launch needs FLYPAD_LOCK_SESSION (an orchestrator that holds the Windows lock and stops the VM)"
fi
if [ "$launch" = 1 ] && [ "$no_app" = 1 ]; then
  bad_flags "-Launch needs the app: drop -NoApp"
fi
if [ -n "$session" ]; then
  [ -f "$lock" ] || misuse "FLYPAD_LOCK_SESSION=$session is set but $lock does not exist"
  [ "$(lock_field project)" = FlyPad ] || held_by_other
  [ "$(lock_field session)" = "$session" ] ||
    misuse "$lock is held by FlyPad session '$(lock_field session)', not '$session'"
else
  if [ -e "$lock" ]; then held_by_other; fi
  session="vm-build-$$-$(date +%s)"
  mkdir -p "${lock%/*}"
  if ! (set -o noclobber
    printf 'project=FlyPad\nsession=%s\nstarted=%s\npurpose=vm-build\nvm=%s\n' \
      "$session" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$VM" >"$lock") 2>/dev/null; then
    held_by_other
  fi
  lock_taken=1
fi

# Readiness, before any copy. Each check fails closed: a missing field is not ready.
[ -d /Volumes/Thi2TB ] || not_ready "/Volumes/Thi2TB is not mounted (the VM lives on it)"

# `vmpal start --wait` returns once the VM can run commands, but VMPal Tools reconnect a little later (the sign-in
# finishes): a command started in that window dies with "VMPal Tools disconnected before reporting the result" (exit
# 125, outcome unknown), or "Cannot launch command". So wait until Windows has been up for SETTLE_SECONDS.
SETTLE_SECONDS=75
wait_settled() {
  local i up
  for i in $(seq 1 40); do
    up="$("${VMPAL[@]}" exec "$VM" --timeout 30 -- powershell.exe -NoProfile -NonInteractive -Command \
      '[int]((Get-Date) - (Get-CimInstance Win32_OperatingSystem).LastBootUpTime).TotalSeconds' 2>/dev/null |
      tr -d '\r\n ')" || up=""
    if [[ $up =~ ^[0-9]+$ ]] && [ "$up" -ge "$SETTLE_SECONDS" ]; then return 0; fi
    sleep 5
  done
  not_ready "$VM did not settle after its start"
}

# status fails on a VM that isn't running; info says its state either way.
info=$("${VMPAL[@]}" info "$VM" --json) || not_ready "$VM not found or VMPal not running"
state=$(jq -r '.state // ""' <<<"$info") || not_ready "$VM info is not JSON"
activity=$(jq -c '.activity' <<<"$info")
[ "$activity" = null ] || busy "$VM is busy: $activity"
case "$state" in
  running) ;;
  stopped | suspended)
    echo "==> starting $VM ($state)"
    # Recorded before the start, so a half-started VM is still stopped by its owner.
    started=1
    [ -z "$(tail -c 1 "$lock")" ] || echo >>"$lock"
    echo "started_vm=$VM" >>"$lock"
    "${VMPAL[@]}" start "$VM" --wait || not_ready "$VM did not start"
    wait_settled
    ;;
  paused) not_ready "$VM is paused (resume it, or stop it)" ;;
  *) busy "$VM is $state" ;;
esac
status=$("${VMPAL[@]}" status "$VM" --json) || not_ready "$VM status failed"
jq -e 'type == "object"' >/dev/null <<<"$status" || not_ready "$VM status is not JSON"

check() { # <jq path> <expected JSON value>
  jq -e "$1 == $2" >/dev/null <<<"$status"
}
require() { # <jq path> <expected JSON value>
  check "$1" "$2" || not_ready "$VM $1 is $(jq -c "$1" <<<"$status"), not $2"
}
# Busy first: an agent or a mask on the VM can make the checks below fail too.
check '.controller' '"free"' || busy "$VM has an agent on it (controller $(jq -c '.controller' <<<"$status"))"
check '.mask.state' '"off"' || busy "$VM has a mask up ($(jq -c '.mask.state' <<<"$status"))"
require '.state' '"running"'
require '.available' 'true'
require '.vm.tools.connected' 'true'
require '.executionAvailable' 'true'
require '.enabled' 'true'
require '.authorized' 'true'

# The Windows projects link files outside windows/, which the includes below must list too:
# FlyPad.App.csproj links ..\..\..\App\EditorWeb\**, ..\..\..\assets\logo.png and ..\..\..\assets\file-icons\. A new link needs its path added
# here. bin/ obj/ publish/ releases/ are left out by windows/.gitignore.
mirror="$HOME/Downloads/FlyPadBuild-src"
mkdir -p "$mirror"
rsync -a --delete --delete-excluded \
  --filter='dir-merge,- .gitignore' --exclude='.DS_Store' \
  --include='/windows/***' \
  --include='/App/' --include='/App/EditorWeb/***' \
  --include='/assets/' --include='/assets/logo.png' --include='/assets/file-icons/***' \
  --exclude='*' \
  "$repo/" "$mirror/"

# vm-build.ps1's two refusals (another build in the VM) map to 75. VMPal exposes no count of running exec jobs,
# so they are the only cover for another session's build.
log=$(mktemp -t flypad-vm-build)
rc=0
"${VMPAL[@]}" exec "$VM" --timeout 2h -- powershell.exe -NoProfile -ExecutionPolicy Bypass \
  -File 'Z:\Downloads\FlyPadBuild-src\windows\scripts\vm-build.ps1' "${args[@]}" 2>&1 |
  tee "$log" || rc=$?
if [ "$rc" != 0 ] && grep -Eq 'busy: (another FlyPad build|foreign build process)' "$log"; then rc=75; fi
rm -f "$log"
[ "$rc" = 0 ] || exit "$rc"

if [ "$launch" = 1 ]; then
  exe="C:\\Build\\FlyPad\\app\\$launch_arch\\FlyPad.exe"
  # Only FlyPad is stopped, never another project's app.
  # shellcheck disable=SC2016 # PowerShell's own variables, not the shell's.
  "${VMPAL[@]}" exec "$VM" -- powershell.exe -NoProfile -NonInteractive -Command \
    '$p = @(Get-Process FlyPad -ErrorAction SilentlyContinue); if ($p) { $p | Stop-Process -Force; $p | Wait-Process -Timeout 30 }'
  # Through the shell, so the app outlives this exec; explorer.exe exits 1 even when it starts the app.
  "${VMPAL[@]}" exec "$VM" -- explorer.exe "$exe" || true
  printf '==> launched %s (the window shows in a few seconds)\n' "$exe"
fi
