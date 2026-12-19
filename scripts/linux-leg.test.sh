#!/usr/bin/env bash
#
# linux-leg.test.sh - Tests scripts/linux-leg.sh with stub tools, in a temp dir.
#
# Real: linux-leg.sh and linux/scripts/vmlock.sh, with HOME in the temp dir, so the lock is never this Mac's. Stubs,
# which log their calls: vmpal and cloudflare (first on the PATH), buildvm.sh, release.sh, sign-feed.sh,
# sign-apt.sh and apt-publish.sh. The repository is a temp one whose origin is itself. Nothing real runs: no VM, no
# build, no GitHub (gh is a stub that fails), no Keychain, no Cloudflare. Guarded: no build beside another session's lock or VM, no lock or build left behind, and
# packages of one commit only.
#
# Usage:
#   scripts/linux-leg.test.sh      # prints "all tests passed" (and the count), exit 0
#
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LEG_SH="$HERE/linux-leg.sh"
VMLOCK_SH="$(dirname "$HERE")/linux/scripts/vmlock.sh"
TAG="v0.0.1"
ARM=stub-arm64 AMD=stub-amd64 GUI=stub-test

die() { echo "error: $*" >&2; exit 1; }
[ -x "$LEG_SH" ] || die "$LEG_SH is not executable"

# The files this checkout must not get (not git status: other work may go on in the checkout meanwhile).
snapshot() { ls -lAR "$(dirname "$HERE")/release/linux" 2>/dev/null || true; }
BEFORE="$(snapshot)"

TMP="$(mktemp -d "${TMPDIR:-/tmp}/linux-leg-test.XXXXXX")"
# The build groups started (cases run in subshells): any left alive get SIGTERM at the end.
PGIDS="$TMP/pgids"
cleanup() {
  local g
  if [ -f "$PGIDS" ]; then
    while read -r g; do kill -TERM -- "-$g" 2>/dev/null || true; done <"$PGIDS"
  fi
  rm -rf "${TMP:?}"
}
trap cleanup EXIT

ROOT="$TMP/root"
BIN="$TMP/bin"
CFBIN="$TMP/cfbin" # cloudflare alone: a case drops this folder from the PATH
TOOLS="$TMP/tools"
OUT="$TMP/ssd/FlyPad"
LOCK="$TMP/home/.vmpal-locks/linux.lock"
LEG="$ROOT/release/linux/$TAG.leg"
mkdir -p "$ROOT" "$BIN" "$CFBIN" "$TOOLS" "$TMP/ssd" "$TMP/home"
cp "$VMLOCK_SH" "$TOOLS/vmlock.sh"
printf 'build-arm64=%s\nbuild-amd64=%s\ntest=%s\n' "$ARM" "$AMD" "$GUI" >"$TMP/vms.conf"

# --- Stubs -------------------------------------------------------------------------------------------------------
cat >"$BIN/vmpal" <<'EOF'
#!/usr/bin/env bash
# VMs are files of $STUB_STATE: the name is the id, the content the state.
set -euo pipefail
echo "vmpal $*" >>"$STUB_LOG"
cd "$STUB_STATE"
case "$1" in
  list) for vm in *; do printf '{"id":"%s","guest":"linux","state":"%s"}\n' "$vm" "$(<"$vm")"; done | jq -s '{vms: .}' ;;
  info) [ -f "$2" ] ;;
  start) echo running >"$2" ;;
  stop) echo stopped >"$2" ;;
  *) exit 64 ;;
esac
EOF
cat >"$BIN/gh" <<'EOF'
#!/usr/bin/env bash
echo "gh $*" >>"$STUB_LOG"
exit 1
EOF
cat >"$CFBIN/cloudflare" <<'EOF'
#!/usr/bin/env bash
echo "cloudflare $*" >>"$STUB_LOG"
[ "$*" = "auth whoami" ] && exit "${STUB_CF_RC:-0}"
exit 64
EOF
cat >"$TOOLS/sign-apt.sh" <<'EOF'
#!/usr/bin/env bash
echo "sign-apt.sh $*" >>"$STUB_LOG"
[ "$*" = --preflight ] && exit "${STUB_APT_SIGN_RC:-0}"
exit 64
EOF
cat >"$TOOLS/apt-publish.sh" <<'EOF'
#!/usr/bin/env bash
echo "apt-publish.sh $*" >>"$STUB_LOG"
[ "$*" = --check-live ] && exit "${STUB_LIVE_RC:-0}"
exit 64
EOF
cat >"$TOOLS/sign-feed.sh" <<'EOF'
#!/usr/bin/env bash
echo "sign-feed.sh $*" >>"$STUB_LOG"
if [ "$*" = --preflight ]; then
  [ "${STUB_SIGN_RC:-0}" = 0 ] || echo "sign-feed: no Keychain item flypad-linux-update-key (account flypad)" >&2
  exit "${STUB_SIGN_RC:-0}"
