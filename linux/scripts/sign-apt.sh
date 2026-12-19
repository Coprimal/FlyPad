#!/usr/bin/env bash
# Signs the apt repository's index on the release Mac: writes InRelease and Release.gpg next to <dists/stable>/Release
# with the production apt signing key.
#
#   sign-apt.sh <dists/stable dir>
#   sign-apt.sh --preflight    before a release: check gpg, the Keychain item and HEAD's keyring, without the key
#
# The secret key is kept, base64, in the login Keychain (service coprimal-apt-signing-key, account echodiar), backed up
# in Bitwarden with its revocation certificate (docs/RELEASING.md §4.0): never in the repository, a VM or CI. It goes
# from the Keychain through a pipe into gpg, in a throwaway owner-only GNUPGHOME on the internal disk whose gpg-agent is
# killed and which is deleted on exit: never into argv, output, a kept file or a trace. macOS may ask to allow the access.
#
# A checkout with uncommitted or untracked files is refused, because its scripts run with the key. The signatures are
# checked with gpgv against HEAD's linux/packaging/deb/flypad-archive-keyring.pgp (exported with git show, so a
# changed or untracked keyring is never trusted): the one the .deb ships, so apt will accept what this signs.
#
# The old InRelease and Release.gpg are deleted first, and the new ones are kept only when gpgv verifies both. So after
# a failure there is neither, and one made for an earlier Release is never published beside a new one.
# Exit codes: 1 not signed, or preflight failed (the reason is on stderr), 2 usage.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LINUX_DIR="$(dirname "$SCRIPT_DIR")"
REPO_ROOT="$(dirname "$LINUX_DIR")"
KEYRING="linux/packaging/deb/flypad-archive-keyring.pgp"
KEYCHAIN_SERVICE=coprimal-apt-signing-key
KEYCHAIN_ACCOUNT=echodiar

fail() {
  echo "sign-apt: $*" >&2
  exit 1
}

# A subshell, so that the key and the switched-off trace (it prints assignments) end with it.
import_key() (
  { set +x; } 2>/dev/null
  rc=0
  key="$(security find-generic-password -s "$KEYCHAIN_SERVICE" -a "$KEYCHAIN_ACCOUNT" -w)" || rc=$?
  [[ $rc -ne 44 ]] || fail "no Keychain item $KEYCHAIN_SERVICE (account $KEYCHAIN_ACCOUNT): see docs/RELEASING.md §4.0"
  [[ $rc -eq 0 && -n $key ]] || fail "could not read $KEYCHAIN_SERVICE from the Keychain (security exited with $rc): access denied, or the Keychain is locked"
  # printf is a builtin: the key never reaches argv. Never a here-string: bash writes those to a temp file.
  printf '%s' "$key" | base64 -D | gpg --batch --quiet --import ||
    fail "could not import the key of $KEYCHAIN_SERVICE (not base64 of an OpenPGP secret key?)"
)

# Prints the fingerprint of the one secret key in GNUPGHOME.
secret_fingerprint() {
  local listing
  listing="$(gpg --batch --with-colons --list-secret-keys)" || fail "gpg could not list the imported key"
  [[ $(grep -c '^sec:' <<<"$listing") -eq 1 ]] || fail "$KEYCHAIN_SERVICE must hold exactly one secret key"
  awk -F: '$1 == "fpr" { print $10; exit }' <<<"$listing"
}

sign() {
  local fpr
  fpr="$(secret_fingerprint)"
  [[ -n $fpr ]] || fail "no fingerprint for the imported key"
  gpg --batch --yes --pinentry-mode loopback --local-user "$fpr" --digest-algo SHA512 \
    --clearsign --output "$INRELEASE" "$RELEASE" || fail "gpg could not write $INRELEASE"
  gpg --batch --yes --pinentry-mode loopback --local-user "$fpr" --digest-algo SHA512 \
    --detach-sign --armor --output "$RELEASE_GPG" "$RELEASE" || fail "gpg could not write $RELEASE_GPG"
}

# Both signatures by a key of HEAD's keyring, and InRelease's signed text is the Release file.
verify() {
  gpgv --quiet --keyring "$WORK/keyring.pgp" --output "$WORK/inrelease.txt" "$INRELEASE" 2>"$WORK/gpgv.log" ||
    { cat "$WORK/gpgv.log" >&2; return 1; }
  cmp -s "$WORK/inrelease.txt" "$RELEASE" || { echo "sign-apt: the signed text of $INRELEASE is not $RELEASE" >&2; return 1; }
  gpgv --quiet --keyring "$WORK/keyring.pgp" "$RELEASE_GPG" "$RELEASE" 2>"$WORK/gpgv.log" ||
    { cat "$WORK/gpgv.log" >&2; return 1; }
}

