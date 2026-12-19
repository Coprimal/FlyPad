#!/usr/bin/env bash
#
# ship.sh - End-to-end local release, macOS + Windows + Linux in one GitHub Release: Linux build
#           started in the Linux build VMs -> Windows build in the Windows VM -> macOS build -> sign
#           -> notarize -> GitHub Release (draft, macOS + Windows assets, then Latest) -> appcast ->
#           Homebrew cask -> Linux packages attached + signed feed committed (last).
#
# Run this AFTER the version-bump commit (scripts/bump-version.sh + CHANGELOG.md) is pushed
# to main. It chains scripts/build-and-notarize.sh, scripts/publish-release.sh,
# scripts/publish-appcast.sh and scripts/publish-cask.sh with no interactive prompts. Before building it requires: branch
# main, HEAD == origin/main (only pushed commits ship), gh authenticated, a public GH_REPO (Sparkle
# and Homebrew download the release assets anonymously), a clean tree of tracked files, a non-empty
# `## [X.Y.Z]` section in CHANGELOG.md, windows/CHANGELOG.md and (without --no-linux) linux/CHANGELOG.md, <Version> in
# windows/Directory.Build.props equal to MARKETING_VERSION, no existing tag vX.Y.Z (the bump
# check), and a committed editor
# bundle (App/EditorWeb) that a fresh `npm ci && npm run build` in editor/ reproduces exactly.
#
# Prereqs (one-time - docs/RELEASING.md section 0, details in each script's header):
#   - "Developer ID Application" cert of team TEAM_ID in the login Keychain
#   - TEAM_ID (default 86H6CNLN4C, or export TEAM_ID=<id>)
#   - notarytool credential profile (default "apple-notary")
#   - Sparkle EdDSA key (generate_keys --account FlyPad) + SUPublicEDKey in App/Info.plist
#   - Xcode 27+ selected and xcodegen installed
#   - gh CLI authenticated, origin = github.com/<GH_REPO> (default Coprimal/FlyPad)
#   - push rights on the Homebrew tap Coprimal/homebrew-tap (TAP_REPO), for scripts/publish-cask.sh
#   - GH_REPO public (making it public is the owner's decision - docs/RELEASING.md section 0)
#   - Node and npm, for the editor bundle check
#   - the Windows VM free (windows/scripts/vm-release.sh): when it is busy this exits 75 before
#     anything is built or published; re-run later
#   - the Linux leg ready (scripts/linux-leg.sh preflight: the feed key and the apt key in the Keychain, the
#     Cloudflare CLI, the live apt repo) and the Linux lock free (exit 75 otherwise, before anything is built),
#     or --no-linux
#
# Linux: scripts/linux-leg.sh start builds the packages in the Linux build VMs in the background, before the Windows
# and macOS builds. The last step, scripts/linux-leg.sh finish, attaches them to the published release, publishes the
# .debs to apt and commits + pushes the signed feed; it comes after the appcast and the cask because
# publish-appcast.sh refuses unless HEAD == origin/main. It never touches appcast.xml. When anything fails before
# the tag exists, the Linux build is ended and its lock released. With --no-linux the release has no Linux
# packages: every Linux step and check is skipped, and release/linux/vX.Y.Z.no-linux (gitignored) says so.
#
# Usage:
#   scripts/ship.sh [--no-linux]
#   NOTARY_PROFILE=my-profile scripts/ship.sh
#   ARCHS=arm64 GH_REPO=owner/repo scripts/ship.sh
#
set -euo pipefail

no_linux=""
for arg in "$@"; do
  case "$arg" in
    --no-linux) no_linux=1 ;;
    *) echo "usage: scripts/ship.sh [--no-linux]" >&2; exit 64 ;;
  esac
done

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

GH_REPO="${GH_REPO:-Coprimal/FlyPad}"
export GH_REPO

BRANCH="$(git rev-parse --abbrev-ref HEAD)"
[[ "$BRANCH" == "main" ]] \
  || { echo "error: releases ship from 'main' (you are on '$BRANCH')." >&2; exit 1; }

# Only what is already on origin/main ships: the release commit is pushed before this runs.
git fetch -q origin main || { echo "error: git fetch origin main failed" >&2; exit 1; }
if [[ "$(git rev-parse HEAD)" != "$(git rev-parse origin/main)" ]]; then
  echo "error: HEAD ($(git rev-parse --short HEAD)) is not origin/main ($(git rev-parse --short origin/main))." >&2
  echo "       push the release commit (or fast-forward to origin/main), then re-run." >&2
  exit 1
fi

gh auth status >/dev/null 2>&1 || { echo "error: gh is not authenticated - run 'gh auth login'." >&2; exit 1; }

