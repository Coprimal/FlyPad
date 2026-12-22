#!/usr/bin/env bash
# Builds the FlyPad Windows release packages (Velopack Setup + Portable, x64 and arm64, unsigned) in the Windows VM
# from a commit, through windows/scripts/vm-release.ps1. The VM is the only place a Windows build runs (WinUI's XAML
# compiler and makepri.exe are Windows-only); nothing is built on this Mac.
#
#   windows/scripts/vm-release.sh ready                                    # can a release build run now?
#   windows/scripts/vm-release.sh build vX.Y.Z --sha <sha> [--qa] [--out DIR]
#   windows/scripts/vm-release.sh check X.Y.Z --sha <sha> [--qa] [DIR]     # are the files complete, from <sha>, qa=0 (--qa: qa=1)?
#
# ready  never starts the VM. Needs the SSD /Volumes/Thi2TB, VMPal running, the VM present, the Windows lock absent
#        (or held by FLYPAD_LOCK_SESSION's own session), the guest disk under 270 GB and, when the VM runs, no agent,
#        mask, live FlyPad build or foreign build process on it. Prints "ready" (or "ready (stopped)") and exits 0.
#        A busy VM or a held lock exits 75; anything else not ready exits 1.
# build  git archive of <sha> (windows, App/EditorWeb, assets/logo.png, assets/file-icons) to ~/Downloads/FlyPadRelease-src/<tag>-<sha7>.tar,
#        this checkout's windows/scripts mirrored to ~/Downloads/FlyPadRelease-tools, then vm-release.ps1 in the VM:
#        publish + vpk pack per arch, built-from.txt written last, files copied to a .partial folder on the Mac, which
#        is checked and renamed to release/windows/X.Y.Z (--qa: release/windows/qa-X.Y.Z; --out DIR names another
#        folder, which must not exist; --qa needs a basename starting with qa-, a release build refuses one). The VM's release\src and out folders are deleted afterwards (NuGet cache and
#        tools stay); the guest's diskUsedGB is printed before and after. --qa builds with FlyPadUpdateOverride=true
#        (the QA update feed override): the only way to get it. Without --qa the build refuses to run when that MSBuild
#        property is set in the environment (here or in the VM).
# check  the 8 files, a feed naming each nupkg, built-from.txt with "sha=<sha>" and "qa=0" (--qa: "qa=1", DIR defaults
#        to release/windows/qa-X.Y.Z). A QA build never passes the plain check. DIR defaults to release/windows/X.Y.Z.
#        built-from.txt is two lines: sha=<40 hex> and qa=0|1 (written by the guest, last).
#
# Lock: as vm-build.sh. With FLYPAD_LOCK_SESSION set, the caller already holds it (project=FlyPad,
# session=<that value>): this script reuses it, never deletes it, never stops the VM, and only appends started_vm=
# when it starts the VM. Without it, build takes the lock (purpose=release), stops the VM if it started it, and
# removes the lock, also on failure. FLYPAD_WIN_VM names another VM, FLYPAD_WIN_LOCK another lock file.
#
# Exit status: 0 success; 75 the VM is not available now (lock held, VM busy), wait and re-run; 3 lock contract
# misuse; 64 bad usage; anything else a failure.
set -euo pipefail

# The default is the Windows VM's name from the global CLAUDE.md "The VMs" list; FLYPAD_WIN_VM overrides it.
VM="${FLYPAD_WIN_VM:-WinVM2}"
if command -v vmpal >/dev/null; then
  VMPAL=(vmpal)
else
  VMPAL=('/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine' --cli)
fi

case "$(printf '%s' "$VM" | tr '[:upper:]' '[:lower:]')" in
  winvm1) default_lock="$HOME/.vmpal-locks/windows.lock" ;;
  *) default_lock="$HOME/.vmpal-locks/windows-$VM.lock" ;;
