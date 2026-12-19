#!/usr/bin/env bash
#
# publish-release.sh - Tag + publish a FlyPad GitHub Release.
#
# Runs after scripts/build-and-notarize.sh, once the notarized + stapled .zip exists.
# Ties four things to ONE source of truth so they can never drift:
#   - version : MARKETING_VERSION in the COMMITTED project.yml at HEAD (= the app's
#               CFBundleShortVersionString, so the tag always matches the app)
#   - tag     : vX.Y.Z, created at HEAD and pushed
#   - notes   : the `## [X.Y.Z]` section of CHANGELOG.md, written to a sibling
#               FlyPad-X.Y.Z.md next to the zip and used as the release body
#   - release : `gh release create` with that tag, the zip asset, and the notes;
#               the sibling .dmg (manual-download asset) is uploaded when present
#
# --windows <dir> (the scripts/ship.sh flow) makes it the shared macOS + Windows release:
# it also needs the `## [X.Y.Z]` section of windows/CHANGELOG.md; the release body becomes
# `## macOS` + the macOS section, `## Windows` + the Windows section, then
# windows/scripts/install-notes.md (the Sparkle sibling file keeps the macOS section only).
# The release is created as a draft, the zip, the DMG and the 8 Windows assets of <dir> (the packages
# from windows/scripts/vm-release.sh) are uploaded, and only then it is published as Latest:
# Latest never lacks its Windows packages (a Velopack feed without its nupkg breaks updates),
# and a failed step leaves an unpublished draft, never a broken public release.
#
# --linux (the scripts/ship.sh flow, unless --no-linux) adds a `## Linux` section to the release body, from the
# `## [X.Y.Z]` section of linux/CHANGELOG.md (after the Windows install notes). It uploads nothing: the Linux packages
# are attached by scripts/linux-leg.sh finish (linux/scripts/release.sh --attach) once this release is published.
#
# This does NOT build/sign/notarize (build-and-notarize.sh) or commit anything. It only
# creates + pushes the tag and the GitHub Release. scripts/ship.sh runs the whole chain.
#
# Prereqs:
#   - gh CLI installed and authenticated (gh auth login)
#   - origin = github.com/<GH_REPO> (default Coprimal/FlyPad), release commit pushed to origin/main
#   - CHANGELOG.md at the repo root with a `## [X.Y.Z] - <date>` section for this version
#     (the scaffold ships one with a 0.1.0 section; fill in its date)
#
# Usage:
#   scripts/publish-release.sh                    # zip = release/export/FlyPad-<HEAD version>.zip
#   scripts/publish-release.sh release/export/FlyPad-1.0.0.zip
#   scripts/publish-release.sh --yes [<zip>]      # no prompt
#   scripts/publish-release.sh --windows release/windows/1.0.0 release/export/FlyPad-1.0.0.zip
#   scripts/publish-release.sh --yes --windows release/windows/1.0.0 --linux release/export/FlyPad-1.0.0.zip
#   GH_REPO=owner/repo scripts/publish-release.sh # another GitHub repo
#
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CHANGELOG="$REPO_ROOT/CHANGELOG.md"
WINDOWS_CHANGELOG="$REPO_ROOT/windows/CHANGELOG.md"
LINUX_CHANGELOG="$REPO_ROOT/linux/CHANGELOG.md"
INSTALL_NOTES="$REPO_ROOT/windows/scripts/install-notes.md"
USAGE="usage: scripts/publish-release.sh [--yes|-y] [--windows <dir>] [--linux] [<notarized-zip>]"
GH_REPO="${GH_REPO:-Coprimal/FlyPad}"

