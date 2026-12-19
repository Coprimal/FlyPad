#!/usr/bin/env bash
# Signs the Linux update feed on the release Mac: writes <feed.json>.sig with the production key.
#
#   sign-feed.sh <feed.json>
#   sign-feed.sh --preflight    before a release: check the checkout, build FeedSigner and start it, check that the
#                               Keychain item exists (its value is not read) and HEAD's ProductionPublicKey
#   sign-feed.sh keygen         once: make the key pair, put the seed into the Keychain, print the public key only
#
# The private key goes from the login Keychain into the environment of the one FeedSigner process that signs: never
# into argv, output, a file, a trace or another process. macOS may ask to allow the access.
#
# FeedSigner is built from the committed files of HEAD on every run, exported into an owner-only folder on the internal
# disk that is deleted on exit: never kept, and never on the SSD, which is mounted without ownership, so any account could swap the DLL there.
# The build and FeedSigner get a fixed environment, so no variable of the caller (DOTNET_STARTUP_HOOKS, ...) reaches
# them, and a home and a package folder of their own in there: no NuGet or MSBuild settings of the user, and no package
# from the shared cache. Only the SDK in ~/.dotnet is shared. So every run downloads FeedSigner's one package from
# nuget.org (it needs the network), and tools/FeedSigner/packages.lock.json refuses it when its content hash differs.
#
# Only committed code gets the key: the export holds nothing but HEAD's files, so an ignored file, or one changed during
# the build, never takes part. A checkout with uncommitted or untracked files is refused all the same
# (linux/update-feed.json and its .sig aside), because its scripts run too.
#
# The old .sig is deleted first, and the new one is kept only when UpdateFeed.ProductionPublicKey verifies it. So after
# a failure there is no .sig, and one made for an earlier feed is never published beside a new one.
# Exit codes: 1 not signed (the reason is on stderr), 2 usage.
set -euo pipefail

# One from the caller must not reach any process started here.
unset FLYPAD_LINUX_UPDATE_KEY

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LINUX_DIR="$(dirname "$SCRIPT_DIR")"
REPO_ROOT="$(dirname "$LINUX_DIR")"
UPDATE_FEED="linux/src/FlyPad.Linux.Core/Update/UpdateFeed.cs"
DOTNET="$HOME/.dotnet/dotnet"
KEYCHAIN_SERVICE=flypad-linux-update-key
KEYCHAIN_ACCOUNT=flypad

fail() {
  echo "sign-feed: $*" >&2
  exit 1
}

