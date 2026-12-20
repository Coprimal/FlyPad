#!/usr/bin/env bash
#
# linux-leg.sh - The Linux leg of scripts/ship.sh: build the release's packages in the Linux build VMs while macOS
#                builds, attach them once the release is published. It owns the Linux lock of that release.
#
# Usage:
#   scripts/linux-leg.sh preflight [<tag>]
#   scripts/linux-leg.sh start <tag> <sha>
#   scripts/linux-leg.sh finish <tag> <sha> [--no-attach]
#   scripts/linux-leg.sh abort <tag>
#
# <sha> is the release commit: a full sha, or anything git resolves to a commit (the tag, for a re-run).
#
# preflight  read-only: the SSD, the registry's three VMs known to VMPal, the Keychain key (that it exists, never its
#            value), the lock not held by another session (<tag>: its own lock is fine), no Linux VM running without
#            the lock, then, fail-fast in this order: sign-feed.sh --preflight (the feed key in the Keychain, clean
#            checkout, FeedSigner builds), sign-apt.sh --preflight (the apt key), the Cloudflare CLI logged in, and
#            apt-publish.sh --check-live (exit 0 live, or 3 first-publish state: both OK; anything else refuses).
#            Takes and starts nothing.
# start      takes the Linux lock as session ship-<tag>, runs the preflight, starts the arm64 build VM, then runs
#            buildvm.sh all package --ref <sha> detached in its own process group (stdin /dev/null, output to
#            $OUT/logs/<tag>.build.log). Right after a good build it records the packages in <tag>.packages (below);
#            when it ends, its exit code goes to <tag>.leg.status. On any failure nothing is left running and the lock
#            is released.
# finish     waits for <tag>.leg.status (a poll every FLYPAD_LINUX_LEG_POLL s, at most FLYPAD_LINUX_LEG_TIMEOUT s,
#            then the build is ended), checks the packages against their record (release.sh --check), then
#            linux/scripts/release.sh --attach <tag> --yes (not with --no-attach), then
#            releases the lock, also on a failure. Refuses (and ends the build) when <sha> is no commit or not the one start
#            built, or when the tag on origin is another commit. The packages stay in $OUT/release/<tag>, so it can run again after --no-attach or a
#            failed attach. A signal while the build still runs leaves the build and the lock: run finish or abort.
#            The last stdout line is
#              Linux: attached (AppImage + .deb, x64 + arm64), apt published | Linux: built, not attached (<folder>)
# abort      ends the build (its process group) and releases the lock, which stops the build VMs. Safe to run again,
#            and when nothing was started; never touches another session's lock.
#
# Exit codes: 1 not ready, or no usable packages (finish: re-run start and finish); 2 finish only: the packages are
# built but not attached (re-run linux/scripts/release.sh --attach <tag> --yes); 64 usage; 75 another session holds the
# Linux lock; 76 a Linux VM runs without the lock. abort: 1 when a VM could not be stopped (the lock is still released).
#
# _build <tag> <sha> is internal: the detached process start runs (the build, then its exit code).
#
# release/linux/<tag>.leg (gitignored) holds key=value lines (data, never sourced): pid=, pgid=, sha=, log=.
# release/linux/<tag>.packages (gitignored, owner-only) holds commit=<sha>, then "<sha256> <size> <name>" for each of the
# five files. The packages are on the SSD, where files have no owner: release.sh attaches and signs only what is in it.
#
# Environment (the paths are for the test):
#   FLYPAD_LINUX_LEG_TIMEOUT  finish's wait for the build, seconds (default 7200: buildvm.sh's four VM steps, each
#                               at most 1800 s)
#   FLYPAD_LINUX_LEG_POLL     finish's poll interval, seconds (default 5)
#   FLYPAD_LINUX_LEG_ROOT     the repository, with release/linux/ (default: this checkout)
#   FLYPAD_LINUX_LEG_TOOLS    the folder of buildvm.sh, vmlock.sh, release.sh, sign-feed.sh, sign-apt.sh and
#                               apt-publish.sh (default linux/scripts)
#   FLYPAD_LINUX_LEG_OUT      buildvm.sh's $OUT (default /Volumes/Thi2TB/vmpal-build/FlyPad)
#   FLYPAD_LINUX_VMS_CONF     the VM registry, as for buildvm.sh
#
set -euo pipefail

