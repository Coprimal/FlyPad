#!/usr/bin/env bash
#
# publish-cask.sh - Write the FlyPad Homebrew cask to the Coprimal tap.
#
# Users install with `brew install --cask coprimal/tap/flypad`. The tap is the GitHub repo
# Coprimal/homebrew-tap, shared by every Coprimal app (one Casks/<token>.rb each); this script
# owns Casks/flypad.rb only. It renders the whole cask from the heredoc below, with the sha256
# that GitHub reports for the release's FlyPad-X.Y.Z.dmg asset (so it always matches what
# brew downloads, and no local file is needed), then commits it to the tap through the GitHub
# contents API ("flypad X.Y.Z"). Nothing is cloned and nothing in this repo changes.
#
# Re-runnable: when the tap already holds the same cask it does nothing. scripts/ship.sh runs it as its last step;
# if that step fails, the release is already out, so fix the cause and re-run only this script
# with the version.
#
# Prereqs:
#   - gh CLI authenticated, with push rights on <TAP_REPO> (default <GH_REPO owner>/homebrew-tap)
#   - the GitHub Release vX.Y.Z of <GH_REPO> (default Coprimal/FlyPad) holds FlyPad-X.Y.Z.dmg
#
# Usage:
#   scripts/publish-cask.sh                  # version = MARKETING_VERSION in HEAD:project.yml
#   scripts/publish-cask.sh 1.2.3
#   scripts/publish-cask.sh --print [1.2.3]  # print the cask only, write nothing
#   GH_REPO=owner/repo TAP_REPO=owner/homebrew-tap scripts/publish-cask.sh
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
GH_REPO="${GH_REPO:-Coprimal/FlyPad}"
# The tap of the release repo's owner: a fork release (GH_REPO=me/FlyPad) never writes to Coprimal's tap.
TAP_REPO="${TAP_REPO:-${GH_REPO%%/*}/homebrew-tap}"
CASK_PATH="Casks/flypad.rb"

PRINT=false
VERSION=""
for arg in "$@"; do
  case "$arg" in
    --print) PRINT=true ;;
    -*) echo "usage: scripts/publish-cask.sh [--print] [X.Y.Z]" >&2; exit 1 ;;
    *) VERSION="$arg" ;;
  esac
done

cd "$REPO_ROOT"
command -v gh >/dev/null || { echo "error: gh CLI not installed (https://cli.github.com)" >&2; exit 1; }

if [[ -z "$VERSION" ]]; then
  VERSION="$(git show HEAD:project.yml \
    | sed -nE 's/^[[:space:]]*MARKETING_VERSION[[:space:]]*[:=][[:space:]]*"?([0-9]+\.[0-9]+\.[0-9]+)"?.*/\1/p' \
    | head -1)"
fi
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] \
  || { echo "error: version must be X.Y.Z (got '${VERSION:-}')" >&2; exit 1; }

# sha256 of the asset, as GitHub computed it on upload ("sha256:<hex>").
ASSET_NAME="FlyPad-$VERSION.dmg"
DIGEST="$(gh api "repos/$GH_REPO/releases/tags/v$VERSION" \
  --jq ".assets[] | select(.name == \"$ASSET_NAME\") | .digest")" \
  || { echo "error: no GitHub Release v$VERSION in $GH_REPO" >&2; exit 1; }
SHA256="${DIGEST#sha256:}"
[[ "$SHA256" =~ ^[0-9a-f]{64}$ ]] \
  || { echo "error: release v$VERSION has no $ASSET_NAME asset with a sha256 digest (got '${DIGEST:-}')" >&2; exit 1; }

# Release builds are universal (Apple silicon and Intel) and need macOS 15 (project.yml). Quitting FlyPad
# normally saves pending edits first, hence uninstall quit.
# auto_updates: the app updates itself. zap lists only what the release app writes.
CASK="$(cat <<EOF
cask "flypad" do
  version "$VERSION"
  sha256 "$SHA256"

  url "https://github.com/$GH_REPO/releases/download/v#{version}/FlyPad-#{version}.dmg"
  name "FlyPad"
  desc "Floating scratchpad for code and Markdown"
  homepage "https://github.com/Coprimal/FlyPad"

  livecheck do
    url "https://flypad.coprimal.dev/appcast.xml"
    strategy :sparkle, &:short_version
  end

  auto_updates true
  depends_on macos: :sequoia

  app "FlyPad.app"

  uninstall quit: "com.math2it.flypad"

  zap trash: [
    "~/Library/Application Support/FlyPad",
    "~/Library/Caches/com.math2it.flypad",
    "~/Library/HTTPStorages/com.math2it.flypad",
    "~/Library/Preferences/com.math2it.flypad.plist",
    "~/Library/Saved Application State/com.math2it.flypad.savedState",
  ]
end
EOF
)"

if $PRINT; then
  printf '%s\n' "$CASK"
  exit 0
fi

# Current file in the tap: its blob sha (needed to update it) and content, or none yet.
CUR_SHA=""
CUR_CONTENT=""
if CUR_SHA="$(gh api "repos/$TAP_REPO/contents/$CASK_PATH" --jq '.sha' 2>/dev/null)"; then
  CUR_CONTENT="$(gh api "repos/$TAP_REPO/contents/$CASK_PATH" --jq '.content' | base64 -D)"
else
  CUR_SHA=""
  gh api "repos/$TAP_REPO" >/dev/null 2>&1 \
    || { echo "error: tap repo $TAP_REPO not found (or gh has no access)" >&2; exit 1; }
fi

if [[ "$CUR_CONTENT" == "$CASK" ]]; then
  echo "Cask already up to date: $TAP_REPO/$CASK_PATH is flypad $VERSION."
  exit 0
fi

echo "==> Writing $TAP_REPO/$CASK_PATH (flypad $VERSION)"
args=(-X PUT "repos/$TAP_REPO/contents/$CASK_PATH"
  -f "message=flypad $VERSION"
  -f "content=$(printf '%s\n' "$CASK" | base64 | tr -d '\n')")
[[ -n "$CUR_SHA" ]] && args+=(-f "sha=$CUR_SHA")
gh api "${args[@]}" --jq '.commit.html_url'

echo
echo "Done. brew install --cask coprimal/tap/flypad now installs $VERSION."
echo "  Check: brew update && brew info --cask coprimal/tap/flypad"