# Exports what FeedSigner's build reads of COMMIT to $WORK/src: the project, the files MSBuild, NuGet and the SDK look up
# from it to the root (with windows/Directory.Build.props, which linux/Directory.Build.props imports). Two empty files end MSBuild's searches that would otherwise go on above $WORK.
export_source() {
  local files=() file
  while IFS= read -r file; do files+=("$file"); done < <(git -C "$REPO_ROOT" ls-tree -r --name-only "$COMMIT" |
    grep -iE '^linux/tools/|^((linux|windows)/)?(Directory\.[^/]*|global\.json|nuget\.config)$')
  [[ ${#files[@]} -gt 0 ]] || fail "no FeedSigner in $COMMIT"
  mkdir "$WORK/src" # FeedSigner's files: linux/tools/ has its nuget.config and packages.lock.json
  git -C "$REPO_ROOT" archive --format=tar "$COMMIT" -- "${files[@]}" | tar -xf - -C "$WORK/src" ||
    fail "could not export FeedSigner's sources from $COMMIT"
  [[ -e $WORK/src/Directory.Build.targets ]] || echo '<Project />' >"$WORK/src/Directory.Build.targets"
  [[ -e $WORK/src/Directory.Build.rsp ]] || : >"$WORK/src/Directory.Build.rsp"
}

# In linux/, for its global.json. With that one NuGet config only, and locked: without a lock file NuGet would write one. No build servers: one that already runs has its starter's environment.
build_signer() (
  cd "$WORK/src/linux"
  [[ -s tools/FeedSigner/packages.lock.json ]] || fail "no linux/tools/FeedSigner/packages.lock.json in $COMMIT"
  "${CLEAN_ENV[@]}" "$DOTNET" publish tools/FeedSigner -c Release -o "$WORK/out" --artifacts-path "$WORK/artifacts" \
    -p:RestoreLockedMode=true -p:RestoreConfigFile="$WORK/src/linux/tools/FeedSigner/nuget.config" \
    --disable-build-servers -nologo -v:quiet || fail "FeedSigner did not build (it needs nuget.org, and the package in packages.lock.json)"
)

# A subshell, so that the key and the switched-off trace (it prints assignments) end with it.
sign() (
  { set +x; } 2>/dev/null
  rc=0
  key="$(security find-generic-password -s "$KEYCHAIN_SERVICE" -a "$KEYCHAIN_ACCOUNT" -w)" || rc=$?
  [[ $rc -ne 44 ]] || fail "no Keychain item $KEYCHAIN_SERVICE (account $KEYCHAIN_ACCOUNT)"
  [[ $rc -eq 0 && -n $key ]] || fail "could not read $KEYCHAIN_SERVICE from the Keychain (security exited with $rc): access denied, or the Keychain is locked"
  # Through a pipe: env NAME=value would show the key in argv. The inner bash becomes FeedSigner.
  # shellcheck disable=SC2016 # expanded by the inner bash
  printf '%s\n' "$key" | "${CLEAN_ENV[@]}" /bin/bash -c \
    'IFS= read -r FLYPAD_LINUX_UPDATE_KEY && export FLYPAD_LINUX_UPDATE_KEY && exec "$@" </dev/null' \
    bash "$DOTNET" "$WORK/out/FeedSigner.dll" sign "$FEED" || fail "FeedSigner could not sign $FEED"
)

# HEAD's ProductionPublicKey: 44 characters of base64, else the updater is off and a signature is useless.
read_public_key() {
  PUBLIC_KEY="$(git -C "$REPO_ROOT" show "$COMMIT:$UPDATE_FEED" |
    sed -n 's/.* ProductionPublicKey = "\([A-Za-z0-9+/]\{43\}=\)";$/\1/p')" || fail "can't read $UPDATE_FEED of $COMMIT"
  [[ ${#PUBLIC_KEY} -eq 44 ]] || fail "no ProductionPublicKey in $UPDATE_FEED"
}

# Makes the key pair: the seed goes from FeedSigner's stdout into the Keychain through the stdin of `security -i`
# (printf is a builtin: the seed is in no argv), never to the terminal or a file. Only the public key is printed.
# A subshell, so that the seed and the switched-off trace end with it.
keygen() (
  { set +x; } 2>/dev/null
  rc=0
  security find-generic-password -s "$KEYCHAIN_SERVICE" -a "$KEYCHAIN_ACCOUNT" >/dev/null 2>&1 || rc=$?
  [[ $rc -ne 0 ]] || fail "the Keychain item $KEYCHAIN_SERVICE (account $KEYCHAIN_ACCOUNT) already exists: not replaced"
  pub_file="$WORK/public-key"
  "${CLEAN_ENV[@]}" "$DOTNET" "$WORK/out/FeedSigner.dll" keygen --pub-out "$pub_file" |
    {
      IFS= read -r seed || exit 1
      printf 'add-generic-password -s "%s" -a "%s" -w "%s"\n' "$KEYCHAIN_SERVICE" "$KEYCHAIN_ACCOUNT" "$seed" |
        security -i >/dev/null 2>&1
    } || fail "could not make the key or put it into the Keychain"
  security find-generic-password -s "$KEYCHAIN_SERVICE" -a "$KEYCHAIN_ACCOUNT" >/dev/null 2>&1 ||
    fail "the Keychain item was not created"
  echo "public key (for UpdateFeed.ProductionPublicKey): $(cat "$pub_file")"
)

# verify <public key>: CryptoKit, because macOS's own openssl (LibreSSL) has no Ed25519.
verify() {
  xcrun swift - "$1" "$FEED" "$SIG" <<'SWIFT'
import CryptoKit
import Foundation

let args = CommandLine.arguments
let key = try Curve25519.Signing.PublicKey(rawRepresentation: Data(base64Encoded: args[1]) ?? Data())
let feed = try Data(contentsOf: URL(fileURLWithPath: args[2]))
let text = try String(contentsOfFile: args[3], encoding: .utf8).trimmingCharacters(in: .newlines)
exit(key.isValidSignature(Data(base64Encoded: text) ?? Data(), for: feed) ? 0 : 1)
SWIFT
}

MODE=sign
[[ $# -ne 1 || $1 != --preflight ]] || MODE=preflight
[[ $# -ne 1 || $1 != keygen ]] || MODE=keygen
[[ $# -eq 1 && -n $1 && ($1 != -* || $MODE == preflight) ]] ||
  { echo "usage: sign-feed.sh <feed.json> | --preflight | keygen" >&2; exit 2; }
FEED="$1"
SIG="$FEED.sig"
[[ $(uname -s) == Darwin ]] || fail "macOS only: the key is in the login Keychain"

if [[ $MODE == sign ]]; then
  rm -f "$SIG"
  [[ -f $FEED && -r $FEED ]] || fail "can't read $FEED"
fi
DIRTY="$(git -C "$REPO_ROOT" status --porcelain --untracked-files=normal -- \
  ':!linux/update-feed.json' ':!linux/update-feed.json.sig')" || fail "git status failed in $REPO_ROOT"
[[ -z $DIRTY ]] || fail "the checkout has uncommitted or untracked files (commit, stash or remove them):
$DIRTY"
COMMIT="$(git -C "$REPO_ROOT" rev-parse --verify 'HEAD^{commit}')" || fail "no HEAD commit in $REPO_ROOT"

# Not the caller's TMPDIR, which could be on another disk.
WORK="$(mktemp -d "$(getconf DARWIN_USER_TEMP_DIR)sign-feed.XXXXXX")"
VERIFIED="" # a preflight and keygen have no .sig to delete
[[ $MODE == sign ]] || VERIFIED=1
trap 'rm -rf "$WORK"; [[ -n $VERIFIED ]] || rm -f "$SIG"' EXIT
# A trapped signal waits for the running command, which could otherwise write into $WORK after it is deleted.
trap 'exit 1' HUP INT TERM
mkdir "$WORK/tmp" "$WORK/home"
# A new home is a first run for the CLI: without the development certificate it would put into the Keychain.
CLEAN_ENV=(/usr/bin/env -i "HOME=$WORK/home" "DOTNET_CLI_HOME=$WORK/home" "NUGET_PACKAGES=$WORK/packages"
  "TMPDIR=$WORK/tmp" PATH=/usr/bin:/bin:/usr/sbin:/sbin MSBUILDDISABLENODEREUSE=1 DOTNET_NOLOGO=1
  DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false)

export_source
build_signer
case $MODE in
  keygen)
    keygen
    exit
    ;;
  preflight)
    "${CLEAN_ENV[@]}" "$DOTNET" "$WORK/out/FeedSigner.dll" --help >/dev/null 2>&1 || fail "FeedSigner does not start"
    # No -w or -g: only the item's attributes are printed (to /dev/null), never its value, so no access prompt.
    security find-generic-password -s "$KEYCHAIN_SERVICE" -a "$KEYCHAIN_ACCOUNT" >/dev/null 2>&1 ||
      fail "no Keychain item $KEYCHAIN_SERVICE (account $KEYCHAIN_ACCOUNT)"
    read_public_key
    echo "preflight OK: FeedSigner builds and starts, the Keychain item exists, ProductionPublicKey is set"
    exit
    ;;
esac
read_public_key
sign
verify "$PUBLIC_KEY" || fail "the signature does not verify with ProductionPublicKey: not the production key, or the check could not run"
VERIFIED=1
echo "signed $SIG"
