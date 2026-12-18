#!/usr/bin/env bash
#
# ship.sh - End-to-end local release, macOS + Windows in one GitHub Release: Windows build in
#           the Windows VM -> macOS build -> sign -> notarize -> GitHub Release (draft, both
#           platforms' assets, then Latest) -> appcast -> Homebrew cask.
#
# Run this AFTER the version-bump commit (scripts/bump-version.sh + CHANGELOG.md) is pushed
# to main. It chains scripts/build-and-notarize.sh, scripts/publish-release.sh,
# scripts/publish-appcast.sh and scripts/publish-cask.sh with no interactive prompts. Before building it requires: branch
# main, HEAD == origin/main (only pushed commits ship), gh authenticated, a public GH_REPO (Sparkle
# and Homebrew download the release assets anonymously), a clean tree of tracked files, a non-empty
# `## [X.Y.Z]` section in CHANGELOG.md and windows/CHANGELOG.md, <Version> in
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
#
# Usage:
#   scripts/ship.sh
#   NOTARY_PROFILE=my-profile scripts/ship.sh
#   ARCHS=arm64 GH_REPO=owner/repo scripts/ship.sh
#
set -euo pipefail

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

# Step 1 - Windows first, in the Windows VM, from the release commit (git archive of the sha: no
# tag is needed). Skipped when release/windows/X.Y.Z already passes `check` for this sha. Exit 75 =
# VM busy: nothing was built or published, so just re-run later.
echo "==> Step 1/5: Windows build (Windows VM)"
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
echo "==> Step 2/5: macOS build + notarize"
scripts/build-and-notarize.sh

if [[ "$(git rev-parse HEAD)" != "$release_sha" || -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "error: source changed during build; release was not published" >&2
  exit 1
fi

# Step 3 - Tag + draft GitHub Release (zip, DMG and the Windows packages uploaded), then Latest
echo "==> Step 3/5: tag + GitHub Release"
scripts/publish-release.sh --yes --windows "$WIN_DIR" "$ZIP"

# Step 4 - Generate + commit + push the appcast
echo "==> Step 4/5: appcast"
scripts/publish-appcast.sh "$ZIP"

# Step 5 - Homebrew cask in the tap (re-runnable on its own if it fails)
echo "==> Step 5/5: Homebrew cask"
scripts/publish-cask.sh "$VERSION" \
  || { echo "error: the release and appcast are out, but the cask was not updated." >&2
       echo "       fix the cause, then run: scripts/publish-cask.sh $VERSION" >&2; exit 1; }

echo
echo "========================================"
echo "  FlyPad v$VERSION shipped!"
echo "  GitHub : https://github.com/$GH_REPO/releases/tag/v$VERSION"
echo "  Windows: $(find "$WIN_DIR" -maxdepth 1 -type f ! -name built-from.txt -exec basename {} \; | sort | tr '\n' ' ')"
echo "  Appcast: https://flypad.coprimal.dev/appcast.xml (after the pages.yml run)"
echo "  Brew   : brew install --cask coprimal/tap/flypad"
echo "========================================"