SELF="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/$(basename "${BASH_SOURCE[0]}")"
ROOT="${FLYPAD_LINUX_LEG_ROOT:-$(git -C "$(dirname "$SELF")" rev-parse --show-toplevel)}"
TOOLS="${FLYPAD_LINUX_LEG_TOOLS:-$(dirname "$(dirname "$SELF")")/linux/scripts}"
cd "$ROOT"

OUT="${FLYPAD_LINUX_LEG_OUT:-/Volumes/Thi2TB/vmpal-build/FlyPad}" # keep equal to buildvm.sh
REGISTRY="${FLYPAD_LINUX_VMS_CONF:-/Volumes/Thi2TB/vmpal-build/linux-vms.conf}"
TIMEOUT="${FLYPAD_LINUX_LEG_TIMEOUT:-7200}"
POLL="${FLYPAD_LINUX_LEG_POLL:-5}"
VMPAL_MACHINE='/Applications/VMPal.app/Contents/Helpers/VMPalMachine.app/Contents/MacOS/VMPalMachine'

usage() {
  echo "usage: scripts/linux-leg.sh preflight [<tag>]
       scripts/linux-leg.sh start <tag> <sha>
       scripts/linux-leg.sh finish <tag> <sha> [--no-attach]
       scripts/linux-leg.sh abort <tag>" >&2
  exit 64
}
die() { echo "error: $*" >&2; exit 1; }

# --- Args --------------------------------------------------------------------------------------------------------
CMD="${1:-}"
TAG="${2:-}"
REF="${3:-}"
ATTACH=true
case "$CMD:$#" in
  preflight:1|preflight:2|abort:2|start:3|finish:3|_build:3) ;;
  finish:4) [ "$4" = --no-attach ] || usage; ATTACH=false ;;
  *) usage ;;
esac
[ "$CMD:$#" = preflight:1 ] || [[ "$TAG" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]] || usage
[[ "$REF" != -* ]] || usage
[[ "$TIMEOUT" =~ ^[0-9]+$ ]] || die "FLYPAD_LINUX_LEG_TIMEOUT must be whole seconds, not '$TIMEOUT'"
[[ "$POLL" =~ ^[0-9]+(\.[0-9]+)?$ ]] || die "FLYPAD_LINUX_LEG_POLL must be seconds, not '$POLL'"

# The lock's session, for vmlock.sh and buildvm.sh (which builds a --ref only for ship-*).
export FLYPAD_SESSION="ship-${TAG:-preflight}"
DIR="release/linux"
LEG="$DIR/$TAG.leg"
STATUS="$LEG.status"
RECORD="$DIR/$TAG.packages"
LOG="$OUT/logs/$TAG.build.log"
PACKAGES="$OUT/release/$TAG"
PID="" PGID="" SHA=""

# --- Helpers -----------------------------------------------------------------------------------------------------
vmpal_cli() {
  if type -P vmpal >/dev/null 2>&1; then
    command vmpal "$@"
  else
    "$VMPAL_MACHINE" --cli "$@"
  fi
}

# One line: the value of key $1 in .leg (empty when absent).
leg_get() {
  awk -v k="$1" 'index($0, k "=") == 1 { print substr($0, length(k) + 2); exit }' "$LEG"
}

# Reads PID, PGID and SHA from .leg.
read_leg() {
  PID="$(leg_get pid)"
  PGID="$(leg_get pgid)"
  SHA="$(leg_get sha)"
  [[ "$PID" =~ ^[1-9][0-9]*$ && "$PID" != 1 && "$PGID" == "$PID" && "$SHA" =~ ^[0-9a-f]{40}$ ]] ||
    die "$LEG is not valid"
}

# Prints the commit of $1.
resolve() {
  git rev-parse --verify --quiet "$1^{commit}" || die "'$1' is not a commit in $ROOT"
}

# Whether the build still runs: no status yet, and its process group holds this leg's _build or its buildvm.sh (so a
# group id that another program got since does not count).
build_running() {
  [ -n "$PGID" ] && [ ! -f "$STATUS" ] || return 1
  ps -axww -o pgid= -o command= | awk -v g="$PGID" -v a="linux-leg.sh _build $TAG " -v b=" package --ref $SHA" \
    '$1 == g && (index($0, a) || index($0, b)) { found = 1 } END { exit !found }'
}

# Ends the build's process group when it still runs. -9 as the last resort: a surviving buildvm.sh would take the lock
# again for its next arch, and releasing the lock stops the VM its command runs in.
end_build() {
  build_running || return 0
  echo "==> Linux: ending the build of $TAG (log: $LOG)" >&2
  kill -TERM -- "-$PGID" 2>/dev/null || true
  for _ in 1 2 3 4 5 6 7 8 9 10; do
    kill -0 -- "-$PGID" 2>/dev/null || return 0
    sleep 1
  done
  kill -KILL -- "-$PGID" 2>/dev/null || true
}

