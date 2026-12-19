#!/usr/bin/env bash
# Checks and publishes the Linux packages of a release (docs/RELEASING.md §4), on the release Mac.
#
#   release.sh --check <vX.Y.Z> [--dir <dir>]   read-only, offline check of the five files in <dir> (default
#                                               $OUT/release/<vX.Y.Z>; a relative <dir> is the caller's)
#   release.sh --attach <vX.Y.Z> [--yes] [--republish]
#                                               the Linux step of scripts/ship.sh, once the release is published:
#                                               check the files, upload those the release lacks, publish the two
#                                               .debs to the apt repository (apt-publish.sh), then render, sign and
#                                               commit the update feed on main and push it
#
# The five files are those of "buildvm.sh all package": FlyPad-X.Y.Z-{x86_64,aarch64}.AppImage,
# flypad_X.Y.Z_{amd64,arm64}.deb and SHA256SUMS-linux.txt. The check wants exactly them, the four hashes in
# SHA256SUMS-linux.txt, each AppImage's ELF machine, and each .deb's Architecture and Version. It reads the files as
# data and never runs them.
#
# scripts/linux-leg.sh records the files it built, with their commit, in release/linux/<tag>.packages, on the internal
# disk: the files are on the SSD, which is mounted without ownership, so any account could swap them. --check compares
# them with the record when there is one. --attach needs it: the files must be the recorded ones and the commit the
# tag's, and the feed and every comparison with GitHub take the hashes and sizes from the record, never from the files.
# It uploads from a private copy on the internal disk, checked against the record, so a later swap on the SSD is not
# published.
#
# --attach never replaces an asset: one that differs stops it before anything is uploaded. The feed is committed only
# with the assets on the release and signed by sign-feed.sh, never over a newer one, and the two feed files go back to
# their committed state when signing fails. Before it is signed, its hashes and sizes must be those of the assets on
# the release. Idempotent: re-run it to finish, also after a failed push.
#
# --attach refuses, before it uploads anything, a version whose feed was on main before and is not any more: it was
# pulled (docs/RELEASING.md §4.2), or a newer release replaced it. --republish attaches it all the same.
#
# The apt step (linux/scripts/apt-publish.sh) runs after the GitHub upload and before the feed, from the same private
# copy of the .debs, so the feed is committed only once apt has the version too; when it fails, the feed is untouched
# and a re-run finishes. The .deb ships the apt source (linux/packaging/deb/flypad.sources), so before it uploads
# anything --attach reads the exit code of apt-publish.sh --check-live: 0 the live repository verifies, continue; 3 the
# FIRST PUBLISH state (InRelease 404, nothing under flypad/dists/, both direct-install files live and HEAD's): apt is
# published BEFORE the GitHub upload, and --check-live must then exit 0 before the upload goes on; any other exit
# (1, 2, ...) refuses, with nothing uploaded (fix it, docs/RELEASING.md).
#
# FLYPAD_LINUX_LEG_OUT overrides $OUT (for the test, as in scripts/linux-leg.sh).
#
# Exit codes: 1 a check or a step failed (the reason is on stderr), 2 usage.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
GH_REPO="Coprimal/FlyPad"
OUT="${FLYPAD_LINUX_LEG_OUT:-/Volumes/Thi2TB/vmpal-build/FlyPad}" # keep equal to buildvm.sh
FEED="linux/update-feed.json"
SIG="$FEED.sig"
FEED_URI="https://flypad.coprimal.dev/$FEED"
SUMS="SHA256SUMS-linux.txt"
APT_SOURCES="linux/packaging/deb/flypad.sources" # the apt source the .deb ships
PYTHON=/usr/bin/python3
TAR=/usr/bin/tar # bsdtar: reads a .deb (ar) and its .tar.zst

USAGE="usage: linux/scripts/release.sh --check vX.Y.Z [--dir DIR]
       linux/scripts/release.sh --attach vX.Y.Z [--yes] [--republish]
  --check   read-only check of the five Linux files of vX.Y.Z in DIR (default $OUT/release/vX.Y.Z)
  --attach  check them, upload what the published release vX.Y.Z lacks, publish the .debs to the apt repository
            (linux/scripts/apt-publish.sh), then sign, commit and push $FEED on main
  --yes     answer the prompt of --attach
  --republish  attach a version whose feed was pulled from main (or replaced by a newer one)