# The `## [X.Y.Z]` section of changelog $1 for version $2, without its heading: the lines
# between `## [X.Y.Z]` and the next `## ` header, leading and trailing blank lines trimmed
# in the END block (portable to BSD/macOS awk).
changelog_section() {
  awk -v ver="$2" '
    BEGIN { gsub(/\./, "\\.", ver) }         # escape dots so 1.0.0 is literal, not wildcard
    capture && /^## / { exit }                # stop at the next section (or a duplicate header)
    $0 ~ ("^## \\[" ver "\\]") { capture=1; next }
    capture { buf[n++]=$0 }
    END {
      start=0;   while (start < n   && buf[start] ~ /^[[:space:]]*$/) start++
      end=n-1;   while (end >= start && buf[end]  ~ /^[[:space:]]*$/) end--
      for (i = start; i <= end; i++) print buf[i]
    }
  ' "$1"
}

# --- 0. Args & tools -------------------------------------------------------
YES=false
ZIP=""
WINDOWS_DIR=""
LINUX=false
while [[ $# -gt 0 ]]; do
  case "$1" in
    --yes|-y) YES=true ;;
    --windows)
      [[ $# -ge 2 && -n "$2" ]] || { echo "$USAGE" >&2; exit 1; }
      WINDOWS_DIR="$2"; shift ;;
    --linux) LINUX=true ;;
    -*) echo "$USAGE" >&2; exit 1 ;;
    *) ZIP="$1" ;;
  esac
  shift
done

if [[ -n "$WINDOWS_DIR" ]]; then
  # Checked first, before the zip and before any network or git action.
  [[ -d "$WINDOWS_DIR" ]] || { echo "error: Windows packages folder not found: $WINDOWS_DIR" >&2; exit 1; }
  WINDOWS_DIR="$(cd "$WINDOWS_DIR" && pwd)"
  compgen -G "$WINDOWS_DIR/*" >/dev/null || { echo "error: $WINDOWS_DIR is empty" >&2; exit 1; }
  [[ -f "$WINDOWS_CHANGELOG" ]] || { echo "error: $WINDOWS_CHANGELOG not found" >&2; exit 1; }
  [[ -f "$INSTALL_NOTES" ]]     || { echo "error: $INSTALL_NOTES not found" >&2; exit 1; }
fi

if [[ "$LINUX" == true ]]; then
  [[ -f "$LINUX_CHANGELOG" ]] || { echo "error: $LINUX_CHANGELOG not found" >&2; exit 1; }
fi

if [[ -n "$ZIP" ]]; then
  # Resolve the zip before cd so a path relative to the caller's directory still works.
  [[ -f "$ZIP" ]] || { echo "error: zip not found: $ZIP" >&2; exit 1; }
  ZIP="$(cd "$(dirname "$ZIP")" && pwd)/$(basename "$ZIP")"
fi

cd "$REPO_ROOT"

[[ -f "$CHANGELOG" ]] \
  || { echo "error: $CHANGELOG not found - create it with a '## [X.Y.Z] - <date>' section per release" >&2; exit 1; }
command -v gh  >/dev/null || { echo "error: gh CLI not installed (https://cli.github.com)" >&2; exit 1; }
command -v git >/dev/null || { echo "error: git not installed" >&2; exit 1; }

# --- 1. Derive the version from the committed project.yml -------------------
# Read HEAD (the tag is created at HEAD), so an uncommitted bump yields a stale VERSION
# here and then trips the zip-name check below. Accepts quoted or bare values.
VERSION="$(git show HEAD:project.yml \
  | sed -nE 's/^[[:space:]]*MARKETING_VERSION:[[:space:]]*"?([0-9]+\.[0-9]+\.[0-9]+)"?.*/\1/p' \
  | sort -u)"
if [[ -z "$VERSION" ]]; then
  echo "error: no MARKETING_VERSION found in HEAD:project.yml" >&2; exit 1
fi
if [[ "$(printf '%s\n' "$VERSION" | wc -l | tr -d ' ')" != "1" ]]; then
  echo "error: MARKETING_VERSION is ambiguous in HEAD:project.yml:" >&2
  printf '  %s\n' $VERSION >&2
  exit 1