# Releases this release's lock and stops the VMs it started. Nothing to do when the lock is free or another session's
# (75). Returns 1, with a warning, when a VM could not be stopped.
release_lock() {
  local out rc=0
  out="$("$TOOLS/vmlock.sh" release 2>&1)" || rc=$?
  case "$rc" in
    0|75) return 0 ;;
    *) echo "warning: vmlock.sh release failed (exit $rc): $out" >&2; return 1 ;;
  esac
}

held_exit() {
  local status="$1"
  echo "error: Linux lock held by $(sed -n 's/^project=//p' <<<"$status" | head -n 1) since" \
    "$(sed -n 's/^started=//p' <<<"$status" | head -n 1): wait and re-run /cf-ship, or pass --no-linux" >&2
  exit 75
}

# --- preflight ---------------------------------------------------------------------------------------------------
preflight() {
  local tool role vm status session foreign live_rc
  for tool in git perl; do
    command -v "$tool" >/dev/null 2>&1 || die "$tool not found"
  done
  [ -d "$(dirname "$OUT")" ] || die "the SSD is not mounted (no $(dirname "$OUT"))"
  [ -f "$REGISTRY" ] || die "no VM registry $REGISTRY"

  status="$("$TOOLS/vmlock.sh" status)" || die "vmlock.sh status failed"
  session="$(sed -n 's/^project=FlyPad$/&/p; s/^session=//p' <<<"$status" | tr '\n' ' ')"
  if grep -q '^project=' <<<"$status" && [ "$session" != "project=FlyPad $FLYPAD_SESSION " ]; then
    held_exit "$status"
  fi
  # vmlock.sh switch's check, before anything starts.
  foreign="$(awk '
    sub(/^started_vm=/, "") { ours[$0] = 1 }
    sub(/^linux VM: /, "") && $2 != "stopped" && $2 != "suspended" && !($1 in ours) { print $1 }' <<<"$status")"
  if [ -n "$foreign" ]; then
    # VMPal's status shows who controls the input, not a running `vmpal exec`: it cannot tell an idle VM from one in
    # the middle of a build, so the VM is never stopped here. Name it and say how it looks, for the person who decides.
    local id name state detail=""
    while read -r id; do
      [ -n "$id" ] || continue
      name="$(vmpal_cli list --json 2>/dev/null | jq -r --arg id "$id" '.vms[] | select(.id == $id) | .name // empty' 2>/dev/null || true)"
      state="$(vmpal_cli status "$id" --json 2>/dev/null | jq -r '"controller \(.controller), mask \(.mask.state)"' 2>/dev/null || true)"
      detail+="${detail:+; }${name:-$id} ($id; ${state:-status unreadable})"
    done <<<"$foreign"
    echo "error: a Linux VM runs without the Linux lock: $detail." \
      "Nobody holds its input, but VMPal cannot show a running command, so check that nothing uses it, stop it" \
      "(vmpal stop <name>), then re-run /cf-ship, or pass --no-linux" >&2
    exit 76
  fi

  for role in build-arm64 build-amd64 test; do
    vm="$(sed -n "s/^$role=//p" "$REGISTRY" | head -n 1)"
    [ -n "$vm" ] || die "no $role in $REGISTRY"
    vmpal_cli info "$vm" --json >/dev/null 2>&1 || die "VMPal does not know the $role VM $vm"
  done
  # Fail-fast, the secrets in this order: the feed key first (sign-feed.sh checks the Keychain item
  # flypad-linux-update-key, never its value, and that the checkout is clean and FeedSigner builds), then apt.
  "$TOOLS/sign-feed.sh" --preflight >&2 || die "sign-feed.sh --preflight failed (see above)"
  # release.sh --attach publishes the .deb to the apt repo (apt-publish.sh) with the official Cloudflare CLI.
  "$TOOLS/sign-apt.sh" --preflight >&2 || die "sign-apt.sh --preflight failed (see above)"
  command -v cloudflare >/dev/null 2>&1 ||
    die "cloudflare not found: install the official Cloudflare CLI as 'cloudflare', or put it on the PATH"
  cloudflare auth whoami >/dev/null || die "the Cloudflare CLI is not logged in: run ! cloudflare auth login"
  # The .deb ships the apt source, so the live repo state decides (apt-publish.sh --check-live, as release.sh reads it):
  # 0 live and verified; 3 the first-publish state (release.sh publishes apt before the upload, and only when its own
  # three conditions hold); anything else (1, 2, ...) refuses.
  live_rc=0
  "$TOOLS/apt-publish.sh" --check-live >&2 || live_rc=$?
  case "$live_rc" in
    0) ;;
    3) echo "note: the apt repo has no index yet (--check-live exit 3): the first release publishes apt first" >&2 ;;
    *) die "the live apt repo does not answer or verify (--check-live exit $live_rc): see docs/RELEASING.md" ;;
  esac
}