fi
exit 64
EOF
cat >"$TOOLS/release.sh" <<'EOF'
#!/usr/bin/env bash
echo "release.sh $*" >>"$STUB_LOG"
if [ "$1" = --check ]; then echo "OK: checked"; exit "${STUB_CHECK_RC:-0}"; fi
echo "Done. Linux is attached"
exit "${STUB_ATTACH_RC:-0}"
EOF
# As buildvm.sh all package: both arches under the session's lock, one VM after the other.
cat >"$TOOLS/buildvm.sh" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
echo "buildvm.sh $* ($FLYPAD_SESSION)" >>"$STUB_LOG"
here="$(dirname "$0")"
for vm in stub-arm64 stub-amd64; do
  "$here/vmlock.sh" acquire "buildvm"
  "$here/vmlock.sh" switch "$vm"
  sleep "${STUB_BUILD_SLEEP:-0.5}"
  [ "${STUB_BUILD_RC:-0}" = 0 ] || exit "$STUB_BUILD_RC"
done
mkdir -p "$FLYPAD_LINUX_LEG_OUT/release/$STUB_TAG"
cd "$FLYPAD_LINUX_LEG_OUT/release/$STUB_TAG"
for f in "FlyPad-${STUB_TAG#v}-"{x86_64,aarch64}.AppImage "flypad_${STUB_TAG#v}_"{amd64,arm64}.deb SHA256SUMS-linux.txt; do
  echo "$f" >"$f"