fi
TAG="v$VERSION"

# The 8 Windows assets (never built-from.txt): all must be in <dir> before anything is published.
WINDOWS_FILES=()
if [[ -n "$WINDOWS_DIR" ]]; then
  for arch in x64 arm64; do
    for name in "FlyPad-win-$arch-Setup.exe" "FlyPad-win-$arch-Portable.zip" \
                "FlyPad-$VERSION-win-$arch-full.nupkg" "releases.win-$arch.json"; do
      [[ -f "$WINDOWS_DIR/$name" ]] || { echo "error: $WINDOWS_DIR/$name not found (windows/scripts/vm-release.sh build)." >&2; exit 1; }
      WINDOWS_FILES+=("$WINDOWS_DIR/$name")
    done
  done
  # Built from the release commit (HEAD) and not a QA build: checked before anything is tagged or uploaded.
  "$REPO_ROOT/windows/scripts/vm-release.sh" check "$VERSION" --sha "$(git rev-parse HEAD)" "$WINDOWS_DIR" >/dev/null \
    || { echo "error: $WINDOWS_DIR is not a release build of HEAD (windows/scripts/vm-release.sh check says why)." >&2; exit 1; }
fi

if [[ -z "$ZIP" ]]; then
  ZIP="$REPO_ROOT/release/export/FlyPad-$VERSION.zip"
  [[ -f "$ZIP" ]] || { echo "error: zip not found: $ZIP (run scripts/build-and-notarize.sh first)" >&2; exit 1; }
fi

# --- 2. Zip filename must match the version --------------------------------
ZIP_BASE="$(basename "$ZIP")"
if [[ "$ZIP_BASE" != "FlyPad-$VERSION.zip" ]]; then
  echo "error: zip name \"$ZIP_BASE\" does not match \"FlyPad-$VERSION.zip\" (version from HEAD)." >&2
  echo "       did you forget to commit the version bump, or pass the wrong zip?" >&2
  exit 1
fi
# The zip must be the notarized + stapled build of this version (stops otherwise).
"$REPO_ROOT/scripts/check-release-zip.sh" "$ZIP" "$VERSION"

# --- 3. Extract the CHANGELOG section for this version ----------------------
NOTES_BODY="$(changelog_section "$CHANGELOG" "$VERSION")"
if [[ -z "$(printf '%s' "$NOTES_BODY" | tr -d '[:space:]')" ]]; then
  echo "error: no '## [$VERSION] - <date>' section with content found in CHANGELOG.md." >&2
  echo "       add the release notes for $VERSION before publishing." >&2
  exit 1
fi
if [[ -n "$WINDOWS_DIR" ]]; then
  WINDOWS_NOTES_BODY="$(changelog_section "$WINDOWS_CHANGELOG" "$VERSION")"
  if [[ -z "$(printf '%s' "$WINDOWS_NOTES_BODY" | tr -d '[:space:]')" ]]; then
    echo "error: no '## [$VERSION]' section with content found in windows/CHANGELOG.md." >&2
    echo "       add the Windows release notes for $VERSION before publishing." >&2
    exit 1
  fi
fi

if [[ "$LINUX" == true ]]; then
  LINUX_NOTES_BODY="$(changelog_section "$LINUX_CHANGELOG" "$VERSION")"
  if [[ -z "$(printf '%s' "$LINUX_NOTES_BODY" | tr -d '[:space:]')" ]]; then
    echo "error: no '## [$VERSION]' section with content found in linux/CHANGELOG.md." >&2
    echo "       add the Linux release notes for $VERSION before publishing (or ship with --no-linux)." >&2
    exit 1
  fi
fi

