#!/usr/bin/env bash
#
# publish-appcast.sh - Generate + commit + push the Sparkle appcast (docs/RELEASING.md section 2).
#
# Finds Sparkle's generate_appcast in DerivedData, runs it over a FRESH
# release/appcast-archives/ that holds only the new zip plus a copy of the repo-root
# appcast.xml (so older items keep their original download URLs, and the history
# survives a deleted release/ folder), copies the result back to the repo root,
# commits it as "chore(release): appcast vX.Y.Z", and pushes to main. That push triggers
# .github/workflows/pages.yml, which serves it at https://flypad.coprimal.dev/appcast.xml
# (SUFeedURL). The root appcast.xml on main stays the source.
# It requires branch main and HEAD == origin/main, so the push carries the appcast commit only.
#
# The zip must already be notarized + stapled (build-and-notarize.sh; checked by
# scripts/check-release-zip.sh) and the GitHub
# Release must exist (publish-release.sh), since the appcast points at its asset URL.
#
# Prereqs (one-time - docs/RELEASING.md section 0):
#   - Sparkle EdDSA key in the login Keychain under the account "FlyPad"
#     (generate_keys --account FlyPad); click "Always Allow" on the Keychain prompt
#   - one build of the project, so DerivedData holds the Sparkle tools
#
# Usage:
#   scripts/publish-appcast.sh release/export/FlyPad-1.0.0.zip
#   GH_REPO=owner/repo scripts/publish-appcast.sh <zip>   # another GitHub repo
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
GH_REPO="${GH_REPO:-Coprimal/FlyPad}"
ARCHIVES="release/appcast-archives"

ZIP="${1:-}"
[[ -n "$ZIP" ]] || { echo "usage: scripts/publish-appcast.sh <notarized-zip>" >&2; exit 1; }
# Resolve the zip before cd so a path relative to the caller's directory still works.
[[ -f "$ZIP" ]] || { echo "error: zip not found: $ZIP" >&2; exit 1; }
ZIP="$(cd "$(dirname "$ZIP")" && pwd)/$(basename "$ZIP")"

cd "$REPO_ROOT"

# Version from the zip name (FlyPad-X.Y.Z.zip), else from the committed project.yml.
VERSION="$(basename "$ZIP" .zip | grep -oE '[0-9]+\.[0-9]+\.[0-9]+' | head -1 || true)"
if [[ -z "$VERSION" ]]; then
  VERSION="$(git show HEAD:project.yml \
    | sed -nE 's/^[[:space:]]*MARKETING_VERSION:[[:space:]]*"?([0-9]+\.[0-9]+\.[0-9]+)"?.*/\1/p' \
    | head -1)"
fi
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] \
  || { echo "error: cannot derive an X.Y.Z version from $ZIP or HEAD:project.yml (got '${VERSION:-}')" >&2; exit 1; }
# generate_appcast EdDSA-signs whatever zip it gets: it must be the notarized + stapled build.
"$REPO_ROOT/scripts/check-release-zip.sh" "$ZIP" "$VERSION"

# Commit + `git push origin main` below: make sure the commit lands on main.
BRANCH="$(git rev-parse --abbrev-ref HEAD)"
[[ "$BRANCH" == "main" ]] \
  || { echo "error: the appcast must be committed on 'main' (you are on '$BRANCH')." >&2; exit 1; }

# The push below must carry the appcast commit only: HEAD must already be origin/main.
git fetch -q origin main || { echo "error: git fetch origin main failed" >&2; exit 1; }
if [[ "$(git rev-parse HEAD)" != "$(git rev-parse origin/main)" ]]; then
  echo "error: HEAD ($(git rev-parse --short HEAD)) is not origin/main ($(git rev-parse --short origin/main))." >&2
  echo "       push (or drop) the unpushed commits, or fast-forward to origin/main, then re-run." >&2
  exit 1
fi

# generate_appcast ships inside the Sparkle SPM binary artifact.
G="$(find ~/Library/Developer/Xcode/DerivedData/FlyPad-*/SourcePackages/artifacts \
  -name generate_appcast -type f 2>/dev/null | head -1 || true)"
[[ -n "$G" ]] || {
  echo "error: generate_appcast not found in DerivedData." >&2
  echo "       Build the project first (Xcode, or scripts/build-and-notarize.sh)." >&2
  exit 1
}

echo "==> Generating appcast for v$VERSION"
echo "    generate_appcast: $G"

rm -rf "$ARCHIVES"
mkdir -p "$ARCHIVES"
# Zip only - no .md notes file (keeps the in-app update prompt compact; full release
# notes live on GitHub via --full-release-notes-url).
cp "$ZIP" "$ARCHIVES/"
[[ -f appcast.xml ]] && cp appcast.xml "$ARCHIVES/"
# --maximum-deltas 0: deltas would be listed in the appcast but never uploaded.
# --maximum-versions 0: keep every item (the default prunes to the last 3 versions).
"$G" --account FlyPad \
  --maximum-deltas 0 \
  --maximum-versions 0 \
  --download-url-prefix "https://github.com/$GH_REPO/releases/download/v$VERSION/" \
  --full-release-notes-url "https://github.com/$GH_REPO/releases" \
  "$ARCHIVES"
cp "$ARCHIVES/appcast.xml" appcast.xml

echo "==> Committing and pushing appcast.xml"
git add -- appcast.xml
git commit -m "chore(release): appcast v$VERSION" -- appcast.xml
git push origin main

echo
echo "Done. appcast.xml pushed to main (pages.yml deploys it to flypad.coprimal.dev)."
echo "  Verify: curl -fsSL https://flypad.coprimal.dev/appcast.xml | grep shortVersionString"