done
[ -z "${STUB_LOSE:-}" ] || rm "$STUB_LOSE"
echo "build-done" >>"$STUB_LOG"
EOF
chmod +x "$BIN"/* "$CFBIN"/* "$TOOLS"/*

export HOME="$TMP/home" PATH="$CFBIN:$BIN:$PATH" GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
export FLYPAD_LINUX_LEG_ROOT="$ROOT" FLYPAD_LINUX_LEG_TOOLS="$TOOLS" FLYPAD_LINUX_LEG_OUT="$OUT"
export FLYPAD_LINUX_VMS_CONF="$TMP/vms.conf" FLYPAD_LINUX_LEG_POLL=0.2 FLYPAD_LINUX_LEG_TIMEOUT=30
export STUB_LOG="$TMP/calls.log" STUB_STATE="$TMP/vms" STUB_TAG="$TAG"
unset FLYPAD_SESSION

# --- The temp repository: the tag on the release commit, then a commit on top ------------------------------------
commit() { git -C "$ROOT" -c user.name=t -c user.email=t@example.invalid commit -q --allow-empty "$@"; }
git init -q "$ROOT"
printf 'settings:\n  MARKETING_VERSION: "%s"\n' "${TAG#v}" >"$ROOT/project.yml"
git -C "$ROOT" add project.yml
commit -m release
SHA="$(git -C "$ROOT" rev-parse HEAD)"
git -C "$ROOT" -c user.name=t -c user.email=t@example.invalid tag -a "$TAG" -m "$TAG"
commit -m later
LATER="$(git -C "$ROOT" rev-parse HEAD)"
git -C "$ROOT" remote add origin "$ROOT"

# --- Helpers -----------------------------------------------------------------------------------------------------
reset_case() {
  rm -rf "${TMP:?}/root/release" "${TMP:?}/vms" "${TMP:?}/ssd/FlyPad" "${TMP:?}/home/.vmpal-locks"
  mkdir -p "$STUB_STATE"
  echo stopped | tee "$STUB_STATE/$ARM" "$STUB_STATE/$AMD" >"$STUB_STATE/$GUI"
  : >"$STUB_LOG"
}

# Each case runs in a subshell, where set -e does not hold (an if condition): fail exits it.
fail() { echo "  $*" >&2; exit 1; }

# leg <expected exit code> <argument>...: sets LEG_OUT (stdout and stderr).
leg() {
  local want="$1" rc=0
  shift
  LEG_OUT="$("$LEG_SH" "$@" 2>&1)" || rc=$?
  if [ "$1" = start ] && [ -f "$LEG" ]; then sed -n 's/^pgid=//p' "$LEG" | tee -a "$PGIDS" >"$TMP/pgid"; fi
  [ "$rc" = "$want" ] || fail "$* exited $rc, not $want: $LEG_OUT"
}

leg_get() { sed -n "s/^$1=//p" "$LEG"; }
last_line() { printf '%s\n' "$LEG_OUT" | tail -n 1; }
called() { grep -qF -- "$1" "$STUB_LOG"; }
has() { grep -qF -- "$1" <<<"$LEG_OUT" || fail "no '$1' in: $LEG_OUT"; }
not_built() { ! called "buildvm.sh" || fail "a build was started"; }
all_stopped() { [ "$(sort -u "$STUB_STATE"/*)" = stopped ] || fail "a VM still runs: $(head "$STUB_STATE"/*)"; }
no_lock() { [ ! -e "$LOCK" ] || fail "the lock is still there: $(cat "$LOCK")"; }
group_gone() { ! kill -0 -- "-$(cat "$TMP/pgid")" 2>/dev/null || fail "the build's process group is still alive"; }
clean_end() { no_lock; all_stopped; group_gone; }
# The PATH without any folder that holds a cloudflare.
no_cloudflare_path() {
  local d out="" IFS=:
  for d in $PATH; do
    [ -x "$d/cloudflare" ] || out="${out:+$out:}$d"
  done
  echo "$out"
}
other_lock() {
  mkdir -p "$(dirname "$LOCK")"
  printf 'project=Other\nsession=o1\nstarted=2026-01-02T03:04:05Z\npurpose=x\nvm=\n' >"$LOCK"
}

# --- Cases -------------------------------------------------------------------------------------------------------
case_held_lock() {
  reset_case
  other_lock
  cp "$LOCK" "$TMP/lock.before"
  leg 75 start "$TAG" "$SHA"
  has "Linux lock held by Other since 2026-01-02T03:04:05Z: wait and re-run /cf-ship, or pass --no-linux"
  leg 75 preflight
  leg 0 abort "$TAG"
  cmp -s "$LOCK" "$TMP/lock.before" || fail "the other session's lock changed"
  not_built
  [ ! -e "$LEG" ] || fail "start wrote a .leg"
  ! grep -qE '^vmpal (start|stop)' "$STUB_LOG" || fail "a VM was started or stopped"
}

case_foreign_vm() {
  reset_case
  echo running >"$STUB_STATE/$GUI"
  leg 76 preflight
  leg 76 start "$TAG" "$SHA"
  has "$GUI"
  not_built
  no_lock
  [ "$(<"$STUB_STATE/$GUI")" = running ] || fail "the foreign VM was stopped"
}

case_preflight_fails() {
  reset_case
  # The feed key is the first secret check: fail-fast, nothing after it runs.
  STUB_SIGN_RC=1 leg 1 start "$TAG" "$SHA"
  has "no Keychain item flypad-linux-update-key"
  ! called "sign-apt.sh" || fail "the apt key was checked after the feed key failed"
  ! called "cloudflare" || fail "cloudflare was checked after the feed key failed"
  ! called "apt-publish.sh" || fail "the live apt repo was checked after the feed key failed"
  no_lock
  STUB_SIGN_RC=1 leg 1 preflight
  has "no Keychain item flypad-linux-update-key"
  STUB_CF_RC=1 leg 1 start "$TAG" "$SHA"
  has "run ! cloudflare auth login"
  no_lock
  STUB_APT_SIGN_RC=1 leg 1 start "$TAG" "$SHA"
  has "sign-apt.sh --preflight failed"
  no_lock
  # No cloudflare anywhere on the PATH (neither the stub's folder nor one that holds a real one).
  PATH="$(no_cloudflare_path)" leg 1 preflight
  has "install the official Cloudflare CLI as 'cloudflare'"
  mv "$STUB_STATE/$AMD" "$STUB_STATE/unknown"
  leg 1 start "$TAG" "$SHA"
  has "VMPal does not know the build-amd64 VM"
  no_lock
  leg 1 start "$TAG" 0123456789abcdef0123456789abcdef01234567
  leg 1 start v9.9.9 "$SHA"
  has "not 9.9.9"
  leg 64 start "$TAG"
  not_built
  no_lock
  [ ! -e "$LEG" ] || fail "start wrote a .leg"
}

case_preflight_ok() {
  reset_case
  leg 0 preflight
  [ "$(last_line)" = "==> Linux: ready" ] || fail "last line: $(last_line)"
  called "sign-feed.sh --preflight" || fail "no trial build"
  called "cloudflare auth whoami" || fail "the Cloudflare login was not checked"
  called "sign-apt.sh --preflight" || fail "the apt key was not checked"
  called "apt-publish.sh --check-live" || fail "the live apt repo was not checked"
  # The order: feed key, apt key, Cloudflare login, live apt repo.
  [ "$(grep -oE '^(sign-feed.sh|sign-apt.sh|cloudflare|apt-publish.sh)' "$STUB_LOG" | tr '\n' ' ')" = \
    "sign-feed.sh sign-apt.sh cloudflare apt-publish.sh " ] || fail "order: $(cat "$STUB_LOG")"
  not_built
  no_lock
  ! grep -qE '^vmpal (start|stop)' "$STUB_LOG" || fail "a VM was started or stopped"
}

# The exit-code contract of apt-publish.sh --check-live as the preflight (and release.sh) read it: 0 live and 3 the
# first-publish state are OK; 1, 2 and anything else refuse, and no release starts. Whether the three conditions of
# the first publish hold is --check-live's own check (linux/scripts/release.test.sh); here only its exit code counts.
case_preflight_apt_live() {
  local rc
  reset_case
  for rc in 1 2 4 124 127; do
    STUB_LIVE_RC=$rc leg 1 preflight
    has "--check-live exit $rc"
    STUB_LIVE_RC=$rc leg 1 start "$TAG" "$SHA"
    not_built
    no_lock
  done
  : >"$STUB_LOG"
  STUB_LIVE_RC=3 leg 0 preflight
  [ "$(last_line)" = "==> Linux: ready" ] || fail "last line: $(last_line)"
  has "first release publishes apt first"
  called "apt-publish.sh --check-live" || fail "the live apt repo was not checked"
  STUB_LIVE_RC=3 leg 0 start "$TAG" "$SHA"
  leg 0 abort "$TAG"
  STUB_LIVE_RC=0 leg 0 preflight
  [ "$(last_line)" = "==> Linux: ready" ] || fail "last line: $(last_line)"
  clean_end
}

case_start_abort() {
  reset_case
  export STUB_BUILD_SLEEP=20
  leg 0 start "$TAG" "$SHA"
  [ "$(leg_get sha)" = "$SHA" ] || fail ".leg sha is $(leg_get sha)"
  grep -qx "session=ship-$TAG" "$LOCK" || fail "the lock is not the release's: $(cat "$LOCK")"
  [ "$(ps -o pgid= -p "$(leg_get pid)" | tr -d ' ')" = "$(leg_get pid)" ] || fail "the build has no group of its own"
  leg 1 start "$TAG" "$SHA"
  has "already runs"
  [ -e "$LOCK" ] || fail "the refused start released the lock"
  leg 0 abort "$TAG"
  clean_end
  called "vmpal stop $ARM" || fail "the build VM was not stopped"
  ! called "build-done" || fail "the build was not ended"
  [ ! -e "$LEG" ] || fail "abort left the .leg"
  # The second one does nothing, also when another session has taken the lock since.
  other_lock
  cp "$STUB_LOG" "$TMP/log.before"
  leg 0 abort "$TAG"
  grep -qx project=Other "$LOCK" || fail "the second abort took the other session's lock"
  cmp -s "$STUB_LOG" "$TMP/log.before" || fail "the second abort called a tool"
  leg 1 finish "$TAG" "$SHA"
}

case_finish_no_attach() {
  reset_case
  leg 0 start "$TAG" "$SHA"
  ! called "build-done" || fail "start waited for the build"
  leg 0 finish "$TAG" "$SHA" --no-attach
  called "build-done" || fail "finish did not wait for the build"
  called "buildvm.sh all package --ref $SHA (ship-$TAG)" || fail "wrong build: $(grep buildvm "$STUB_LOG")"
  [ "$(last_line)" = "Linux: built, not attached ($OUT/release/$TAG)" ] || fail "last line: $(last_line)"
  [ -f "$OUT/release/$TAG/SHA256SUMS-linux.txt" ] || fail "the packages are gone"
  [ -f "$OUT/logs/$TAG.build.log" ] || fail "no log on the SSD"
  ! called "release.sh --attach" || fail "release.sh was called"
  clean_end
  # Resume: the kept packages are attached later, without a build or the lock, also after a start that failed.
  STUB_SIGN_RC=1 leg 1 start "$TAG" "$SHA"
  no_lock
  leg 0 finish "$TAG" "$SHA"
  called "release.sh --attach $TAG --yes" || fail "the kept packages were not attached"
}

case_finish_attach() {
  reset_case
  leg 0 start "$TAG" "$SHA"
  leg 0 finish "$TAG" "$SHA"
  [ "$(grep -nF build-done "$STUB_LOG" | cut -d: -f1)" -lt "$(grep -nF "release.sh --attach" "$STUB_LOG" | cut -d: -f1)" ] ||
    fail "attached before the build ended"
  called "release.sh --attach $TAG --yes" || fail "not attached: $(cat "$STUB_LOG")"
  [ "$(last_line)" = "Linux: attached (AppImage + .deb, x64 + arm64), apt published" ] || fail "last line: $(last_line)"
  clean_end
}

# The re-run hint passes the tag as the commit.
case_tag_as_ref() {
  reset_case
  leg 0 start "$TAG" "$TAG"
  [ "$(leg_get sha)" = "$SHA" ] || fail ".leg sha is $(leg_get sha), not the tag's commit"
  leg 0 finish "$TAG" "$TAG"
  clean_end
}

case_attach_fails() {
  reset_case
  leg 0 start "$TAG" "$SHA"
  STUB_ATTACH_RC=1 leg 2 finish "$TAG" "$SHA"
  has "re-run: linux/scripts/release.sh --attach $TAG --yes"
  [ -f "$OUT/release/$TAG/SHA256SUMS-linux.txt" ] || fail "the packages are gone"
  clean_end
}

case_build_fails() {
  reset_case
  export STUB_BUILD_RC=7
  leg 0 start "$TAG" "$SHA"
  leg 1 finish "$TAG" "$SHA"
  has "the build failed (exit 7"
  has "scripts/linux-leg.sh start $TAG $SHA"
  ! called "release.sh" || fail "a failed build was attached"
  clean_end
  # A re-run does not read the old status.
  unset STUB_BUILD_RC
  leg 0 start "$TAG" "$SHA"
  leg 0 finish "$TAG" "$SHA"
  clean_end
}

case_build_times_out() {
  reset_case
  export STUB_BUILD_SLEEP=20
  leg 0 start "$TAG" "$SHA"
  FLYPAD_LINUX_LEG_TIMEOUT=1 leg 1 finish "$TAG" "$SHA"
  has "took more than 1 s"
  clean_end
}

case_sha_mismatch() {
  reset_case
  export STUB_BUILD_SLEEP=20
  leg 0 start "$TAG" "$SHA"
  leg 1 finish "$TAG" "$LATER"
  has "start built $SHA, not $LATER"
  ! called "release.sh" || fail "packages of another commit were attached"
  clean_end
}

# Built and finished as one commit, but the tag on origin is another.
case_tag_mismatch() {
  reset_case
  leg 0 start "$TAG" "$LATER"
  leg 1 finish "$TAG" "$LATER"
  has "the tag is the commit $SHA"
  has "scripts/linux-leg.sh start $TAG $TAG"
  ! called "release.sh --attach" || fail "packages of another commit were attached"
  clean_end
}

# The record of the packages: owner-only, and needed by finish, which also stops when the files are not those in it.
case_record() {
  local record="$ROOT/release/linux/$TAG.packages" name="FlyPad-${TAG#v}-x86_64.AppImage"
  reset_case
  leg 0 start "$TAG" "$SHA"
  leg 0 finish "$TAG" "$SHA" --no-attach
  called "release.sh --check $TAG" || fail "the packages were not checked"
  [ "$(stat -f %Lp "$record")" = 600 ] || fail "the record has the mode $(stat -f %Lp "$record")"
  [ "$(head -n 1 "$record")" = "commit=$SHA" ] || fail "the record is not of $SHA: $(head -n 1 "$record")"
  [ "$(wc -l <"$record" | tr -d ' ')" = 6 ] || fail "the record has $(wc -l <"$record") lines, not 6"
  grep -qxF "$(echo "$name" | shasum -a 256 | cut -d' ' -f1) $((${#name} + 1)) $name" "$record" || fail "wrong: $(cat "$record")"
  export STUB_CHECK_RC=1
  leg 1 finish "$TAG" "$SHA"
  has "are not the ones that were built"
  has "scripts/linux-leg.sh start $TAG $SHA"
  export STUB_CHECK_RC=0
  mv "$record" "$record.old"
  leg 1 finish "$TAG" "$SHA"
  has "is not the record of $SHA"
  ! called "release.sh --attach" || fail "packages without a record were attached"
  clean_end
}

# A build that ends well without one of the files has no packages.
case_record_fails() {
  reset_case
  export STUB_LOSE="flypad_${TAG#v}_arm64.deb"
  leg 0 start "$TAG" "$SHA"
  leg 1 finish "$TAG" "$SHA"
  has "the build failed (exit 1"
  [ ! -e "$ROOT/release/linux/$TAG.packages" ] || fail "a record was written"
  clean_end
}

# A ref that does not resolve: finish ends the build and releases the lock, as for another commit.
case_bad_ref() {
  reset_case
  export STUB_BUILD_SLEEP=20
  leg 0 start "$TAG" "$SHA"
  leg 1 finish "$TAG" no-such-ref
  has "'no-such-ref' is not a commit here"
  has "scripts/linux-leg.sh start $TAG $SHA"
  ! called "build-done" || fail "the build was not ended"
  clean_end
}

# A signal to a waiting finish leaves the build and the lock to the next finish (ship.sh's EXIT handler).
case_finish_interrupted() {
  local pid rc=0
  reset_case
  export STUB_BUILD_SLEEP=1.5
  leg 0 start "$TAG" "$SHA"
  "$LEG_SH" finish "$TAG" "$SHA" >/dev/null 2>&1 &
  pid=$!
  sleep 0.7
  kill -TERM "$pid"
  wait "$pid" || rc=$?
  [ "$rc" = 143 ] || fail "the interrupted finish exited $rc"
  [ -e "$LOCK" ] || fail "the lock was released under a running build"
  leg 0 finish "$TAG" "$SHA" --no-attach
  called "build-done" || fail "the build was ended"
  clean_end
}

# abort releases the Linux lock (and stops the VM the build started), also while the build runs; never another
# session's lock.
case_abort_releases_lock() {
  reset_case
  export STUB_BUILD_SLEEP=20
  leg 0 start "$TAG" "$SHA"
  [ -e "$LOCK" ] || fail "start did not take the lock"
  leg 0 abort "$TAG"
  no_lock
  all_stopped
  group_gone
  ! called "build-done" || fail "the build was not ended"
}

# scripts/ship.sh in a temp repository with stubs for everything it runs: --no-linux writes the marker, never calls
# linux-leg.sh and skips the Linux changelog check; without it the check runs (and refuses), then preflight and start run
# before the first Windows build and a failure before the tag aborts the Linux leg.
setup_ship_repo() {
  SHIP="$(mktemp -d "$TMP/ship.XXXXXX")"
  SHIPBIN="$SHIP.bin"
  mkdir -p "$SHIP/scripts" "$SHIP/windows/scripts" "$SHIP/App/EditorWeb" "$SHIP/editor" "$SHIPBIN"
  cp "$HERE/ship.sh" "$SHIP/scripts/ship.sh"
  printf 'settings:\n  MARKETING_VERSION: "%s"\n' "${TAG#v}" >"$SHIP/project.yml"
  printf '# Changelog\n\n## [%s] - 2026-01-01\n\n- macOS change\n' "${TAG#v}" >"$SHIP/CHANGELOG.md"
  printf '# Changelog\n\n## [%s] - 2026-01-01\n\n- Windows change\n' "${TAG#v}" >"$SHIP/windows/CHANGELOG.md"
  printf '<Project><PropertyGroup>\n<Version>%s</Version>\n</PropertyGroup></Project>\n' "${TAG#v}" >"$SHIP/windows/Directory.Build.props"
  echo "bundle" >"$SHIP/App/EditorWeb/index.js"
  printf 'release/\n' >"$SHIP/.gitignore"
  # Logging stubs: every Linux, Windows or macOS step ship.sh reaches.
  cat >"$SHIP/scripts/linux-leg.sh" <<'LEGEOF'
#!/usr/bin/env bash
echo "linux-leg.sh $*" >>"$STUB_LOG"
if [ "$1" = finish ]; then
  echo "Linux: attached 4 packages"
  exit "${STUB_FINISH_RC:-0}"
fi
exit "${STUB_LEG_RC:-0}"
LEGEOF
  printf '#!/usr/bin/env bash\necho "vm-release.sh $*" >>"$STUB_LOG"\nexit "${STUB_WIN_RC:-1}"\n' >"$SHIP/windows/scripts/vm-release.sh"
  # The macOS steps: log only. publish-release.sh creates the tag (as the real one does) and fails on STUB_PUBLISH_FAIL.
  for s in build-and-notarize publish-appcast publish-cask; do
    printf '#!/usr/bin/env bash\necho "%s.sh $*" >>"$STUB_LOG"\n' "$s" >"$SHIP/scripts/$s.sh"
  done
  cat >"$SHIP/scripts/publish-release.sh" <<'PUBEOF'
#!/usr/bin/env bash
echo "publish-release.sh $*" >>"$STUB_LOG"
git tag "$STUB_TAG"
[ -z "${STUB_PUBLISH_FAIL:-}" ]
PUBEOF
  chmod +x "$SHIP"/scripts/*.sh "$SHIP"/windows/scripts/*.sh
  cat >"$SHIPBIN/gh" <<'GHEOF'
#!/usr/bin/env bash
case "$*" in
  "auth status") ;;
  repo\ view*) echo PUBLIC ;;
  api\ *) echo true ;;
  *) exit 1 ;;
esac
GHEOF
  printf '#!/usr/bin/env bash\nexit 0\n' >"$SHIPBIN/npm"
  chmod +x "$SHIPBIN"/*
  git init -q -b main "$SHIP"
  git -C "$SHIP" add -A
  git -C "$SHIP" -c user.name=t -c user.email=t@example.invalid commit -q -m release
  git -C "$SHIP" remote add origin "$SHIP"
  git -C "$SHIP" fetch -q origin main
}

ship() { # ship <expected exit code> <argument>...
  local want="$1" rc=0
  shift
  SHIP_OUT="$(cd "$SHIP" && PATH="$SHIPBIN:$PATH" scripts/ship.sh "$@" 2>&1)" || rc=$?
  [ "$rc" = "$want" ] || fail "ship.sh $* exited $rc, not $want: $SHIP_OUT"
}

case_ship_no_linux() {
  reset_case
  setup_ship_repo
  ship 1 --no-linux
  grep -qF "Linux: skipped (--no-linux)" <<<"$SHIP_OUT" || fail "no skip line: $SHIP_OUT"
  [ -f "$SHIP/release/linux/$TAG.no-linux" ] || fail "no marker"
  [ "$(wc -l <"$SHIP/release/linux/$TAG.no-linux" | tr -d ' ')" = 1 ] || fail "the marker is not one line"
  ! called "linux-leg.sh" || fail "the Linux leg ran with --no-linux: $(cat "$STUB_LOG")"
  # No Linux changelog is needed (the repo has none), and the Windows leg still ran (it failed, by stub).
  called "vm-release.sh" || fail "the Windows leg did not run"
  ! grep -qF "linux/CHANGELOG.md" <<<"$SHIP_OUT" || fail "the Linux changelog was checked: $SHIP_OUT"
  ship 64 --bogus
}

case_ship_linux_checks_and_order() {
  reset_case
  setup_ship_repo
  # Without --no-linux the Linux changelog section is required, before anything is built.
  ship 1
  grep -qF "no '## [${TAG#v}]' section with content in linux/CHANGELOG.md" <<<"$SHIP_OUT" || fail "no changelog error: $SHIP_OUT"
  ! called "linux-leg.sh" || fail "the Linux leg ran without a changelog"
  ! called "vm-release.sh" || fail "the Windows leg ran without a Linux changelog"
  mkdir -p "$SHIP/linux"
  printf '# Changelog\n\n## [%s] - 2026-01-01\n\n- Linux change\n' "${TAG#v}" >"$SHIP/linux/CHANGELOG.md"
  git -C "$SHIP" add -A
  git -C "$SHIP" -c user.name=t -c user.email=t@example.invalid commit -q -m linux
  git -C "$SHIP" fetch -q origin main
  : >"$STUB_LOG"
  # The Linux preflight and start run before the first Windows build; the Windows build then fails before the tag
  # exists, so the EXIT trap aborts the Linux leg. No marker.
  ship 1
  [ "$(grep -oE '^(linux-leg.sh [a-z]+|vm-release.sh [a-z]+)' "$STUB_LOG" | tr '\n' '|')" = \
    "linux-leg.sh preflight|linux-leg.sh start|vm-release.sh check|vm-release.sh build|linux-leg.sh abort|" ] ||
    fail "order: $(cat "$STUB_LOG")"
  grep -qF "linux-leg.sh start $TAG $(git -C "$SHIP" rev-parse HEAD)" "$STUB_LOG" || fail "start without the release sha"
  [ ! -e "$SHIP/release/linux/$TAG.no-linux" ] || fail "a marker with the Linux leg"
  # A Linux leg that cannot start (75: lock held) stops before any Windows or macOS build.
  : >"$STUB_LOG"
  STUB_LEG_RC=75 ship 75
  ! called "vm-release.sh" || fail "the Windows leg ran after a held Linux lock"
  ! called "linux-leg.sh abort" || fail "abort after a leg that never started"
}

# Both Windows steps pass (by stub), so ship.sh reaches the macOS steps.
ship_ok_env() { mkdir -p "$SHIP/release/windows/${TAG#v}"; echo x >"$SHIP/release/windows/${TAG#v}/FlyPad-win-x64-Setup.exe"; }
add_linux_changelog() {
  mkdir -p "$SHIP/linux"
  printf '# Changelog\n\n## [%s] - 2026-01-01\n\n- Linux change\n' "${TAG#v}" >"$SHIP/linux/CHANGELOG.md"
  git -C "$SHIP" add -A
  git -C "$SHIP" -c user.name=t -c user.email=t@example.invalid commit -q -m linux
  git -C "$SHIP" fetch -q origin main
}
ship_calls() { grep -oE "$1" "$STUB_LOG" | tr '\n' '|'; }

# A failure after the tag exists (publish-release.sh made it, then failed): the EXIT trap finishes the Linux leg with
# --no-attach and never aborts it.
case_ship_failure_after_tag() {
  reset_case
  setup_ship_repo
  add_linux_changelog
  ship_ok_env
  : >"$STUB_LOG"
  STUB_WIN_RC=0 STUB_PUBLISH_FAIL=1 ship 1
  called "linux-leg.sh finish $TAG $(git -C "$SHIP" rev-parse HEAD) --no-attach" || fail "no finish --no-attach: $(cat "$STUB_LOG")"
  ! called "linux-leg.sh abort" || fail "abort after the tag exists: $(cat "$STUB_LOG")"
  ! called "publish-appcast.sh" || fail "the appcast ran after a failed release"
  grep -qF "linux/scripts/release.sh --attach $TAG --yes" <<<"$SHIP_OUT" || fail "no attach hint: $SHIP_OUT"
}

# Step 6: finish (without --no-attach) is the very last step, after the cask; the summary has the Linux line.
case_ship_success_order() {
  reset_case
  setup_ship_repo
  add_linux_changelog
  ship_ok_env
  : >"$STUB_LOG"
  STUB_WIN_RC=0 ship 0
  [ "$(ship_calls '^(linux-leg.sh (preflight|start|finish)|build-and-notarize.sh|publish-(release|appcast|cask).sh)')" = \
    "linux-leg.sh preflight|linux-leg.sh start|build-and-notarize.sh|publish-release.sh|publish-appcast.sh|publish-cask.sh|linux-leg.sh finish|" ] ||
    fail "order: $(cat "$STUB_LOG")"
  grep -qxF "linux-leg.sh finish $TAG $(git -C "$SHIP" rev-parse HEAD)" "$STUB_LOG" || fail "finish with --no-attach or without the sha: $(cat "$STUB_LOG")"
  ! called "linux-leg.sh abort" || fail "abort after a good run"
  grep -qxF "  Linux: attached 4 packages" <<<"$SHIP_OUT" || fail "no Linux line in the summary: $SHIP_OUT"
  grep -qF "publish-release.sh --yes --windows release/windows/${TAG#v} --linux release/export/FlyPad-${TAG#v}.zip" "$STUB_LOG" ||
    fail "publish-release.sh without --linux: $(cat "$STUB_LOG")"
}

# finish exits 1 (build or finish failed) or 2 (attach failed): resume hint, exit 1, and no second finish or abort.
case_ship_finish_rc() {
  local rc hint
  for rc in 1 2; do
    reset_case
    setup_ship_repo
    add_linux_changelog
    ship_ok_env
    : >"$STUB_LOG"
    STUB_WIN_RC=0 STUB_FINISH_RC=$rc ship 1
    if [ "$rc" = 1 ]; then hint="scripts/linux-leg.sh start $TAG $TAG"; else hint="linux/scripts/release.sh --attach $TAG --yes"; fi
    grep -qF "$hint" <<<"$SHIP_OUT" || fail "rc $rc: no hint '$hint': $SHIP_OUT"
    grep -qF "the Linux step failed: the release, appcast and cask are done" <<<"$SHIP_OUT" || fail "rc $rc: no error line: $SHIP_OUT"
    [ "$(grep -c '^linux-leg.sh finish' "$STUB_LOG")" = 1 ] || fail "rc $rc: finish ran more than once"
    ! called "linux-leg.sh abort" || fail "rc $rc: abort ran"
  done
}

# publish-release.sh in a temp repository: git talks to no remote (wrapper), gh is a stub that records the notes file.
case_publish_release_linux_section() {
  local d="$TMP/pub" bin="$TMP/pub.bin" real_git v="${TAG#v}"
  real_git="$(command -v git)"
  mkdir -p "$d/scripts" "$d/linux" "$d/release/export" "$bin"
  cp "$HERE/publish-release.sh" "$d/scripts/"
  printf '#!/usr/bin/env bash\nexit 0\n' >"$d/scripts/check-release-zip.sh"
  printf '#!/usr/bin/env bash\nif [ "$1 $2" = "release create" ]; then\n  while [ "$1" != --notes-file ]; do shift; done\n  cp "$2" "$PUB_NOTES"\nfi\nexit 0\n' >"$bin/gh"
  printf '#!/usr/bin/env bash\ncase "$1" in\n  fetch|push) exit 0 ;;\n  ls-remote) exit 2 ;;\nesac\nexec "%s" "$@"\n' "$real_git" >"$bin/git"
  chmod +x "$d"/scripts/*.sh "$bin"/*
  printf 'settings:\n  MARKETING_VERSION: "%s"\n' "$v" >"$d/project.yml"
  printf '# Changelog\n\n## [%s] - 2026-01-01\n\n- macOS change\n' "$v" >"$d/CHANGELOG.md"
  printf '# Changelog\n\n## [%s] - 2026-01-01\n\n- Linux change\n\n## [0.0.0] - 2025-01-01\n\n- old linux\n' "$v" >"$d/linux/CHANGELOG.md"
  echo zip >"$d/release/export/FlyPad-$v.zip"
  printf 'release/\n' >"$d/.gitignore"
  "$real_git" init -q -b main "$d"
  "$real_git" -C "$d" add -A
  "$real_git" -C "$d" -c user.name=t -c user.email=t@example.invalid commit -q -m release
  "$real_git" -C "$d" remote add origin https://github.com/Coprimal/FlyPad.git
  "$real_git" -C "$d" update-ref refs/remotes/origin/main HEAD
  export PUB_NOTES="$TMP/pub.notes"
  local out
  out="$(cd "$d" && PATH="$bin:$PATH" GH_REPO=Coprimal/FlyPad scripts/publish-release.sh --yes --linux 2>&1)" || fail "--linux failed: $out"
  [ "$(cat "$PUB_NOTES")" = "$(printf '## macOS\n\n- macOS change\n\n## Linux\n\n- Linux change')" ] || fail "body with --linux: $(cat "$PUB_NOTES")"
  # Without --linux the body is the macOS notes alone.
  "$real_git" -C "$d" tag -d "$TAG" >/dev/null
  out="$(cd "$d" && PATH="$bin:$PATH" GH_REPO=Coprimal/FlyPad scripts/publish-release.sh --yes 2>&1)" || fail "plain run failed: $out"
  [ "$(cat "$PUB_NOTES")" = "- macOS change" ] || fail "body without --linux: $(cat "$PUB_NOTES")"
}

# --- Run ---------------------------------------------------------------------------------------------------------
passed=0
failed=0
for c in case_held_lock case_foreign_vm case_preflight_fails case_preflight_ok case_preflight_apt_live \
    case_start_abort case_abort_releases_lock case_ship_no_linux case_ship_linux_checks_and_order case_ship_failure_after_tag \
    case_ship_success_order case_ship_finish_rc case_publish_release_linux_section case_finish_no_attach \
    case_finish_attach case_tag_as_ref case_attach_fails case_build_fails case_build_times_out case_sha_mismatch \
    case_tag_mismatch case_record case_record_fails case_bad_ref case_finish_interrupted; do
  if ( "$c" ); then
    echo "ok   ${c#case_}"
    passed=$((passed + 1))
  else
    echo "FAIL ${c#case_}"
    failed=$((failed + 1))
  fi
done

if [ "$BEFORE" != "$(snapshot)" ]; then
  echo "FAIL this checkout's release/linux/ changed" >&2
  failed=$((failed + 1))
fi

if (( failed > 0 )); then
  echo "$passed passed, $failed failed"
  exit 1
fi
echo "$passed passed"
echo "all tests passed"
