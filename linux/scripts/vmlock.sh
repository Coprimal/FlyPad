#!/usr/bin/env bash
# The Linux VM lock (~/.vmpal-locks/linux.lock), shared by every project on this Mac.
#
#   vmlock.sh acquire <purpose>   take the lock, or reuse it when it is this project's and session's
#   vmlock.sh switch <vm>         stop the other Linux VMs this session started, start <vm> if needed
#   vmlock.sh release             stop every VM this session started, delete the lock
#   vmlock.sh status              print the lock and the Linux VMs' states
#
# FLYPAD_SESSION names the session (required). Exit 75: the lock is held by someone else (wait and
# retry). Exit 76: a Linux VM runs outside any lock (ask the user). Exit 2: usage.
set -euo pipefail

PROJECT=FlyPad
LOCK_DIR="$HOME/.vmpal-locks"
LOCK="$LOCK_DIR/linux.lock"
SESSION="${FLYPAD_SESSION:-}"
VMPAL_MACHINE='/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine'

usage() {
  echo "usage: FLYPAD_SESSION=<session> vmlock.sh acquire <purpose> | switch <vm> | release | status" >&2
  exit 2
}

vmpal() {
  if type -P vmpal >/dev/null 2>&1; then
    command vmpal "$@"
  else
    "$VMPAL_MACHINE" --cli "$@"
  fi
}

# lock_get <key>: the first value of <key> in the lock, empty when absent.
lock_get() {
  sed -n "s/^$1=//p" "$LOCK" 2>/dev/null | head -n 1 || true
}

is_ours() {
  [[ -f $LOCK && "$(lock_get project)" == "$PROJECT" && "$(lock_get session)" == "$SESSION" ]]
}

held_exit() {
  echo "linux lock held: $(lock_get project) $(lock_get session) $(lock_get started)" >&2
  exit 75
}

started_vms() {
  sed -n 's/^started_vm=//p' "$LOCK" 2>/dev/null || true
}

is_started_by_us() {
  grep -Fxq -- "$1" <<<"$(started_vms)"
}

# lock_update <vm> [add|drop <started id>]: rewrite our own lock with vm=<vm>, optionally adding or
# dropping one started_vm= line. project, session, started and purpose stay as they are.
lock_update() {
  local vm="$1" op="${2:-}" id="${3:-}" tmp
  tmp="$(mktemp "$LOCK_DIR/.linux.lock.XXXXXX")"
  awk -v vm="$vm" -v op="$op" -v id="$id" '
    /^vm=/ { print "vm=" vm; seen = 1; next }
    op == "drop" && $0 == "started_vm=" id { next }
    { print }
    END {
      if (!seen) print "vm=" vm
      if (op == "add") print "started_vm=" id
    }' "$LOCK" >"$tmp"
  mv -f "$tmp" "$LOCK"
}

# Linux VMs as "<id> <state>" lines.
linux_vms() {
  vmpal list --json | jq -r '.vms[] | select(.guest == "linux") | "\(.id) \(.state)"'
}

is_off() {
  [[ $1 == stopped || $1 == suspended ]]
}

cmd_acquire() {
  local purpose="${1:-}"
  [[ -n $purpose ]] || usage
  if [[ -f $LOCK ]]; then
    is_ours && { echo "linux lock reused: $PROJECT $SESSION $(lock_get started)"; return 0; }
    held_exit
  fi
  mkdir -p "$LOCK_DIR"
  if ! (
    set -o noclobber
    printf 'project=%s\nsession=%s\nstarted=%s\npurpose=%s\nvm=\n' \
      "$PROJECT" "$SESSION" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$purpose" >"$LOCK"
  ) 2>/dev/null; then
    # Another session created it first.
    is_ours && return 0
    held_exit
  fi
  echo "linux lock acquired: $PROJECT $SESSION"
}

cmd_switch() {
  local target="${1:-}" id state target_state=""
  [[ -n $target ]] || usage
  if [[ -f $LOCK ]] && ! is_ours; then held_exit; fi
  local vms
  vms="$(linux_vms)"
  # A running Linux VM that this session did not start runs outside any lock: never touch it.
  while read -r id state; do
    [[ -n $id ]] || continue
    if ! is_off "$state" && ! is_started_by_us "$id"; then
      echo "linux VM running without a lock: $id" >&2
      exit 76
    fi
  done <<<"$vms"
  is_ours || { echo "no linux lock: run vmlock.sh acquire first" >&2; exit 1; }
  while read -r id state; do
    [[ -n $id ]] || continue
    [[ $id == "$target" ]] && { target_state="$state"; continue; }
    if is_started_by_us "$id"; then
      if ! is_off "$state"; then
        echo "stopping $id"
        vmpal stop "$id" >/dev/null
      fi
      lock_update "$(lock_get vm)" drop "$id"
    fi
  done <<<"$vms"
  if [[ -z $target_state ]]; then
    echo "not ready: $target is not a Linux VM known to VMPal" >&2
    exit 1
  fi
  if is_off "$target_state"; then
    # Record it before starting, so release stops it even when the start fails half-way.
    is_started_by_us "$target" || lock_update "$target" add "$target"
    echo "starting $target"
    vmpal start "$target" --wait >/dev/null
  fi
  lock_update "$target"
  echo "linux VM in use: $target"
}

cmd_release() {
  if [[ ! -f $LOCK ]]; then
    echo "linux lock free"
    return 0
  fi
  is_ours || held_exit
  local id rc=0 vms state
  vms="$(linux_vms)" || rc=1
  # Delete the lock even when a stop fails, then report the failure.
  trap 'rm -f "$LOCK"' EXIT
  for id in $(started_vms); do
    state="$(awk -v id="$id" '$1 == id { print $2 }' <<<"$vms")"
    if [[ -n $state ]] && is_off "$state"; then continue; fi
    echo "stopping $id"
    vmpal stop "$id" >/dev/null || { echo "could not stop $id" >&2; rc=1; }
  done
  echo "linux lock released"
  return "$rc"
}

cmd_status() {
  if [[ -f $LOCK ]]; then
    cat "$LOCK"
  else
    echo "linux lock free"
  fi
  linux_vms | sed 's/^/linux VM: /'
}

[[ -n $SESSION ]] || { echo "FLYPAD_SESSION is required" >&2; exit 2; }
case "${1:-}" in
  acquire) cmd_acquire "${2:-}" ;;
  switch) cmd_switch "${2:-}" ;;
  release) cmd_release ;;
  status) cmd_status ;;
  *) usage ;;
esac