# A private repo's release assets need a token: Sparkle and Homebrew could never download them.
VISIBILITY="$(gh repo view "$GH_REPO" --json visibility -q .visibility 2>/dev/null || true)"
[[ "$VISIBILITY" == "PUBLIC" ]] \
  || { echo "error: $GH_REPO is '${VISIBILITY:-unknown}', not PUBLIC - make it public (docs/RELEASING.md section 0), then re-run." >&2; exit 1; }

# The last step (publish-cask.sh) commits to the tap: check push rights now, not after the release is public.
TAP_REPO="${TAP_REPO:-${GH_REPO%%/*}/homebrew-tap}"
export TAP_REPO
[[ "$(gh api "repos/$TAP_REPO" --jq .permissions.push 2>/dev/null)" == "true" ]] \
  || { echo "error: gh has no push rights on the Homebrew tap $TAP_REPO (set TAP_REPO, or use an account that can push)." >&2; exit 1; }

# Tracked files only: untracked files are ignored.
if [[ -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "error: commit or discard changes to tracked files before building a release" >&2
  exit 1
fi
release_sha="$(git rev-parse HEAD)"

# Version from the committed project.yml (tree is clean, so HEAD == working copy).
VERSION="$(git show HEAD:project.yml \
  | sed -nE 's/^[[:space:]]*MARKETING_VERSION:[[:space:]]*"?([0-9]+\.[0-9]+\.[0-9]+)"?.*/\1/p' \
  | head -1)"
[[ -n "$VERSION" ]] || { echo "error: no MARKETING_VERSION found in project.yml" >&2; exit 1; }

# publish-release.sh needs the release notes: check now, not after a notarization. Same
# extraction as publish-release.sh: the lines between `## [X.Y.Z]` and the next `## ` header.
NOTES_BODY="$(awk -v ver="$VERSION" '
  BEGIN { gsub(/\./, "\\.", ver) }
  capture && /^## / { exit }
  $0 ~ ("^## \\[" ver "\\]") { capture=1; next }
  capture { print }
' CHANGELOG.md 2>/dev/null || true)"
[[ -n "$(printf '%s' "$NOTES_BODY" | tr -d '[:space:]')" ]] \
  || { echo "error: no '## [$VERSION]' section with content in CHANGELOG.md - add the release notes first." >&2; exit 1; }

# Windows: the single version source must equal MARKETING_VERSION, and its changelog needs the
# release notes too (publish-release.sh --windows reads both).
WIN_VERSION="$(git show HEAD:windows/Directory.Build.props 2>/dev/null \
  | sed -nE 's/^[[:space:]]*<Version>([0-9]+\.[0-9]+\.[0-9]+)<\/Version>.*/\1/p' | head -1)"
[[ "$WIN_VERSION" == "$VERSION" ]] \
  || { echo "error: <Version> in windows/Directory.Build.props is '${WIN_VERSION:-missing}', expected $VERSION (scripts/bump-version.sh $VERSION)." >&2; exit 1; }
WIN_NOTES_BODY="$(awk -v ver="$VERSION" '
  BEGIN { gsub(/\./, "\\.", ver) }
  capture && /^## / { exit }
  $0 ~ ("^## \\[" ver "\\]") { capture=1; next }
  capture { print }
' windows/CHANGELOG.md 2>/dev/null || true)"
[[ -n "$(printf '%s' "$WIN_NOTES_BODY" | tr -d '[:space:]')" ]] \
  || { echo "error: no '## [$VERSION]' section with content in windows/CHANGELOG.md - add the Windows release notes first." >&2; exit 1; }

# Linux: its changelog needs the release notes too (publish-release.sh --linux reads it). Skipped with --no-linux.
if [[ -z "$no_linux" ]]; then
  LINUX_NOTES_BODY="$(awk -v ver="$VERSION" '
    BEGIN { gsub(/\./, "\\.", ver) }
    capture && /^## / { exit }
    $0 ~ ("^## \\[" ver "\\]") { capture=1; next }
    capture { print }
  ' linux/CHANGELOG.md 2>/dev/null || true)"
  [[ -n "$(printf '%s' "$LINUX_NOTES_BODY" | tr -d '[:space:]')" ]] \
    || { echo "error: no '## [$VERSION]' section with content in linux/CHANGELOG.md - add the Linux release notes first (or pass --no-linux)." >&2; exit 1; }
fi

# Bump check - refuse before building: a re-run must never overwrite release/export/ or spend
# a notarization on a version that is already tagged.
TAG="v$VERSION"
if git rev-parse -q --verify "refs/tags/$TAG" >/dev/null \
   || git ls-remote --exit-code --tags origin "refs/tags/$TAG" >/dev/null 2>&1; then
  echo "error: tag $TAG already exists - bump the version (scripts/bump-version.sh), or delete the tag" >&2
  echo "       if that release failed half-way (git push origin :refs/tags/$TAG && git tag -d $TAG)." >&2
  exit 1
fi

# The app ships the committed App/EditorWeb bundle (Xcode never runs npm): it must be exactly what
# editor/ builds from its locked sources. Runs after the clean-tree check, so any change below comes
# from the rebuild.
command -v npm >/dev/null || { echo "error: npm not found - install Node (CONTRIBUTING.md)" >&2; exit 1; }
echo "==> Rebuilding the editor bundle (editor/: npm ci && npm run build)"
( cd editor && npm ci && npm run build ) \
  || { echo "error: the editor bundle build failed (cd editor && npm ci && npm run build)" >&2; exit 1; }
if [[ -n "$(git status --porcelain -- App/EditorWeb)" ]]; then
  git status --short -- App/EditorWeb >&2
  echo "error: the committed editor bundle (App/EditorWeb) does not match editor/'s sources." >&2
  echo "       commit the rebuilt bundle (then push and re-run), or discard it: git checkout -- App/EditorWeb" >&2
  exit 1
fi

ZIP="release/export/FlyPad-$VERSION.zip"
WIN_DIR="release/windows/$VERSION"
WIN_VM="windows/scripts/vm-release.sh"

echo "========================================"
echo "  Shipping FlyPad v$VERSION"
echo "========================================"
echo

# The one EXIT handler: before the tag exists the Linux build is ended and its lock released; once the tag exists its
# packages are kept (finish waits for them, no attach) for a later `linux/scripts/release.sh --attach`.
linux_pending=0
on_exit() {
  local rc=$?
  trap : HUP INT TERM
  if [[ "$linux_pending" == 1 ]]; then
    echo >&2
    if git rev-parse -q --verify "refs/tags/$TAG" >/dev/null; then
      echo "==> $TAG exists: waiting for its Linux packages, to keep them (Ctrl-C leaves the build running)" >&2
      if scripts/linux-leg.sh finish "$TAG" "$release_sha" --no-attach >&2; then
        echo "       once $TAG is published, attach them: linux/scripts/release.sh --attach $TAG --yes" >&2
      fi
    else
      scripts/linux-leg.sh abort "$TAG" >&2 \
        || echo "warning: Linux cleanup failed: run scripts/linux-leg.sh abort $TAG" >&2
    fi
  fi
  exit "$rc"
}
trap on_exit EXIT
# Without these, a signal would exit with status 0 in the handler.
trap 'exit 130' INT
trap 'exit 143' HUP TERM

# Linux first (it builds longest, in the background): when it cannot start, nothing else was built yet.
# Exit 75 = another session holds the Linux lock, 76 = a Linux VM runs without it.
NO_LINUX_MARKER="release/linux/$TAG.no-linux"
if [[ -n "$no_linux" ]]; then
  mkdir -p release/linux
  echo "$(date '+%Y-%m-%d') shipped with scripts/ship.sh --no-linux" >"$NO_LINUX_MARKER"
  echo "==> Linux: skipped (--no-linux)"
else
  echo "==> Linux: preflight"
  scripts/linux-leg.sh preflight "$TAG" || {
    rc=$?
    echo "error: the Linux leg is not ready (see above): nothing was built, tagged or published." >&2
    echo "       fix it and re-run, or pass --no-linux (exit $rc)" >&2
    exit "$rc"
  }
  # Pending before it starts: a signal just as it ends must not leave the build and the lock behind. Not after a
  # failure: start then left nothing.
  linux_pending=1
  scripts/linux-leg.sh start "$TAG" "$release_sha" || {
    rc=$?
    linux_pending=0
    echo "error: the Linux leg did not start (see above): nothing was built, tagged or published." >&2
    echo "       fix it and re-run, or pass --no-linux" >&2
    exit "$rc"
  }
  rm -f "$NO_LINUX_MARKER" # from an earlier attempt at this version
fi

# Step 1 - Windows first, in the Windows VM, from the release commit (git archive of the sha: no
# tag is needed). Skipped when release/windows/X.Y.Z already passes `check` for this sha. Exit 75 =
# VM busy: nothing was built or published, so just re-run later.
echo "==> Step 1/6: Windows build (Windows VM)"
if "$WIN_VM" check "$VERSION" --sha "$release_sha" "$WIN_DIR" >/dev/null 2>&1; then
  echo "    $WIN_DIR already holds the Windows build of $release_sha"
else
  if [[ -e "$WIN_DIR" ]]; then
    stale="$WIN_DIR.stale-$(date +%Y%m%d-%H%M%S)"
    echo "    $WIN_DIR is not a build of $release_sha: moved to $stale (kept, not deleted)"
    mv "$WIN_DIR" "$stale"
  fi
  win_rc=0
  "$WIN_VM" build "$TAG" --sha "$release_sha" || win_rc=$?
  if [[ "$win_rc" == 75 ]]; then
    echo "error: Windows VM busy - nothing was built or published, re-run later." >&2
    exit 75
  fi
  [[ "$win_rc" == 0 ]] || { echo "error: the Windows build failed (exit $win_rc); nothing was published." >&2; exit 1; }
  "$WIN_VM" check "$VERSION" --sha "$release_sha" "$WIN_DIR" \
    || { echo "error: the Windows build of $VERSION failed its check; nothing was published." >&2; exit 1; }
fi

# Step 2 - Build, sign, notarize, DMG (Keychain prompt -> Always Allow)
echo "==> Step 2/6: macOS build + notarize"
scripts/build-and-notarize.sh

if [[ "$(git rev-parse HEAD)" != "$release_sha" || -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "error: source changed during build; release was not published" >&2
  exit 1
fi

# Step 3 - Tag + draft GitHub Release (zip, DMG and the Windows packages uploaded), then Latest
echo "==> Step 3/6: tag + GitHub Release"
publish_args=(--yes --windows "$WIN_DIR")
[[ -n "$no_linux" ]] || publish_args+=(--linux)
scripts/publish-release.sh "${publish_args[@]}" "$ZIP"

# Step 4 - Generate + commit + push the appcast
echo "==> Step 4/6: appcast"
scripts/publish-appcast.sh "$ZIP"

# Step 5 - Homebrew cask in the tap (re-runnable on its own if it fails)
echo "==> Step 5/6: Homebrew cask"
scripts/publish-cask.sh "$VERSION" \
  || { echo "error: the release and appcast are out, but the cask was not updated." >&2
       echo "       fix the cause, then run: scripts/publish-cask.sh $VERSION" >&2
       [[ -n "$no_linux" ]] || echo "       and attach Linux: linux/scripts/release.sh --attach $TAG --yes" >&2
       exit 1; }

# Step 6 - Finish the Linux leg, the very last step: publish-appcast.sh needs HEAD == origin/main and finish commits and
# pushes the signed feed. Waits for the packages, attaches them to the release, publishes apt, releases the lock.
linux_rc=0
if [[ -n "$no_linux" ]]; then
  echo "==> Step 6/6: Linux (skipped: --no-linux)"
  linux_line="Linux: skipped (--no-linux)"
else
  echo "==> Step 6/6: Linux (packages from the Linux build VMs + signed feed)"
  leg_out="$(mktemp)"
  scripts/linux-leg.sh finish "$TAG" "$release_sha" | tee "$leg_out" || linux_rc=$?
  # 0, 1 and 2: the build has ended and finish released the lock. Any other code: on_exit does it.
  case "$linux_rc" in 0|1|2) linux_pending=0 ;; esac
  if [[ "$linux_rc" == 0 ]]; then
    linux_line="$(grep '^Linux: ' "$leg_out" | tail -n 1 || true)"
  else
    linux_line="Linux: not attached (see the error above)"
  fi
  rm -f "$leg_out"
fi

echo
if [[ "$linux_rc" != 0 ]]; then
  echo "error: the Linux step failed: the release, appcast and cask are done; $linux_line" >&2
  if [[ "$linux_rc" == 1 ]]; then
    echo "       build and attach: scripts/linux-leg.sh start $TAG $TAG && scripts/linux-leg.sh finish $TAG $TAG" >&2
    echo "       or leave Linux to the next version: echo \"\$(date +%F) <reason>\" >$NO_LINUX_MARKER" >&2
  else
    echo "       finish Linux by re-running: linux/scripts/release.sh --attach $TAG --yes" >&2
  fi
  exit 1
fi

echo "========================================"
echo "  FlyPad v$VERSION shipped!"
echo "  GitHub : https://github.com/$GH_REPO/releases/tag/v$VERSION"
echo "  Windows: $(find "$WIN_DIR" -maxdepth 1 -type f ! -name built-from.txt -exec basename {} \; | sort | tr '\n' ' ')"
echo "  $linux_line"
echo "  Appcast: https://flypad.coprimal.dev/appcast.xml (after the pages.yml run)"
echo "  Brew   : brew install --cask coprimal/tap/flypad"
echo "========================================"