esac
lock="${FLYPAD_WIN_LOCK:-$default_lock}"
session="${FLYPAD_LOCK_SESSION:-}"
lock_taken=0 # 1 once this process created the lock (standalone run)
started=0    # 1 once this process asked VMPal to start the VM

DISK_LIMIT_GB=270
SRC_DIR="$HOME/Downloads/FlyPadRelease-src"
TOOLS_DIR="$HOME/Downloads/FlyPadRelease-tools"
OUT_DIR="$HOME/Downloads/.FlyPadRelease-out"
PS1_WIN='Z:\Downloads\FlyPadRelease-tools\windows\scripts\vm-release.ps1'
PS=(powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass)

USAGE="usage: windows/scripts/vm-release.sh ready
       windows/scripts/vm-release.sh build vX.Y.Z --sha <sha> [--qa] [--out DIR]
       windows/scripts/vm-release.sh check X.Y.Z --sha <sha> [--qa] [DIR]"

usage() { echo "$USAGE" >&2; exit 64; }
die() { echo "error: $*" >&2; exit 1; }
not_ready() { echo "not ready: $*" >&2; exit 1; }
busy() { echo "busy: $*" >&2; exit 75; }
misuse() { echo "lock contract: $*" >&2; exit 3; }

lock_field() {
  awk -v k="$1" 'index($0, k "=") == 1 { print substr($0, length(k) + 2); exit }' "$lock" 2>/dev/null || true
}

held_by_other() {
  echo "busy: the Windows lock $lock is held by:" >&2
  sed 's/^/  /' "$lock" >&2 2>/dev/null || true
  exit 75
}

on_exit() {
  local rc=$?
  if [ "$lock_taken" = 1 ]; then
    if [ "$started" = 1 ]; then
      echo "==> stopping $VM (this run started it)" >&2
      "${VMPAL[@]}" stop "$VM" || echo "warning: could not stop $VM; stop it with: vmpal stop $VM" >&2
    fi
    if [ "$(lock_field session)" = "$session" ]; then rm -f "$lock"; fi
  fi
  exit "$rc"
}
trap on_exit EXIT