exit codes: 1 a check or a step failed, 2 usage"

usage() { echo "$USAGE" >&2; exit 2; }
die() { echo "error: $*" >&2; exit 1; }

# Asks before a step with side effects; --yes answers yes.
confirm() {
  [[ "$YES" == true ]] && return 0
  local reply=""
  read -r -p "$1 [y/N] " reply || true
  [[ "$reply" =~ ^[Yy]$ ]]
}

# --- arguments -------------------------------------------------------------------------------------

MODE=""
TAG=""
DIR=""
YES=false
REPUBLISH=false
while (( $# > 0 )); do
  case "$1" in
    --check|--attach) [[ -z "$MODE" && $# -gt 1 ]] || usage; MODE="${1#--}"; TAG="$2"; shift ;;
    --dir) [[ $# -gt 1 && -n "$2" ]] || usage; DIR="$2"; shift ;;
    --yes|-y) YES=true ;;
    --republish) REPUBLISH=true ;;
    -h|--help) echo "$USAGE"; exit 0 ;;
    *) usage ;;
  esac
  shift
done
[[ -n "$MODE" ]] || usage
[[ -z "$DIR" || "$MODE" == check ]] || usage # --attach takes the files of buildvm.sh only
[[ "$REPUBLISH" == false || "$MODE" == attach ]] || usage
[[ "$TAG" =~ ^v(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*)){2}$ ]] || { echo "error: '$TAG' is not a release tag vX.Y.Z" >&2; exit 2; }
VERSION="${TAG#v}"
DIR="${DIR:-$OUT/release/$TAG}"
[[ "$DIR" == /* ]] || DIR="$PWD/$DIR"
X64_APPIMAGE="FlyPad-$VERSION-x86_64.AppImage"
ARM64_APPIMAGE="FlyPad-$VERSION-aarch64.AppImage"
RECORD="release/linux/$TAG.packages"
REBUILD="scripts/linux-leg.sh start $TAG $TAG && scripts/linux-leg.sh finish $TAG $TAG"
FILES=("$X64_APPIMAGE" "$ARM64_APPIMAGE" "flypad_${VERSION}_amd64.deb" "flypad_${VERSION}_arm64.deb" "$SUMS")

cd "$REPO_ROOT"

# --- the check of the files ------------------------------------------------------------------------

# Reads the record argv[1] of the files in the other arguments: prints its commit, the size of each file on one line, then
# name=sha256 lines. Fails unless it is our own file, that nobody else can write, with exactly these files.
read -r -d '' RECORD_PY <<'PY' || true
import os
import re
import stat
import sys

path, *names = sys.argv[1:]
with open(os.open(path, os.O_RDONLY | os.O_NOFOLLOW), encoding="utf-8") as file:
    info = os.fstat(file.fileno())
    lines = file.read().splitlines()
if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or info.st_mode & 0o022:
    sys.exit(f"error: {path} is not a file only you can write")
commit = re.fullmatch(r"commit=([0-9a-f]{40})", lines[0]) if lines else None
files = [re.fullmatch(r"([0-9a-f]{64}) ([1-9][0-9]*) (\S+)", line) for line in lines[1:]]
if not commit or not all(files) or [match[3] for match in files] != names:
    sys.exit(f"error: {path} is not a record of the five files")
print(commit[1])
print(*(match[2] for match in files))
for match in files:
    print(f"{match[3]}={match[1]}")
PY

# Reads RECORD into BUILT_FROM (the commit), SIZES and HASHES (name=sha256), in the order of FILES.
BUILT_FROM=""
SIZES=()
HASHES=()
read_record() {
  local lines line
  lines="$("$PYTHON" -I -c "$RECORD_PY" "$RECORD" "${FILES[@]}")" || die "cannot use $RECORD (see above): build again: $REBUILD"
  { read -r BUILT_FROM; read -r -a SIZES; while IFS= read -r line; do HASHES+=("$line"); done; } <<<"$lines"
}

# Arguments: the folder, the two AppImages (x86_64, aarch64), the two .debs, the checksum file, then name=sha256 of the
# record when there is one. Prints every problem.
read -r -d '' CHECK_PY <<'PY' || true
import hashlib
import os
import re
import struct
import sys

out, x64, arm64, deb_x64, deb_arm64, sums_name, *record = sys.argv[1:]
packages = [x64, arm64, deb_x64, deb_arm64]
record = dict(entry.split("=", 1) for entry in record)
problems = []

present = set(os.listdir(out)) - {".DS_Store"}
expected = {*packages, sums_name}
problems += [f"{name} is missing" for name in sorted(expected - present)]
problems += [f"{name} is not a release file" for name in sorted(present - expected)]
for name in sorted(expected & present):
    path = os.path.join(out, name)
    if os.path.islink(path) or not os.path.isfile(path):
        problems.append(f"{name} is not a regular file")
if problems:
    sys.exit("\n".join(f"error: {problem}" for problem in problems))

sums = {}
with open(os.path.join(out, sums_name), "rb") as file:
    data = file.read()
digests = {sums_name: hashlib.sha256(data).hexdigest()}
for line in data.decode("utf-8", "replace").splitlines():
    match = re.fullmatch(r"([0-9a-f]{64}) [ *](\S+)", line)
    if not match or match[2] in sums or match[2] not in packages:
        problems.append(f"{sums_name}: unexpected line {line!r}")
    else:
        sums[match[2]] = match[1]
for name in packages:
    digest = hashlib.sha256()
    with open(os.path.join(out, name), "rb") as file:
        for chunk in iter(lambda: file.read(1 << 20), b""):
            digest.update(chunk)
    digests[name] = digest.hexdigest()
    if name not in sums:
        problems.append(f"{sums_name} has no line for {name}")
    elif sums[name] != digest.hexdigest():
        problems.append(f"{name}: its sha256 is {digest.hexdigest()}, {sums_name} says {sums[name]}")

for name, recorded in record.items():
    if digests[name] != recorded:
        problems.append(f"{name} is not the file that was built: its sha256 is {digests[name]}, the record says {recorded}")

machines = {62: "x86_64", 183: "aarch64"}
for name, machine in ((x64, "x86_64"), (arm64, "aarch64")):
    with open(os.path.join(out, name), "rb") as file:
        header = file.read(20)
    # 64-bit little-endian ELF, then the AppImage type 2 mark.
    if len(header) < 20 or header[:6] != b"\x7fELF\x02\x01" or header[8:11] != b"AI\x02":
        problems.append(f"{name} is not a 64-bit AppImage")
        continue
    number = struct.unpack_from("<H", header, 18)[0]
    if machines.get(number) != machine:
        problems.append(f"{name} is built for {machines.get(number, f'ELF machine {number}')}, not {machine}")

if problems:
    sys.exit("\n".join(f"error: {problem}" for problem in problems))
PY

# check_files <dir>: prints every problem; fails unless <dir> holds exactly the five right files (those of HASHES, once
# the record is read).
check_files() {
  local rc=0 deb arch control found
  [[ -d "$1" ]] || { echo "error: $1 is not a folder" >&2; return 1; }
  "$PYTHON" -I -c "$CHECK_PY" "$1" "${FILES[@]}" ${HASHES[@]+"${HASHES[@]}"} || return 1
  for arch in amd64 arm64; do
    deb="flypad_${VERSION}_$arch.deb"
    control="$("$TAR" -xOf "$1/$deb" 'control.tar*' | "$TAR" -xOf - ./control)" \
      || { echo "error: $deb: cannot read its control file" >&2; rc=1; continue; }
    found="$(sed -n 's/^Architecture: *//p' <<<"$control")"
    [[ "$found" == "$arch" ]] || { echo "error: $deb is built for '$found', not $arch" >&2; rc=1; }
    found="$(sed -n 's/^Version: *//p' <<<"$control")"
    [[ "$found" == "$VERSION" ]] || { echo "error: $deb has the version '$found', not $VERSION" >&2; rc=1; }
  done
  return "$rc"
}

# --- --attach: the published release and the feed --------------------------------------------------

# The release's assets (stdin: gh release view --json assets) against name=sha256 arguments: prints the names it
# lacks; fails when one it has differs (its digest is "sha256:<hex>"). As in windows/scripts/release.sh.
read -r -d '' ASSETS_PY <<'PY' || true
import json
import sys

assets = {a.get("name"): a for a in json.load(sys.stdin).get("assets") or []}
missing, bad = [], []
for arg in sys.argv[1:]:
    name, digest = arg.split("=", 1)
    if name not in assets:
        missing.append(name)
    elif (assets[name].get("digest") or "").replace("sha256:", "", 1) != digest:
        bad.append(name)
if bad:
    sys.exit(f"error: assets of the release differ from the local files (or have no digest): {', '.join(bad)}")
print("\n".join(missing))
PY

# Writes the feed (schema v1, UpdateFeed.cs) to stdout. Arguments: the version, build, pub_date, the repository, then
# name=sha256 and the size of the two AppImages. The same release and record always give the same bytes.
read -r -d '' RENDER_PY <<'PY' || true
import json
import re
import sys

version, build, pub_date, repo, x64, x64_size, arm64, arm64_size = sys.argv[1:]
if not re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ", pub_date):
    sys.exit(f"error: the release's publishedAt {pub_date!r} is not a UTC time")

def asset(entry, size):
    name, digest = entry.split("=", 1)
    return {"url": f"https://github.com/{repo}/releases/download/v{version}/{name}", "sha256": digest, "size": int(size)}

feed = {"version": version, "build": int(build), "pub_date": pub_date,
        "notes_url": f"https://github.com/{repo}/releases/tag/v{version}",
        "assets": {"x86_64": asset(x64, x64_size), "aarch64": asset(arm64, arm64_size)}}
sys.stdout.buffer.write((json.dumps(feed, indent=2) + "\n").encode("utf-8"))
PY

# The rendered feed (argv[1]) against the release's assets (stdin: gh release view --json assets) and the record
# (name=sha256 arguments): fails unless the release has every file with that hash, and the feed has the hashes and sizes
# of its assets.
read -r -d '' SIGNABLE_PY <<'PY' || true
import json
import sys

assets = {a.get("name"): a for a in json.load(sys.stdin).get("assets") or []}
record = dict(arg.split("=", 1) for arg in sys.argv[2:])
bad = [name for name, digest in record.items() if assets.get(name, {}).get("digest") != f"sha256:{digest}"]
with open(sys.argv[1], encoding="utf-8") as file:
    feed = json.load(file)
for entry in feed["assets"].values():
    name = entry["url"].rsplit("/", 1)[1]
    if entry["sha256"] != record.get(name) or entry["size"] != assets.get(name, {}).get("size"):
        bad.append(f"{name} (as in the feed)")
if bad:
    sys.exit(f"error: the release's assets are not the packages that were built (or have no digest yet): {', '.join(bad)}")
PY

# The committed feed (stdin; empty when there is none) against the version argv[1]: prints "none", or "older", "same"
# or "newer" and the feed's version. Fails when it cannot be read.
read -r -d '' FEED_PY <<'PY' || true
import json
import re
import sys

data = sys.stdin.buffer.read()
if not data.strip():
    print("none -")
    sys.exit(0)
try:
    current = json.loads(data)["version"]
    if not re.fullmatch(r"\d+\.\d+\.\d+", current):
        raise ValueError(f"version {current!r}")
except (ValueError, KeyError, TypeError) as error:
    sys.exit(f"error: the committed feed cannot be read: {error}")
mine, theirs = ([int(part) for part in version.split(".")] for version in (sys.argv[1], current))
print("older" if theirs < mine else "same" if theirs == mine else "newer", current)
PY

check_origin() {
  local url
  url="$(git remote get-url origin 2>/dev/null || true)"
  [[ "$url" =~ ^(https://github\.com/|git@github\.com:|ssh://git@github\.com/)Coprimal/FlyPad(\.git)?/?$ ]] \
    || die "origin is '${url:-unset}', expected github.com/$GH_REPO."
}

# Fetches main; fails unless HEAD is origin/main, or origin/main plus this release's feed commit (an earlier push failed).
check_main() {
  local head main
  git fetch -q origin main || die "git fetch origin main failed"
  head="$(git rev-parse HEAD)"
  main="$(git rev-parse origin/main)"
  [[ "$head" != "$main" ]] || return 0
  if [[ "$(git log -1 --format='%P %s' HEAD)" == "$main $COMMIT_SUBJECT" \
    && "$(git diff --name-only "$main" "$head")" == "$FEED"$'\n'"$SIG" ]]; then
    return 0
  fi
  die "HEAD ${head:0:7} is not origin/main ${main:0:7}: pull (git pull --rebase origin main) or push first, then re-run $RERUN"
}

# Sets SHA to the commit of the tag TAG on origin (the peeled line of an annotated tag, else the tag's own line).
resolve_tag_sha() {
  local refs
  refs="$(git ls-remote --tags origin "refs/tags/$TAG" "refs/tags/$TAG^{}")" || die "git ls-remote origin failed"
  [[ -n "$refs" ]] || die "tag $TAG is not on origin."
  SHA="$(awk -v ref="refs/tags/$TAG^{}" '$2 == ref { print $1 }' <<<"$refs")"
  [[ -n "$SHA" ]] || SHA="$(awk -v ref="refs/tags/$TAG" '$2 == ref { print $1 }' <<<"$refs")"
}

# Compares main's feed with VERSION: sets FEED_STATE (none, older, same or newer) and FEED_VERSION. Without --republish,
# fails when main had this release's feed and has it no more: attaching it again would offer a pulled update again.
# HEAD, not origin/main: an unpushed feed commit of this release is no pull.
check_feed() {
  local state subjects
  state="$({ git show "HEAD:$FEED" 2>/dev/null || true; } | "$PYTHON" -I -c "$FEED_PY" "$VERSION")" \
    || die "cannot read the version of main's $FEED (see above): fix it, then re-run $RERUN"
  read -r FEED_STATE FEED_VERSION <<<"$state"
  [[ "$FEED_STATE" != same && "$REPUBLISH" == false ]] || return 0
  subjects="$(git log --full-history --format=%s origin/main -- "$FEED")" || die "git log of $FEED failed"
  if grep -qxF -- "$COMMIT_SUBJECT" <<<"$subjects"; then
    die "the Linux update $TAG was published before, and main's $FEED is not $VERSION any more ($FEED_STATE: $FEED_VERSION):
       it was pulled (docs/RELEASING.md §4.2), or a newer release replaced it. It was not signed again.
       Ship a fixed, higher version; to publish $TAG again on purpose, add --republish"
  fi
}

# Fails with "<what> (see above)..." unless the rendered feed and the recorded files are what the release has now.
check_release() {
  local what="$1" assets
  assets="$(gh release view "$TAG" --repo "$GH_REPO" --json assets)" || die "gh release view $TAG failed; re-run $RERUN"
  "$PYTHON" -I -c "$SIGNABLE_PY" "$RENDERED" "${HASHES[@]}" <<<"$assets" \
    || die "$what (see above): check the assets of the release, then re-run $RERUN"
}

# Puts the two feed files back to HEAD's state (deletes them when HEAD has none).
restore_feed() {
  local file
  for file in "$FEED" "$SIG"; do
    if git cat-file -e "HEAD:$file" 2>/dev/null; then
      git checkout -q HEAD -- "$file"
    else
      git rm -q --cached --ignore-unmatch -- "$file"
      rm -f "$file"
    fi
  done
}

# The copies in the folder argv[1] against name=sha256 and size arguments, in pairs: prints every problem.
read -r -d '' COPIES_PY <<'PY' || true
import hashlib
import os
import sys

folder, *pairs = sys.argv[1:]
bad = []
for entry, size in zip(pairs[::2], pairs[1::2]):
    name, recorded = entry.split("=", 1)
    path = os.path.join(folder, name)
    digest = hashlib.sha256()
    with open(path, "rb") as file:
        for chunk in iter(lambda: file.read(1 << 20), b""):
            digest.update(chunk)
    if digest.hexdigest() != recorded or os.path.getsize(path) != int(size):
        bad.append(f"error: {name} is not the file that was built: it changed after the check")
if bad:
    sys.exit("\n".join(bad))
PY

# copy_files <name>...: copies these files of DIR into COPY, a new owner-only folder on the internal disk, and checks the
# copies against the record. Not in the caller's TMPDIR, which could be on another disk.
COPY=""
copy_files() {
  local temp i name need=0 free pairs=()
  temp="$(getconf DARWIN_USER_TEMP_DIR)" || die "no temporary folder on the internal disk"
  for name in "$@"; do
    for i in "${!FILES[@]}"; do
      [[ "${FILES[i]}" == "$name" ]] || continue
      need=$((need + SIZES[i]))
      pairs+=("${HASHES[i]}" "${SIZES[i]}")
    done
  done
  free="$(df -kP "$temp" | awk 'NR == 2 { print $4 }')"
  [[ "$free" =~ ^[0-9]+$ ]] || die "cannot read the free space of $temp"
  # 100 MB more, so that the copy does not fill the disk.
  (( free * 1024 >= need + 100000000 )) \
    || die "not enough room in $temp for a copy of the files: $((need / 1000000 + 100)) MB needed, $((free * 1024 / 1000000)) MB free. Nothing was uploaded"
  COPY="$(mktemp -d "${temp%/}/linux-release.XXXXXX")" || die "cannot make a folder in $temp"
  for name in "$@"; do
    cp "$DIR/$name" "$COPY/$name" || die "cannot copy $DIR/$name: nothing was uploaded"
  done
  "$PYTHON" -I -c "$COPIES_PY" "$COPY" "${pairs[@]}" \
    || die "the files in $DIR changed (see above): nothing was uploaded. Build again: $REBUILD"
}

RENDERED=""
RESTORE=false
FIRST_PUBLISH=false
APT_DONE=false
cleanup() {
  # A failed removal must not end the trap (set -e) before the feed is restored.
  [[ -z "$COPY" ]] || rm -rf "${COPY:?}" || echo "warning: could not delete $COPY" >&2
  [[ -z "$RENDERED" ]] || rm -f "$RENDERED" || true
  [[ "$RESTORE" == false ]] || restore_feed || echo "warning: $FEED and $SIG are not as committed: git status" >&2
}

attach() {
  local dirty state published project build name assets missing live_rc upload=() copies=()
  RERUN="linux/scripts/release.sh --attach $TAG --yes"
  [[ "$REPUBLISH" == false ]] || RERUN="$RERUN --republish"
  COMMIT_SUBJECT="chore(release): linux feed $TAG"
  for name in gh git; do
    command -v "$name" >/dev/null 2>&1 || die "$name not found"
  done

  # Guards. Nothing but fetches happens before the prompt.
  [[ "$(git rev-parse --abbrev-ref HEAD)" == main ]] \
    || die "--attach runs on 'main' (you are on '$(git rev-parse --abbrev-ref HEAD)'): it commits the feed there."
  # The same check as sign-feed.sh: refuse before the upload.
  dirty="$(git status --porcelain --untracked-files=normal -- ":!$FEED" ":!$SIG")" || die "git status failed"
  if [[ -n "$dirty" ]]; then
    echo "error: the checkout has uncommitted or untracked files (sign-feed.sh refuses them; commit, stash or remove them):" >&2
    printf '%s\n' "$dirty" | sed 's/^/  /' >&2
    exit 1
  fi
  gh auth status >/dev/null 2>&1 || die "gh is not authenticated - run 'gh auth login'."
  check_origin
  check_main
  check_feed
  resolve_tag_sha
  state="$(gh release view "$TAG" --repo "$GH_REPO" --json isDraft,publishedAt -q '"\(.isDraft) \(.publishedAt)"' 2>/dev/null || true)"
  published="${state#false }"
  [[ "$state" == "false "* ]] \
    || die "the GitHub release $TAG does not exist or is not published yet (publish-release.sh creates it)."
  git cat-file -e "$SHA^{commit}" 2>/dev/null || git fetch -q origin "refs/tags/$TAG" \
    || die "cannot fetch the commit of $TAG"
  git merge-base --is-ancestor "$SHA" origin/main || die "the commit $SHA of $TAG is not on origin/main."
  git cat-file -e "$SHA:linux/scripts/buildvm.sh" 2>/dev/null || die "$TAG has no Linux app: nothing to attach."
  project="$(git show "$SHA:project.yml")" || die "cannot read project.yml of $TAG"
  [[ "$(sed -n 's/^ *MARKETING_VERSION: *//p' <<<"$project" | tr -d '"')" == "$VERSION" ]] \
    || die "project.yml of $TAG does not have the version $VERSION."
  build="$(sed -n 's/^ *CURRENT_PROJECT_VERSION: *//p' <<<"$project" | tr -d '"')"
  [[ "$build" =~ ^[1-9][0-9]{0,8}$ ]] || die "project.yml of $TAG has the build '$build', not a positive number."

  [[ -e "$RECORD" ]] || die "no record of the packages of $TAG ($RECORD), so they can't be trusted: build them again: $REBUILD"
  read_record
  [[ "$BUILT_FROM" == "$SHA" ]] \
    || die "the packages of $TAG were built from $BUILT_FROM, but the tag is the commit $SHA: build again: $REBUILD"
  echo "==> Checking the Linux files in $DIR against $RECORD"
  check_files "$DIR" || die "the files in $DIR are not the release files of $TAG (see above): nothing was uploaded.
       When they are not the ones that were built, build again: $REBUILD"
  # The .deb ships the apt source: it needs a live repository (exit 0), or the first-publish state (exit 3), where this
  # script publishes apt itself before the upload; every user's apt update would fail otherwise.
  echo "==> Checking the live apt repository (the .deb ships $APT_SOURCES)"
  live_rc=0
  linux/scripts/apt-publish.sh --check-live || live_rc=$?
  case "$live_rc" in
    0) ;;
    3) FIRST_PUBLISH=true ;;
    *) die "the live apt repository does not verify (see above; --check-live exit $live_rc), and the .deb of $TAG ships its source:
       fix it first, docs/RELEASING.md. Nothing was uploaded" ;;
  esac

  echo "About to attach the Linux app to the release $TAG:"
  echo "  commit  : $SHA (on main)"
  echo "  version : $VERSION (build $build)"
  echo "  files   : $DIR"
  if [[ "$FIRST_PUBLISH" == true ]]; then
    echo "  FIRST PUBLISH: the apt repository has no index yet (--check-live exit 3): the .debs go to apt first,"
    echo "  then    : check --check-live passes, upload the missing assets, sign $FEED, commit it on main and push"
  else
    echo "  then    : upload the missing assets, publish the .debs to apt, sign $FEED, commit it on main and push"
  fi
  echo
  confirm "Attach?" || { echo "aborted."; exit 1; }

  # Upload what the release lacks; what it has must be the recorded bytes (never --clobber).
  assets="$(gh release view "$TAG" --repo "$GH_REPO" --json assets)" || die "gh release view $TAG failed"
  missing="$("$PYTHON" -I -c "$ASSETS_PY" "${HASHES[@]}" <<<"$assets")" || die "nothing was uploaded (see above)"
  while IFS= read -r name; do
    [[ -z "$name" ]] || upload+=("$name")
  done <<<"$missing"
  trap cleanup EXIT
  # A signal ends the script through the EXIT trap, once the running command is done.
  trap 'exit 1' HUP INT TERM
  # One private copy of what goes up: the missing assets and the two .debs, which apt always needs.
  copies=("${upload[@]+"${upload[@]}"}")
  for name in "${FILES[2]}" "${FILES[3]}"; do
    [[ " ${upload[*]+"${upload[*]}"} " == *" $name "* ]] || copies+=("$name")
  done
  copy_files "${copies[@]}"
  # First publish: apt first, from the private copy; the live repository must verify before anything goes to GitHub.
  if [[ "$FIRST_PUBLISH" == true ]]; then
    echo "==> First publish: publishing the .debs of $TAG to the apt repository, before the upload"
    linux/scripts/apt-publish.sh "$TAG" "$COPY" \
      || die "the .debs are not published to the apt repository (see above); nothing was uploaded to GitHub: fix the cause, then re-run $RERUN"
    linux/scripts/apt-publish.sh --check-live \
      || die "the apt repository does not verify after the first publish (see above); nothing was uploaded to GitHub: fix it, then re-run $RERUN"
    APT_DONE=true
  fi
  if (( ${#upload[@]} > 0 )); then
    echo "==> Uploading to $TAG: ${missing//$'\n'/, }"
    gh release upload "$TAG" "${upload[@]/#/$COPY/}" --repo "$GH_REPO" || die "gh release upload failed; re-run $RERUN"
  else
    echo "==> The release $TAG already has the five Linux assets"
  fi

  # The apt repository, before the feed: a failure leaves the feed as it is.
  if [[ "$APT_DONE" == false ]]; then
    echo "==> Publishing the .debs of $TAG to the apt repository"
    linux/scripts/apt-publish.sh "$TAG" "$COPY" \
      || die "the .debs are not published to the apt repository (see above); the assets are attached and the feed is untouched: fix the cause, then re-run $RERUN"
  fi

  # The feed on main (pages.yml serves it at $FEED_URI).
  check_main
  check_feed
  RENDERED="$(mktemp "${TMPDIR:-/tmp}/update-feed.XXXXXX")"
  "$PYTHON" -I -c "$RENDER_PY" "$VERSION" "$build" "$published" "$GH_REPO" "${HASHES[0]}" "${SIZES[0]}" "${HASHES[1]}" \
    "${SIZES[1]}" >"$RENDERED" || die "cannot render $FEED (see above); the assets are attached: fix it, then re-run $RERUN"
  # Never roll the feed back: attaching an older tag after a newer one leaves main's feed as it is.
  if [[ "$FEED_STATE" == newer ]]; then
    echo "==> main's $FEED already has $FEED_VERSION (newer than $VERSION): not committing the feed"
    (( ${#upload[@]} == 0 )) || check_release "the upload to $TAG went wrong"
  elif [[ "$FEED_STATE" == same ]] && git show "HEAD:$FEED" | cmp -s - "$RENDERED" && git cat-file -e "HEAD:$SIG" 2>/dev/null; then
    echo "==> main's $FEED already has $VERSION: not committing the feed"
    # This release's feed commit of an earlier run, whose push failed: the release may have changed since.
    if [[ "$(git rev-parse HEAD)" != "$(git rev-parse origin/main)" ]]; then
      check_release "the feed commit of $TAG is not pushed"
    elif (( ${#upload[@]} > 0 )); then
      check_release "the upload to $TAG went wrong"
    fi
  else
    # The last look before the key: the signed hashes must be those of the bytes on GitHub.
    check_release "$FEED is not signed"
    echo "==> Signing $FEED ($VERSION)"
    RESTORE=true
    cat "$RENDERED" >"$FEED"
    linux/scripts/sign-feed.sh "$FEED" && [[ -s "$SIG" ]] \
      || die "$FEED is not signed, so it was not committed; the assets are attached: fix the cause, then re-run $RERUN"
    echo "==> Committing $FEED and its signature on main"
    git add -- "$FEED" "$SIG"
    git commit -q -m "$COMMIT_SUBJECT" -- "$FEED" "$SIG" || die "git commit failed; re-run $RERUN"
    RESTORE=false
  fi
  if [[ "$(git rev-parse HEAD)" != "$(git rev-parse origin/main)" ]]; then
    git push origin main || die "git push origin main failed; the feed commit is on your local main: re-run $RERUN
       (when main moved on GitHub: git pull --rebase origin main first)"
  fi

  echo
  echo "Done. Linux is attached to $TAG -> https://github.com/$GH_REPO/releases/tag/$TAG"
  echo "  feed  : $FEED_URI"
  echo "  next  : curl -fsS $FEED_URI   (Pages deploys the feed within minutes)"
}

case "$MODE" in
  check)
    if [[ -e "$RECORD" ]]; then
      read_record
      echo "==> Checking the Linux files of $TAG in $DIR against $RECORD (built from ${BUILT_FROM:0:7}; read-only)"
    else
      echo "==> Checking the Linux files of $TAG in $DIR (read-only; no $RECORD, so not that they are the ones built)"
    fi
    check_files "$DIR" || die "the files in $DIR are not the release files of $TAG (see above)"
    echo "OK: $TAG checked in $DIR"
    ;;
  attach) attach ;;
esac