# --- _build (internal: the detached build start runs) ------------------------------------------------------------
# Writes RECORD: the commit, then the sha256, size and name of each file (the names of release.sh).
record_packages() (
  umask 077
  version="${TAG#v}"
  rm -f "$RECORD.tmp"
  echo "commit=$REF" >"$RECORD.tmp" || exit 1
  for name in "FlyPad-$version-"{x86_64,aarch64}.AppImage "flypad_${version}_"{amd64,arm64}.deb SHA256SUMS-linux.txt; do
    sum="$(shasum -a 256 <"$PACKAGES/$name")" && size="$(stat -f %z "$PACKAGES/$name")" || exit 1
    echo "${sum%% *} $size $name" >>"$RECORD.tmp" || exit 1
  done
  mv -f "$RECORD.tmp" "$RECORD"
)

cmd_build() {
  local rc=0
  "$TOOLS/buildvm.sh" all package --ref "$REF" || rc=$?
  if [ "$rc" = 0 ]; then
    record_packages || { rc=1; echo "error: could not record the packages in $RECORD" >&2; }
  fi
  printf '%s\n' "$rc" >"$STATUS.tmp"
  mv -f "$STATUS.tmp" "$STATUS"
}

# --- start -------------------------------------------------------------------------------------------------------
# EXIT trap of start, from the lock to the .leg: leaves nothing behind (an earlier build's .leg stays until this build
# replaces it).
undo_start() {
  local rc=$?
  end_build
  [ -z "$PID" ] || rm -f "$LEG" "$LEG.tmp"
  release_lock || true
  exit "$rc"
}

cmd_start() {
  local version rc=0 status
  if [ -f "$LEG" ]; then
    read_leg
    ! build_running || die "the Linux build of $TAG already runs (pid $PID): scripts/linux-leg.sh finish or abort it first"
    PID="" PGID=""
  fi
  SHA="$(resolve "$REF")"
  version="$(git show "$SHA:project.yml" | sed -n 's/^ *MARKETING_VERSION: *//p' | tr -d '"')"
  [ "v$version" = "$TAG" ] || die "project.yml at $SHA has the version '$version', not ${TAG#v}"

  # Before the acquire, so a signal just after it cannot leave the lock (release_lock tolerates a lock never taken).
  trap undo_start EXIT
  trap 'exit 130' INT
  trap 'exit 143' HUP TERM
  status="$("$TOOLS/vmlock.sh" acquire release 2>&1)" || rc=$?
  if [ "$rc" = 75 ]; then held_exit "$("$TOOLS/vmlock.sh" status || true)"; fi
  [ "$rc" = 0 ] || die "vmlock.sh acquire failed (exit $rc): $status"
  preflight
  # Here, not only in the background: a VM that does not start, or a 76, stops the release before its tag.
  "$TOOLS/vmlock.sh" switch "$(sed -n 's/^build-arm64=//p' "$REGISTRY" | head -n 1)" >&2 || {
    rc=$?
    echo "error: the Linux build VM (arm64) did not start (vmlock.sh switch: exit $rc)" >&2
    exit "$rc"
  }

  mkdir -p "$DIR" "$OUT/logs"
  # A re-run: the status of an earlier build must not count for this one.
  rm -f "$LEG" "$STATUS" "$STATUS.tmp" "$RECORD"
  # Own process group (setpgrp, then exec keeps the pid), so that the whole build can be ended.
  perl -e 'setpgrp(0, 0); exec { $ARGV[0] } @ARGV or die "exec: $!\n"' "$SELF" _build "$TAG" "$SHA" \
    </dev/null >"$LOG" 2>&1 &
  PID=$!
  PGID=$PID
  printf 'pid=%s\npgid=%s\nsha=%s\nlog=%s\n' "$PID" "$PGID" "$SHA" "$LOG" >"$LEG.tmp"
  mv -f "$LEG.tmp" "$LEG"
  # Until it leads its own group, an abort would not find it.
  for _ in 1 2 3 4 5 6 7 8 9 10; do
    if build_running || [ -f "$STATUS" ]; then break; fi
    sleep 0.2
  done
  trap - EXIT HUP INT TERM
  echo "==> Linux: building $TAG (${SHA:0:7}) in the Linux build VMs in the background (pid $PID, log $LOG)"
}