preflight() {
  local listing fpr expires day
  command -v gpg >/dev/null || fail "no gpg (brew install gnupg)"
  command -v gpgv >/dev/null || fail "no gpgv (brew install gnupg)"
  # Without -w: only whether the item exists, never its secret.
  local rc=0
  security find-generic-password -s "$KEYCHAIN_SERVICE" -a "$KEYCHAIN_ACCOUNT" >/dev/null 2>&1 || rc=$?
  [[ $rc -ne 44 ]] || fail "no Keychain item $KEYCHAIN_SERVICE (account $KEYCHAIN_ACCOUNT): see docs/RELEASING.md §4.0"
  [[ $rc -eq 0 ]] || fail "could not look up $KEYCHAIN_SERVICE in the Keychain (security exited with $rc)"
  listing="$(gpg --batch --with-colons --show-keys "$WORK/keyring.pgp" 2>/dev/null)" ||
    fail "gpg cannot read $KEYRING of $COMMIT"
  [[ $(grep -c '^pub:' <<<"$listing") -eq 1 ]] || fail "$KEYRING of $COMMIT must hold exactly one key"
  fpr="$(awk -F: '$1 == "fpr" { print $10; exit }' <<<"$listing")"
  expires="$(awk -F: '$1 == "pub" { print $7; exit }' <<<"$listing")"
  if [[ -z $expires ]]; then
    day=never
  else
    day="$(date -u -r "$expires" +%Y-%m-%d)"
    [[ $expires -ge $(($(date +%s) + 365 * 24 * 3600)) ]] ||
      echo "sign-apt: warning: the apt signing key expires on $day: rotate it (docs/RELEASING.md §4.0)" >&2
  fi
  echo "preflight OK: $fpr, expires $day"
}

PREFLIGHT=""
[[ $# -ne 1 || $1 != --preflight ]] || PREFLIGHT=1
[[ $# -eq 1 && -n $1 && ($1 != -* || -n $PREFLIGHT) ]] ||
  { echo "usage: sign-apt.sh <dists/stable dir> | --preflight" >&2; exit 2; }
DIST="${1%/}"
RELEASE="$DIST/Release"
INRELEASE="$DIST/InRelease"
RELEASE_GPG="$DIST/Release.gpg"
[[ $(uname -s) == Darwin ]] || fail "macOS only: the key is in the login Keychain"

if [[ -z $PREFLIGHT ]]; then
  rm -f "$INRELEASE" "$RELEASE_GPG"
  [[ -f $RELEASE && -r $RELEASE ]] || fail "can't read $RELEASE"
fi
DIRTY="$(git -C "$REPO_ROOT" status --porcelain --untracked-files=normal)" || fail "git status failed in $REPO_ROOT"
[[ -z $DIRTY ]] || fail "the checkout has uncommitted or untracked files (commit, stash or remove them):
$DIRTY"
COMMIT="$(git -C "$REPO_ROOT" rev-parse --verify 'HEAD^{commit}')" || fail "no HEAD commit in $REPO_ROOT"

# On the internal disk, not the caller's TMPDIR. Short: gpg-agent's socket path must stay under ~104 characters.
WORK="$(mktemp -d "$(getconf DARWIN_USER_TEMP_DIR)sa.XXXXXX")"
chmod 700 "$WORK"
export GNUPGHOME="$WORK"
VERIFIED="$PREFLIGHT" # a preflight has no signatures to delete
trap 'gpgconf --kill all >/dev/null 2>&1 || true; rm -rf "$WORK"; [[ -n $VERIFIED ]] || rm -f "$INRELEASE" "$RELEASE_GPG"' EXIT
# A trapped signal waits for the running command, which could otherwise write into $WORK after it is deleted.
trap 'exit 1' HUP INT TERM

git -C "$REPO_ROOT" show "$COMMIT:$KEYRING" >"$WORK/keyring.pgp" 2>/dev/null && [[ -s $WORK/keyring.pgp ]] ||
  fail "no $KEYRING in $COMMIT"

if [[ -n $PREFLIGHT ]]; then
  preflight
  exit
fi
import_key
sign
verify || fail "the signatures do not verify with $KEYRING of $COMMIT: not the production key, or the check could not run"
VERIFIED=1
echo "signed $INRELEASE and $RELEASE_GPG"