# --- Args --------------------------------------------------------------------------------------------------------
(( $# > 0 )) || usage
CMD="$1"
shift
TAG=""
VERSION=""
SHA=""
OUT=""
QA=0
CHECK_DIR=""
case "$CMD" in
  ready) (( $# == 0 )) || usage ;;
  build)
    (( $# > 0 )) || usage
    TAG="$1"
    shift
    while (( $# > 0 )); do
      case "$1" in
        --sha) [[ $# -gt 1 ]] || usage; SHA="$2"; shift ;;
        --out) [[ $# -gt 1 && -n "$2" ]] || usage; OUT="$2"; shift ;;
        --qa) QA=1 ;;
        *) usage ;;
      esac
      shift
    done
    [ -n "$SHA" ] || usage
    ;;
  check)
    (( $# > 0 )) || usage
    VERSION="$1"
    shift
    while (( $# > 0 )); do
      case "$1" in
        --sha) [[ $# -gt 1 ]] || usage; SHA="$2"; shift ;;
        --qa) QA=1 ;;
        -*) usage ;;
        *) [ -z "$CHECK_DIR" ] || usage; CHECK_DIR="$1" ;;
      esac
      shift
    done
    [ -n "$SHA" ] || usage
    ;;
  -h | --help) echo "$USAGE"; exit 0 ;;
  *) usage ;;
esac
# A relative --out or DIR is the caller's: resolved before the cd below.
[[ -z "$OUT" || "$OUT" == /* ]] || OUT="$PWD/$OUT"
[[ -z "$CHECK_DIR" || "$CHECK_DIR" == /* ]] || CHECK_DIR="$PWD/$CHECK_DIR"

REPO="$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
cd "$REPO"

for tool in git jq rsync; do
  command -v "$tool" >/dev/null 2>&1 || die "$tool not found"
done

# --- Helpers -----------------------------------------------------------------------------------------------------
# Sets VERSION from TAG (vX.Y.Z, each part 0-65535, no leading zeros) and checks SHA (40 lowercase hex).
check_release_args() {
  local part='(0|[1-9][0-9]{0,4})' p
  if [ -n "$TAG" ]; then
    [[ "$TAG" =~ ^v$part\.$part\.$part$ ]] || die "the tag must be vX.Y.Z (0-65535, no leading zeros), not '$TAG'"
    VERSION="${TAG#v}"
  else
    [[ "$VERSION" =~ ^$part\.$part\.$part$ ]] || die "the version must be X.Y.Z (0-65535, no leading zeros), not '$VERSION'"
    TAG="v$VERSION"
  fi
  for p in "${BASH_REMATCH[1]}" "${BASH_REMATCH[2]}" "${BASH_REMATCH[3]}"; do
    (( p <= 65535 )) || die "version part $p of $TAG is above 65535"
  done
  [[ "$SHA" =~ ^[0-9a-f]{40}$ ]] || die "--sha must be 40 lowercase hex characters, not '$SHA'"
}

# A QA build goes only to a qa-* folder and a release build never does, so a QA build cannot sit where a release
# folder is expected.
check_out_name() {
  [ -z "$OUT" ] && return 0
  local base="${OUT%/}"
  base="${base##*/}"
  if [ "$QA" = 1 ] && [[ "$base" != qa-* ]]; then die "--qa needs an --out whose name starts with qa- (not '$base')"; fi
  if [ "$QA" = 0 ] && [[ "$base" == qa-* ]]; then die "a release build cannot use an --out named qa-* ('$base')"; fi
  return 0
}

# The MSBuild property FlyPadUpdateOverride reads the environment too: a release build never carries it (the QA
# update feed override), only --qa does.
check_no_override() {
  local name
  [ "$QA" = 0 ] || return 0
  name="$(env | awk -F= 'tolower($1) == "flypadupdateoverride" { print $1; exit }')"
  [ -z "$name" ] || die "the environment variable $name is set: a release build must not carry the update override (unset it, or pass --qa for a QA build)"
}

# The VM's diskUsedGB from vmpal info, one decimal ("?" when unknown).
vm_disk() {
  "${VMPAL[@]}" info "$VM" --json 2>/dev/null | jq -r 'if (.diskUsedGB | type) == "number"
    then (.diskUsedGB * 10 | round / 10 | tostring) else "?" end' 2>/dev/null || echo "?"
}

# One PowerShell line from a heredoc: newlines become spaces (statements end with ';' there).
ps_line() { tr '\n' ' ' <<<"$1"; }

# The guest-side busy probe: a live FlyPad build lock (vm-build.ps1's format, "<PID> <start time>") or a foreign
# build process (vm-build.ps1's list; command lines under C:\Build\FlyPad are ours).
read -r -d '' BUSY_PS <<'PS' || true
$ErrorActionPreference = 'Stop';
$root = 'C:\Build\FlyPad';
$lock = 'C:\Build\FlyPad\.lock';
$busy = @();
if (Test-Path -LiteralPath $lock) {
  $other = ('' + (Get-Content -LiteralPath $lock -Raw)).Trim() -split ' ', 2;
  $otherPid = 0;
  if ($other.Count -eq 2 -and [int]::TryParse($other[0], [ref]$otherPid)) {
    $proc = Get-Process -Id $otherPid -ErrorAction SilentlyContinue;
    if ($proc -and $proc.StartTime.ToString('o') -eq $other[1]) { $busy += ('live FlyPad build (PID ' + $otherPid + ')') }
  }
};
$foreign = @(Get-CimInstance Win32_Process | Where-Object {
  $_.Name -match '^(MSBuild|dotnet|VBCSCompiler|cargo|rustc|link)\.exe$' -and
  -not ($_.CommandLine -and $_.CommandLine.IndexOf($root, [StringComparison]::OrdinalIgnoreCase) -ge 0) });
if ($foreign.Count -gt 0) {
  $busy += ('foreign build process(es): ' + (($foreign | ForEach-Object { $_.Name + ' ' + $_.ProcessId }) -join ', '))
};
if ($busy.Count -gt 0) { 'busy: ' + ($busy -join '; ') } else { 'ok' }
PS

# busy (75) unless the guest probe prints exactly "ok".
check_guest_free() {
  local out
  out="$("${VMPAL[@]}" exec "$VM" --timeout 2m -- "${PS[@]}" -Command "$(ps_line "$BUSY_PS")" 2>&1)" ||
    not_ready "the guest check failed in $VM: $(tr -d '\r' <<<"$out" | tail -n 1)"
  out="$(tr -d '\r' <<<"$out" | sed '/^[[:space:]]*$/d' | tail -n 1)"
  [ "$out" = "ok" ] || busy "$VM ${out:-gave no answer to the guest check}"
}

# The Windows lock: absent, or held under FLYPAD_LOCK_SESSION's own session; anything else is busy (75).
check_lock_free() {
  if [ -n "$session" ]; then
    [ -f "$lock" ] || misuse "FLYPAD_LOCK_SESSION=$session is set but $lock does not exist"
    [ "$(lock_field project)" = FlyPad ] || held_by_other
    [ "$(lock_field session)" = "$session" ] ||
      misuse "$lock is held by FlyPad session '$(lock_field session)', not '$session'"
  elif [ -e "$lock" ]; then
    held_by_other
  fi
}

# Takes the lock (standalone) or checks it is ours (orchestrated).
take_lock() {
  if [ -n "$session" ]; then
    check_lock_free
    return
  fi
  if [ -e "$lock" ]; then held_by_other; fi
  session="vm-release-$$-$(date +%s)"
  mkdir -p "${lock%/*}"
  if ! (set -o noclobber
    printf 'project=FlyPad\nsession=%s\nstarted=%s\npurpose=release\nvm=%s\n' \
      "$session" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" "$VM" >"$lock") 2>/dev/null; then
    held_by_other
  fi
  lock_taken=1
}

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

# Checks the SSD, VMPal and the VM; sets INFO and STATE. With $1 = start, starts a stopped or suspended VM.
check_vm() {
  [ -d /Volumes/Thi2TB ] || not_ready "/Volumes/Thi2TB is not mounted (the VM lives on it)"
  INFO="$("${VMPAL[@]}" info "$VM" --json 2>/dev/null)" || not_ready "$VM not found or VMPal not running"
  STATE="$(jq -r '.state // ""' <<<"$INFO" 2>/dev/null)" || not_ready "$VM info is not JSON"
  [ "$(jq -c '.activity' <<<"$INFO")" = null ] || busy "$VM is busy: $(jq -c '.activity' <<<"$INFO")"
  jq -e --argjson max "$DISK_LIMIT_GB" '(.diskUsedGB | type) == "number" and .diskUsedGB < $max' >/dev/null 2>&1 \
    <<<"$INFO" || not_ready "$VM disk is $(jq -c '.diskUsedGB' <<<"$INFO" 2>/dev/null) GB used, not under $DISK_LIMIT_GB GB"
  case "$STATE" in
    running) ;;
    stopped | suspended)
      [ "${1:-}" = start ] || return 0
      echo "==> starting $VM ($STATE)"
      # Recorded before the start, so a half-started VM is still stopped by its owner.
      started=1
      [ -z "$(tail -c 1 "$lock")" ] || echo >>"$lock"
      echo "started_vm=$VM" >>"$lock"
      "${VMPAL[@]}" start "$VM" --wait || not_ready "$VM did not start"
      wait_settled
      ;;
    paused) not_ready "$VM is paused (resume it, or stop it)" ;;
    *) busy "$VM is $STATE" ;;
  esac
  check_status
}

# The running VM's status: busy first (an agent or a mask can make the other checks fail), then readiness.
check_status() {
  local status path expected
  status="$("${VMPAL[@]}" status "$VM" --json 2>/dev/null)" || not_ready "$VM status failed"
  jq -e 'type == "object"' >/dev/null 2>&1 <<<"$status" || not_ready "$VM status is not JSON"
  jq -e '.controller == "free"' >/dev/null 2>&1 <<<"$status" ||
    busy "$VM has an agent on it (controller $(jq -c '.controller' <<<"$status"))"
  jq -e '.mask.state == "off"' >/dev/null 2>&1 <<<"$status" || busy "$VM has a mask up ($(jq -c '.mask.state' <<<"$status"))"
  while read -r path expected; do
    jq -e "$path == $expected" >/dev/null 2>&1 <<<"$status" ||
      not_ready "$VM $path is $(jq -c "$path" <<<"$status" 2>/dev/null), not $expected"
  done <<'EOF'
.state "running"
.available true
.vm.tools.connected true
.executionAvailable true
.enabled true
.authorized true
EOF
}

# Best effort: the guest could still swap a link in between the check and the write. The folders hold only a tar of a
# committed sha and copies of these scripts, and the guest is this Mac's own test VM.
refuse_symlinks() {
  local p
  for p in "$@"; do
    if [ -L "$p" ]; then die "$p is a symlink (these folders are shared with the guest): remove it and re-run"; fi
  done
}

# Mirrors this checkout's windows/scripts/ to the tools folder the VM runs vm-release.ps1 from. The guest script comes
# from the working checkout, so for a tag older than HEAD the newer script builds the older sources.
sync_tools() {
  # The folders are shared with the guest: never write through a symlink it could have planted.
  refuse_symlinks "$TOOLS_DIR" "$TOOLS_DIR/windows" "$TOOLS_DIR/windows/scripts"
  mkdir -p "$TOOLS_DIR/windows/scripts"
  refuse_symlinks "$TOOLS_DIR" "$TOOLS_DIR/windows" "$TOOLS_DIR/windows/scripts"
  rsync -a --checksum --delete --exclude='.DS_Store' "$REPO/windows/scripts/" "$TOOLS_DIR/windows/scripts/"
}

# --- ready -------------------------------------------------------------------------------------------------------
cmd_ready() {
  check_lock_free
  check_vm
  if [ "$STATE" = running ]; then
    check_guest_free
    echo "ready"
  else
    echo "ready (stopped)"
  fi
}

# --- check -------------------------------------------------------------------------------------------------------
# Checks the 8 release files in $1, that each feed names its nupkg and that built-from.txt says sha=$SHA and qa=$QA.
# Prints problems to stderr and returns 1, else prints "OK".
check_dir() {
  local dir="$1" arch f feed nupkg built_sha built_qa errors=0
  [ -d "$dir" ] || { echo "error: no folder $dir" >&2; return 1; }
  for arch in x64 arm64; do
    nupkg="FlyPad-$VERSION-win-$arch-full.nupkg"
    feed="releases.win-$arch.json"
    for f in "FlyPad-win-$arch-Setup.exe" "FlyPad-win-$arch-Portable.zip" "$nupkg" "$feed"; do
      if [ ! -s "$dir/$f" ]; then echo "error: missing or empty: $f" >&2; errors=1; fi
    done
    if [ -s "$dir/$feed" ] && ! jq -e --arg n "$nupkg" '[.Assets[]?.FileName] | index($n) != null' "$dir/$feed" >/dev/null 2>&1; then
      echo "error: $feed does not name $nupkg" >&2
      errors=1
    fi
  done
  built_sha="$(tr -d '\r[:blank:]' <"$dir/built-from.txt" 2>/dev/null | sed -n 's/^sha=//p' | head -n 1 || true)"
  built_qa="$(tr -d '\r[:blank:]' <"$dir/built-from.txt" 2>/dev/null | sed -n 's/^qa=//p' | head -n 1 || true)"
  if [ "$built_sha" != "$SHA" ]; then echo "error: built-from.txt sha is '${built_sha:-missing}', not $SHA" >&2; errors=1; fi
  if [ "$built_qa" != "$QA" ]; then echo "error: built-from.txt qa is '${built_qa:-missing}', expected $QA" >&2; errors=1; fi
  [ "$errors" = 0 ] || return 1
  echo "OK: $dir ($VERSION, $SHA, qa=$QA)"
}

cmd_check() {
  check_release_args
  check_dir "${CHECK_DIR:-$REPO/release/windows/$([ "$QA" = 1 ] && echo "qa-")$VERSION}"
}

# --- build -------------------------------------------------------------------------------------------------------
cmd_build() {
  local out tar stage partial rc=0 before
  check_release_args
  check_no_override
  check_out_name
  git cat-file -e "$SHA^{commit}" 2>/dev/null || die "$SHA is not a commit here"
  out="${OUT:-$REPO/release/windows/$([ "$QA" = 1 ] && echo "qa-" || true)$VERSION}" # "|| true": the assignment's status is the substitution's, which set -e would take for a failure
  while [[ "$out" == */ && "$out" != / ]]; do out="${out%/}"; done
  [ ! -e "$out" ] || die "$out already exists (move it aside, e.g. mv '$out' '$out.stale-\$(date +%Y%m%d-%H%M%S)', then build again)"
  [ ! -e "$out.partial" ] || die "$out.partial already exists (left by a failed check: inspect it, then move it aside or remove it)"

  take_lock
  check_vm start

  tar="$SRC_DIR/$TAG-${SHA:0:7}.tar"
  refuse_symlinks "$SRC_DIR" "$tar"
  mkdir -p "$SRC_DIR"
  refuse_symlinks "$SRC_DIR"
  # Built in a host-only folder, then moved in: mv replaces a link at $tar instead of writing through it.
  stage="$(mktemp -d)"
  echo "==> sources: git archive $SHA -> $tar"
  git archive --format=tar -o "$stage/src.tar" "$SHA" windows App/EditorWeb assets/logo.png assets/file-icons
  mv -f "$stage/src.tar" "$tar"
  rmdir "$stage"
  echo "==> tools: windows/scripts -> $TOOLS_DIR"
  sync_tools
  rm -rf "${OUT_DIR:?}/$TAG" "${OUT_DIR:?}/$TAG.partial"

  before="$(vm_disk)"
  echo "==> build $TAG$([ "$QA" = 1 ] && echo " (QA)") in $VM (diskUsedGB $before)"
  "${VMPAL[@]}" exec "$VM" --timeout 3h -- "${PS[@]}" -File "$PS1_WIN" -Tag "$TAG" -Sha "$SHA" -Version "$VERSION" \
    $([ "$QA" = 1 ] && echo -Qa) || rc=$?
  echo "==> diskUsedGB before $before, after $(vm_disk)"
  [ "$rc" = 0 ] || { echo "error: the build of $TAG failed in $VM (exit $rc)" >&2; exit "$rc"; }

  # The VM's output is data: checked, never run. Moved out of the VM's shared folder first, so the checked bytes are
  # the kept ones.
  [ -d "$OUT_DIR/$TAG" ] && [ ! -L "$OUT_DIR/$TAG" ] || die "no $OUT_DIR/$TAG from the VM"
  mkdir -p "$(dirname "$out")"
  mv "$OUT_DIR/$TAG" "$out.partial"
  partial="$out.partial"
  find "$partial" -name .DS_Store -type f -delete
  [ -z "$(find "$partial" ! -type f ! -type d | head -n 1)" ] || die "$partial holds something that is not a file or a folder (kept for inspection)"
  check_dir "$partial" || die "the check of $partial failed (kept for inspection: remove it before building again)"
  mv "$partial" "$out"
  rm -f "$tar"
  echo "==> $TAG built: $out"
}

case "$CMD" in
  ready) cmd_ready ;;
  build) cmd_build ;;
  check) cmd_check ;;
esac