# --- finish ------------------------------------------------------------------------------------------------------
RELEASED=false
# EXIT trap of finish: the lock goes, unless a signal ended finish while the build still runs.
end_finish() {
  local rc=$?
  if build_running; then
    echo "warning: the Linux build of $TAG still runs and keeps the Linux lock:" \
      "scripts/linux-leg.sh finish $TAG $SHA, or scripts/linux-leg.sh abort $TAG" >&2
  elif [ "$RELEASED" = false ]; then
    release_lock || true
  fi
  exit "$rc"
}

# no_packages <reason> [<commit to build in the hint>]
no_packages() {
  local ref="${2:-$WANT}"
  echo "error: no Linux packages of $TAG: $1" >&2
  echo "       re-run: scripts/linux-leg.sh start $TAG $ref && scripts/linux-leg.sh finish $TAG $ref" >&2
  exit 1
}

cmd_finish() {
  local start=$SECONDS rc tagged
  WANT="$REF" # until it is resolved, for the hint
  trap end_finish EXIT
  trap 'exit 130' INT
  trap 'exit 143' HUP TERM
  [ -f "$LEG" ] || no_packages "no $LEG"
  read_leg
  # After read_leg, so that a build still running is ended before its lock goes.
  if ! WANT="$(resolve "$REF")"; then
    WANT="$SHA"
    end_build
    no_packages "'$REF' is not a commit here; start built $SHA"
  fi
  if [ "$SHA" != "$WANT" ]; then
    end_build
    no_packages "start built $SHA, not $WANT"
  fi

  while [ ! -f "$STATUS" ]; do
    if ! build_running; then
      [ -f "$STATUS" ] || no_packages "the build process vanished (log: $LOG)"
      break
    fi
    if (( SECONDS - start >= TIMEOUT )); then
      end_build
      no_packages "the build took more than $TIMEOUT s (log: $LOG)"
    fi
    sleep "$POLL"
  done
  echo "==> Linux: waited $((SECONDS - start)) s for the build"
  rc="$(head -n 1 "$STATUS")"
  [ "$rc" = 0 ] || no_packages "the build failed (exit $rc, log: $LOG)"
  grep -qxF "commit=$SHA" "$RECORD" 2>/dev/null || no_packages "$RECORD is not the record of $SHA"
  # Here too, not only in the attach: packages that changed have to be built again.
  "$TOOLS/release.sh" --check "$TAG" || no_packages "the files in $PACKAGES are not the ones that were built (see above)"

  if [ "$ATTACH" = true ]; then
    # Before release.sh, which also checks it: for the hint with the tag.
    git fetch -q --no-tags origin "refs/tags/$TAG" || attach_failed "cannot fetch the tag $TAG from origin"
    tagged="$(git rev-parse --verify 'FETCH_HEAD^{commit}')"
    [ "$tagged" = "$SHA" ] || no_packages "the tag is the commit $tagged, but they were built from $SHA" "$TAG"
    "$TOOLS/release.sh" --attach "$TAG" --yes || attach_failed "release.sh --attach failed (see above)"
  fi
  release_lock || true
  RELEASED=true
  if [ "$ATTACH" = true ]; then
    echo "Linux: attached (AppImage + .deb, x64 + arm64), apt published"
  else
    echo "Linux: built, not attached ($PACKAGES)"
  fi
}

attach_failed() {
  echo "error: Linux is not attached to $TAG: $1" >&2
  echo "       the packages are in $PACKAGES; re-run: linux/scripts/release.sh --attach $TAG --yes" >&2
  exit 2
}

# --- abort -------------------------------------------------------------------------------------------------------
cmd_abort() {
  if [ -f "$LEG" ]; then
    read_leg
    end_build
    rm -f "$LEG" "$STATUS" "$STATUS.tmp" "$RECORD"
  fi
  release_lock || exit 1
  echo "==> Linux: no build of $TAG runs, and it does not hold the Linux lock"
}

case "$CMD" in
  preflight) preflight; echo "==> Linux: ready" ;;
  start) cmd_start ;;
  finish) cmd_finish ;;
  abort) cmd_abort ;;
  _build) cmd_build ;;
esac