# Path fixed here (for the confirmation echo); written only after the confirm below
# so an aborted run leaves no stray file behind.
NOTES_FILE="$(dirname "$ZIP")/FlyPad-${VERSION}.md"
# The GitHub release body: the Sparkle notes, or every platform's notes with --windows / --linux.
RELEASE_NOTES_FILE="$NOTES_FILE"
if [[ -n "$WINDOWS_DIR" || "$LINUX" == true ]]; then
  RELEASE_NOTES_FILE="$(mktemp)"
  trap 'rm -f "$RELEASE_NOTES_FILE"' EXIT
fi

# --- 4. Pre-flight checks --------------------------------------------------
BRANCH="$(git rev-parse --abbrev-ref HEAD)"
if [[ "$BRANCH" != "main" ]]; then
  echo "error: releases must be tagged from 'main' (you are on '$BRANCH')." >&2
  echo "       merge your release commit to main, check it out, then re-run." >&2
  exit 1
fi

gh auth status >/dev/null 2>&1 || { echo "error: gh is not authenticated - run 'gh auth login'." >&2; exit 1; }

# The tag is pushed to origin: origin must be this repo, and HEAD must already be on origin/main.
# "$GH_REPO" is quoted inside the regex so its dots match literally.
ORIGIN_URL="$(git remote get-url origin 2>/dev/null || true)"
[[ "$ORIGIN_URL" =~ ^(https://github\.com/|git@github\.com:|ssh://git@github\.com/)"$GH_REPO"(\.git)?/?$ ]] \
  || { echo "error: origin is '${ORIGIN_URL:-unset}', expected github.com/$GH_REPO (or set GH_REPO=owner/repo)." >&2; exit 1; }
git fetch -q origin main \
  || { echo "error: git fetch origin main failed" >&2; exit 1; }
git merge-base --is-ancestor HEAD origin/main \
  || { echo "error: HEAD $(git rev-parse --short HEAD) is not on origin/main - push the release commit first." >&2; exit 1; }

if git rev-parse -q --verify "refs/tags/$TAG" >/dev/null; then
  echo "error: tag $TAG already exists locally. Delete it (git tag -d $TAG) or bump the version." >&2
  exit 1
fi
if git ls-remote --exit-code --tags origin "$TAG" >/dev/null 2>&1; then
  echo "error: tag $TAG already exists on origin. Bump the version (scripts/bump-version.sh)." >&2
  exit 1
fi
if [[ -n "$(git status --porcelain --untracked-files=no)" ]]; then
  echo "warning: tracked files have uncommitted changes - the tag will point at HEAD, not your working copy." >&2
fi

# --- 5. Confirm ------------------------------------------------------------
echo "About to publish:"
echo "  version : $VERSION"
echo "  tag     : $TAG  (at $(git rev-parse --short HEAD) on branch $BRANCH)"
echo "  repo    : $GH_REPO"
echo "  zip     : $ZIP"
echo "  notes   : $NOTES_FILE"
if [[ -n "$WINDOWS_DIR" ]]; then
  echo "  windows : $WINDOWS_DIR ($(find "$WINDOWS_DIR" -maxdepth 1 -type f | wc -l | tr -d ' ') files)"
fi
if [[ "$LINUX" == true ]]; then
  echo "  linux   : release notes only (the packages are attached by scripts/linux-leg.sh finish)"
fi
echo
if [[ "$YES" == false ]]; then
  read -r -p "Proceed? [y/N] " reply
  [[ "$reply" =~ ^[Yy]$ ]] || { echo "aborted."; exit 1; }
fi

# --- 6. Tag + GitHub Release -----------------------------------------------
printf '%s\n' "$NOTES_BODY" > "$NOTES_FILE"
if [[ -n "$WINDOWS_DIR" || "$LINUX" == true ]]; then
  {
    printf '## macOS\n\n%s\n\n' "$NOTES_BODY"
    if [[ -n "$WINDOWS_DIR" ]]; then
      printf '## Windows\n\n%s\n\n' "$WINDOWS_NOTES_BODY"
      cat "$INSTALL_NOTES"
    fi
    if [[ "$LINUX" == true ]]; then
      [[ -z "$WINDOWS_DIR" ]] || printf '\n'
      printf '## Linux\n\n%s\n' "$LINUX_NOTES_BODY"
    fi
  } > "$RELEASE_NOTES_FILE"
fi

echo "==> Tagging $TAG"
git tag -a "$TAG" -m "FlyPad $VERSION"
git push origin "$TAG"

# With --windows the release stays a draft (not public) until every asset is uploaded.
CREATE_ARGS=(--repo "$GH_REPO" --title "FlyPad $VERSION" --notes-file "$RELEASE_NOTES_FILE")
[[ -z "$WINDOWS_DIR" ]] || CREATE_ARGS+=(--draft)

echo "==> Creating GitHub Release $TAG"
if ! gh release create "$TAG" "$ZIP" "${CREATE_ARGS[@]}"; then
  echo "error: gh release create failed. The tag $TAG was already pushed." >&2
  echo "       fix the issue, then re-run gh release create, or delete the tag:" >&2
  echo "         git push origin :refs/tags/$TAG && git tag -d $TAG" >&2
  if [[ -n "$WINDOWS_DIR" ]]; then
    echo "       (re-run it with --draft, then upload the DMG and the 8 Windows assets of $WINDOWS_DIR and publish it with" >&2
    echo "       gh release edit $TAG --repo $GH_REPO --draft=false --latest; first" >&2
    echo "       'gh release delete $TAG --repo $GH_REPO --yes' if a draft release $TAG was left behind)" >&2
  fi
  exit 1
fi

# --windows only: a step after the draft was created failed ($1). Nothing is public yet.
draft_failed() {
  echo "error: $1 The release $TAG is still an unpublished draft; the tag $TAG was already pushed." >&2
  echo "       fix the issue, then upload the assets and publish it:" >&2
  echo "         gh release upload $TAG <the DMG, if missing> <the 8 Windows assets of $WINDOWS_DIR> --repo $GH_REPO --clobber &&" >&2
  echo "           gh release edit $TAG --repo $GH_REPO --draft=false --latest" >&2
  echo "       or delete the draft and the tag:" >&2
  echo "         gh release delete $TAG --repo $GH_REPO --yes && git push origin :refs/tags/$TAG && git tag -d $TAG" >&2
  exit 1
}

# Upload the DMG as the manual-download asset if it exists next to the zip.
# A raw .zip can break when extracted with third-party unarchivers (._* files pollute
# the bundle's code seal -> Gatekeeper warning); the DMG is always drag-to-install.
DMG="$(dirname "$ZIP")/FlyPad-${VERSION}.dmg"
if [[ -f "$DMG" ]]; then
  echo "==> Uploading DMG: $DMG"
  if [[ -n "$WINDOWS_DIR" ]]; then
    gh release upload "$TAG" "$DMG" --repo "$GH_REPO" || draft_failed "DMG upload failed."
  else
    gh release upload "$TAG" "$DMG" --repo "$GH_REPO"
  fi
else
  echo "warning: DMG not found at $DMG - attach it manually:" >&2
  echo "         gh release upload \"$TAG\" <path-to-dmg> --repo $GH_REPO" >&2
fi

# The Windows packages (Setup.exe, Portable.zip, full nupkg and Velopack feed per
# architecture): the feed and its nupkg must be in the same release for updates.
# Then publish the draft as Latest, with every asset already in place.
if [[ -n "$WINDOWS_DIR" ]]; then
  echo "==> Uploading Windows packages: $WINDOWS_DIR"
  gh release upload "$TAG" "${WINDOWS_FILES[@]}" --repo "$GH_REPO" || draft_failed "Windows packages upload failed."
  echo "==> Publishing $TAG as Latest"
  gh release edit "$TAG" --repo "$GH_REPO" --draft=false --latest || draft_failed "publishing the draft failed."
fi

echo
echo "Done. Published $TAG -> https://github.com/$GH_REPO/releases/tag/$TAG"
