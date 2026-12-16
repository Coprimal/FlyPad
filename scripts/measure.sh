#!/bin/bash
#
# measure.sh — Check the Debug FlyPad against the performance budgets (CONTRIBUTING.md "Performance").
#
# Every scenario launches the Debug app itself, with -FlyPadDataDir <fresh dir>, -FlyPadNoHotkey YES,
# -FlyPadShowWithoutKey YES and -FlyPadIdleReleaseSeconds <n> (open and soak also -panelPinned YES: argument domain,
# never saved, so a click in another app does not hide the panel), drives it with the compiled debug-send (--batch
# files) and appends its lines to $SCRATCH/measure/results.txt. Memory is phys_footprint (`footprint`) of FlyPad plus every
# com.apple.WebKit.* process started for its web view (launchd's pid domain of FlyPad, and the `webview created pid=`
# line); CPU is `top -l <n> -s 1 -c e -stats pid,cpu,idlew`.
#
#   idle                 60 s after launch, panel never opened: FlyPad <= 40 MB, avg CPU <= 0.1 %, no web view.
#   idle-file            one real file tab (~/.flypad-measure-idle-XXXXXX.md, made by mktemp and always deleted),
#                        watcher running, web view released: 60 s, avg CPU <= 0.1 %, <= 1 idle wakeup/s.
#   open                 panel open with 3 tabs (untitled, .md, .swift): FlyPad + WebKit <= 200 MB.
#   soak [--cycles N]    N cycles (default 300) of: show, selectTab 0-4, insert 2 KB, wrote, hide, restore the file,
#                        reload. Memory sampled at cycle 30 and the last: WebKit total growth <= 20 %. Once every
#                        cycle ran, leaves the app running for `release` (a failed step quits it). Run it in the
#                        background: 300 cycles can take longer than 10 minutes.
#   release              attaches to the app `soak` left running (soak-baseline.txt), waits for `webview released`
#                        (up to 120 s), then FlyPad <= post-launch baseline + 10 MB. Never launches an app; quits it.
#   all [--cycles N]     idle, idle-file, open, soak, release in turn (long: run it in the background).
#
# Each scenario but soak and all finishes in under 10 minutes. Exit: 0 PASS, 1 FAIL, 2 usage error or FlyPad already
# running. debug-send commands (quit included) reach every running Debug FlyPad, so before each one the script checks
# that the app it launched is the only FlyPad (pgrep); if another one appeared, it sends nothing, fails the scenario and
# stops its own app with SIGTERM/SIGKILL on that pid only. (A FlyPad started between that check and the send still gets
# the command: do not run another Debug FlyPad during a measurement.)
#
# Env: SCRATCH (default: ${TMPDIR:-/tmp}/flypad-measure; must be owned by you), APP (default: the Debug FlyPad.app
# from xcodebuild -showBuildSettings).
#
set -euo pipefail
export LC_ALL=C

TMP_ROOT="${TMPDIR:-/tmp}"
SCRATCH="${SCRATCH:-${TMP_ROOT%/}/flypad-measure}"
MEASURE="$SCRATCH/measure"
RESULTS="$MEASURE/results.txt"
BASELINE_FILE="$MEASURE/soak-baseline.txt"
DEBUG_SEND="$SCRATCH/debug-send"
REPO="$(cd "$(dirname "$0")/.." && pwd)"
SUBSYSTEM="com.math2it.flypad"
IDLE_FILE=""  # idle-file: the file it made in $HOME (mktemp), set by make_idle_file

# Budgets (CONTRIBUTING.md "Performance").
IDLE_MEM_MAX_MB=40
IDLE_CPU_MAX_PCT=0.1
IDLE_FILE_WAKEUPS_PER_S=1
OPEN_MEM_MAX_MB=200
SOAK_GROWTH_MAX_PCT=20
RELEASE_MAX_DELTA_MB=10

IDLE_SECONDS=60
WAIT_SECONDS=10          # every log wait
RELEASE_WAIT_SECONDS=120
SOAK_IDLE_RELEASE=60     # -FlyPadIdleReleaseSeconds for soak (release measures after it)
SHORT_IDLE_RELEASE=5     # for the other scenarios

usage() {
  sed -n '3,31p' "$0" | sed 's/^# \{0,1\}//'
  exit "${1:-2}"
}

# MARK: State and cleanup

LOG_PID=""      # background `log stream`
LOG_FILE=""
APP_PID=""      # the FlyPad this run launched (or attached to, in release)
KEEP_APP=0      # soak success: leave the app running for release
SCENARIO=""

cleanup() {
  if [[ -n "$APP_PID" && "$KEEP_APP" != 1 ]]; then quit_app "$APP_PID"; fi
  stop_log
  remove_idle_file
}
trap cleanup EXIT
trap 'exit 130' INT TERM

stop_log() {
  if [[ -n "$LOG_PID" ]]; then
    kill "$LOG_PID" 2>/dev/null || true
    wait "$LOG_PID" 2>/dev/null || true
    LOG_PID=""
  fi
}

# MARK: Helpers

now() { date '+%Y-%m-%d %H:%M:%S'; }

# One result line: printed and appended to results.txt.
result() {
  local line
  line="$(now) $SCENARIO $*"
  echo "$line"
  echo "$line" >>"$RESULTS"
}

die() { echo "measure.sh: $*" >&2; exit 2; }

resolve_app() {
  if [[ -z "${APP:-}" ]]; then
    local dir
    dir="$(cd "$REPO" && xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug -showBuildSettings \
      2>/dev/null | awk '/ BUILT_PRODUCTS_DIR /{print $3; exit}')"
    APP="$dir/FlyPad.app"
  fi
  [[ -d "$APP" ]] || die "no Debug app at $APP (build it: xcodebuild -project FlyPad.xcodeproj -scheme FlyPad -configuration Debug build)"
}

ensure_debug_send() {
  if [[ ! -x "$DEBUG_SEND" || "$REPO/scripts/debug-send.swift" -nt "$DEBUG_SEND" ]]; then
    mkdir -p "$SCRATCH"
    swiftc -O "$REPO/scripts/debug-send.swift" -o "$DEBUG_SEND"
  fi
}

log_size() { stat -f %z "$LOG_FILE"; }

# Lines appended to the log after byte offset $1.
log_since() { tail -c "+$(($1 + 1))" "$LOG_FILE"; }

# has_line <text> <fixed string> [end-of-line string]: true when a line of <text> contains the string (and, when
# given, ends with the second one). Reads all its input (no `grep -q` in a pipe: SIGPIPE + pipefail).
# The strings go through ENVIRON, not -v (which would expand backslashes in a logged path).
has_line() {
  HAS_LINE_N="$2" HAS_LINE_S="${3:-}" awk '
    BEGIN { n = ENVIRON["HAS_LINE_N"]; s = ENVIRON["HAS_LINE_S"] }
    index($0, n) && (s == "" || substr($0, length($0) - length(s) + 1) == s) { found = 1 }
    END { exit !found }' <<<"$1"
}

# wait_log <offset> <seconds> <fixed string> [end-of-line string]: true once a line appended after <offset> matches
# (has_line); false after <seconds>.
wait_log() {
  local offset="$1" needle="$3" suffix="${4:-}" deadline=$((SECONDS + $2))
  while :; do
    if has_line "$(log_since "$offset")" "$needle" "$suffix"; then return 0; fi
    (( SECONDS < deadline )) || return 1
    sleep 0.1
  done
}

start_log() {
  LOG_FILE="$MEASURE/$1.log"
  : >"$LOG_FILE"
  /usr/bin/log stream --predicate "subsystem == \"$SUBSYSTEM\"" >"$LOG_FILE" 2>&1 &
  LOG_PID=$!
  local deadline=$((SECONDS + WAIT_SECONDS))
  until grep -q 'Filtering the log data' "$LOG_FILE"; do
    (( SECONDS < deadline )) || die "log stream did not start"
    sleep 0.1
  done
  sleep 0.5
}

require_no_flypad() {
  local running
  running="$(pgrep -x FlyPad || true)"
  [[ -z "$running" ]] || die "FlyPad is already running (pid $(echo $running)); quit it first (this script quits only the app it launched)"
}

# launch <scenario> <idle release seconds> [app argument...]: fresh data dir, log stream, app; sets APP_PID.
launch() {
  local scenario="$1" release_s="$2" data="$MEASURE/$1-data"
  shift 2
  require_no_flypad
  rm -rf "$data"
  mkdir -p "$data"
  start_log "$scenario"
  open -n "$APP" --args -FlyPadDataDir "$data" -FlyPadNoHotkey YES -FlyPadShowWithoutKey YES \
    -FlyPadIdleReleaseSeconds "$release_s" "$@"
  local deadline=$((SECONDS + WAIT_SECONDS))
  until APP_PID="$(pgrep -x FlyPad | head -1)" && [[ -n "$APP_PID" ]]; do
    (( SECONDS < deadline )) || die "FlyPad did not start"
    sleep 0.1
  done
  wait_log 0 "$WAIT_SECONDS" "data dir=$data" || { result "launch FAIL: no 'data dir=' line"; return 1; }
  if ! wait_log 0 2 "hotkey skipped reason=FlyPadNoHotkey"; then
    result "launch FAIL: no 'hotkey skipped reason=FlyPadNoHotkey' line"
    return 1
  fi
  echo "==> FlyPad pid $APP_PID, data $data, log $LOG_FILE"
}

# sole_flypad <pid>: true when <pid> is the only running FlyPad. debug-send posts a distributed notification with no
# pid filter, so every running Debug FlyPad obeys it: every debug-send call goes through this check. Otherwise logs a
# FAIL line, sets FAILED=1 and returns 1.
sole_flypad() {
  local running
  running="$(pgrep -x FlyPad | tr '\n' ' ' || true)"
  running="${running% }"
  [[ -n "$1" && "$running" == "$1" ]] && return 0
  FAILED=1
  if [[ -z "$running" ]]; then
    result "FAIL: our FlyPad (pid ${1:-none}) is not running; refusing to send debug commands"
  else
    result "FAIL: another FlyPad is running (pids $running; ours ${1:-none}); refusing to send debug commands"
  fi
  return 1
}

# quit_app <pid>: debug-send quit (only when <pid> is the sole FlyPad), then SIGTERM, then SIGKILL; only this pid.
quit_app() {
  local pid="$1"
  if kill -0 "$pid" 2>/dev/null; then
    if sole_flypad "$pid"; then
      "$DEBUG_SEND" --wait quit >/dev/null 2>&1 || true
      local deadline=$((SECONDS + WAIT_SECONDS))
      while kill -0 "$pid" 2>/dev/null && (( SECONDS < deadline )); do sleep 0.2; done
    fi
    if kill -0 "$pid" 2>/dev/null; then kill "$pid" 2>/dev/null || true; sleep 2; fi
    if kill -0 "$pid" 2>/dev/null; then kill -9 "$pid" 2>/dev/null || true; fi
  fi
  if [[ "$APP_PID" == "$pid" ]]; then APP_PID=""; fi
  return 0
}

# send <batch file or command...>: debug-send --wait to $APP_PID; returns its exit code (0, 2 no done, 3 timeout in
# the app), or 4 without sending when another FlyPad is running (sole_flypad).
send_batch() { sole_flypad "$APP_PID" || return 4; "$DEBUG_SEND" --wait --batch "$1" >/dev/null 2>&1; }
send() { sole_flypad "$APP_PID" || return 4; "$DEBUG_SEND" --wait "$@" >/dev/null 2>&1; }

# footprint_mb <pid>: phys_footprint in MB, or the `top` MEM column (suffixed " (top)") when footprint cannot read it.
footprint_mb() {
  local pid="$1" out
  out="$(footprint -p "$pid" 2>/dev/null || true)"
  local mb
  mb="$(awk '/Footprint:/ {
      for (i = 1; i <= NF; i++) if ($i == "Footprint:") { n = $(i + 1); u = $(i + 2) }
      if (u == "B") n /= 1048576; else if (u == "KB") n /= 1024; else if (u == "GB") n *= 1024
      printf "%.1f", n; exit }' <<<"$out")"
  if [[ -n "$mb" ]]; then echo "$mb"; return; fi
  top -l 2 -stats pid,mem -pid "$pid" 2>/dev/null | awk -v pid="$pid" '
    $1 == pid { v = $2 }
    END {
      if (v == "") exit
      gsub(/[+-]$/, "", v); u = substr(v, length(v), 1); n = substr(v, 1, length(v) - 1) + 0
      if (u == "K") n /= 1024; else if (u == "G") n *= 1024; else if (u != "M") n = v / 1048576
      printf "%.1f (top)\n", n
    }'
}

alive() { kill -0 "$1" 2>/dev/null; }

webkit_pids() { pgrep -f '/com\.apple\.WebKit\.[A-Za-z.]*xpc/' | sort -n || true; }

# The WebContent pid of the latest `webview created|reloaded pid=N` line after offset $1.
webcontent_pid() {
  { log_since "$1" | grep -E 'webview (created|reloaded) pid=[0-9]+' || true; } | tail -1 | sed -E 's/.*pid=([0-9]+).*/\1/'
}

# flypad_webkit <before list> <webcontent pid>: FlyPad's live WebKit pids, plus WebContent. The WebKit services
# launchd runs in FlyPad's pid domain (`launchctl print pid/<pid>`, exact, no sudo); when it lists none, the WebKit
# processes that were not running before the first show (may include another app's that started meanwhile).
flypad_webkit() {
  local before="$1" wc="$2" p list
  list="$(launchctl print "pid/$APP_PID" 2>/dev/null \
    | awk '$1 ~ /^[0-9]+$/ && $1 > 0 && $NF ~ /^com\.apple\.WebKit\./ { print $1 }' || true)"
  if [[ -n "$list" ]]; then
    echo "    WebKit processes: from launchctl print pid/$APP_PID" >&2
  else
    list="$(comm -13 <(echo "$before") <(webkit_pids))"
    echo "    WebKit processes: launchctl listed none; new WebKit processes since the first show" >&2
  fi
  for p in $( { echo "$list"; echo "$wc"; } | sort -nu); do
    if alive "$p"; then echo "$p"; fi
  done
  return 0
}

# mem_report <label> <pids...>: prints one line per process and sets MEM_TOTAL (MB), MEM_WEBKIT (MB), MEM_NOTE.
# A pid that neither footprint nor top could read fails the scenario (FAILED=1): a total without it would pass wrongly.
mem_report() {
  local label="$1"; shift
  MEM_TOTAL=0; MEM_WEBKIT=0; MEM_NOTE=""
  local p mb name unread=""
  for p in "$@"; do
    mb="$(footprint_mb "$p")"
    name="$(ps -p "$p" -o comm= 2>/dev/null | sed 's#.*/##' || true)"
    if [[ -z "$mb" ]]; then unread+=" ${name:-?}[$p]"; continue; fi
    [[ "$mb" == *"(top)"* ]] && MEM_NOTE=" (some values from top: footprint could not read them)"
    echo "    $label: $name [$p] ${mb} MB"
    mb="${mb%% *}"
    MEM_TOTAL="$(awk -v a="$MEM_TOTAL" -v b="$mb" 'BEGIN { printf "%.1f", a + b }')"
    if [[ "$p" != "$APP_PID" ]]; then
      MEM_WEBKIT="$(awk -v a="$MEM_WEBKIT" -v b="$mb" 'BEGIN { printf "%.1f", a + b }')"
    fi
  done
  if [[ -n "$unread" ]]; then
    FAILED=1
    result "$label FAIL: memory unread (footprint and top returned nothing):$unread"
  fi
  return 0
}

# cpu_sample <pid> <seconds>: sets CPU_AVG (%), WAKEUPS (total) and WAKEUPS_PER_S (first sample skipped, as CmdTab).
cpu_sample() {
  local pid="$1" secs="$2" out
  echo "==> Sampling pid $pid for $secs s (top, 1 s interval)…"
  out="$(top -l "$((secs + 1))" -s 1 -c e -stats pid,cpu,idlew -pid "$pid" 2>/dev/null || true)"
  read -r CPU_AVG WAKEUPS WAKEUPS_PER_S < <(awk -v pid="$pid" -v secs="$secs" '
    function num(v) { gsub(/[+-]$/, "", v); return v + 0 }
    $1 == pid && NF >= 3 {
      n++
      if (n == 1) firstw = num($NF)
      else { cpu += $(NF - 1); ncpu++ }
      lastw = num($NF)
    }
    END {
      if (ncpu < 1) { print "nan nan nan"; exit }
      w = lastw - firstw
      printf "%.2f %d %.2f\n", cpu / ncpu, w, w / secs
    }' <<<"$out")
  [[ "$CPU_AVG" != nan ]] || { result "FAIL: no top samples (did FlyPad quit?)"; return 1; }
}

# check <name> <value> <op <=> <budget> <unit>: one result line; sets FAILED=1 on a miss.
check() {
  local name="$1" value="$2" budget="$3" unit="$4" ok
  ok="$(awk -v v="${value%% *}" -v b="$budget" 'BEGIN { print (v <= b) ? "ok" : "FAIL" }')"
  [[ "$ok" == ok ]] || FAILED=1
  result "$name: $value $unit (budget <= $budget $unit) $ok"
}

finish() {
  if [[ "$FAILED" == 0 ]]; then result "PASS"; return 0; fi
  result "FAIL"
  return 1
}

# MARK: Scenarios

scenario_idle() {
  SCENARIO=idle; FAILED=0
  launch idle "$SHORT_IDLE_RELEASE" || { finish; return 1; }
  cpu_sample "$APP_PID" "$IDLE_SECONDS" || { FAILED=1; finish; return 1; }
  mem_report "memory" "$APP_PID"
  check "FlyPad memory" "$MEM_TOTAL" "$IDLE_MEM_MAX_MB" MB
  check "avg CPU ($IDLE_SECONDS s)" "$CPU_AVG" "$IDLE_CPU_MAX_PCT" %
  result "idle wakeups: $WAKEUPS in $IDLE_SECONDS s ($WAKEUPS_PER_S/s, info)"
  if has_line "$(log_since 0)" 'webview created'; then
    FAILED=1; result "FlyPad WebKit process: web view created FAIL"
  else
    result "FlyPad WebKit process: none (no 'webview created' line) ok"
  fi
  quit_app "$APP_PID"
  stop_log
  finish
}

# make_idle_file: a new file at the root of $HOME (the plan wants one there, not in Desktop/Documents/Downloads),
# ending in .md so FlyPad opens it as Markdown. mktemp makes and fills a file only this run owns, then `mv -n` gives it
# the extension without replacing anything. Sets IDLE_FILE; returns 1 (FAIL line) when it cannot.
make_idle_file() {
  local base
  base="$(mktemp "$HOME/.flypad-measure-idle-XXXXXX")" || { result "FAIL: mktemp in $HOME"; return 1; }
  IDLE_FILE="$base"  # ours from now on: cleanup deletes it
  printf '# FlyPad idle measurement\n\nThis file is created and deleted by scripts/measure.sh.\n' >>"$base"
  if [[ -e "$base.md" || -L "$base.md" ]]; then
    remove_idle_file; result "FAIL: $base.md already exists"; return 1
  fi
  mv -n "$base" "$base.md" || true
  if [[ -e "$base" ]]; then
    remove_idle_file; result "FAIL: $base.md already exists"; return 1
  fi
  IDLE_FILE="$base.md"
}

# remove_idle_file: deletes the file make_idle_file made, and only that one.
remove_idle_file() {
  if [[ -n "$IDLE_FILE" ]]; then rm -f "$IDLE_FILE"; IDLE_FILE=""; fi
}

scenario_idle_file() {
  SCENARIO=idle-file; FAILED=0
  make_idle_file || { FAILED=1; finish; return 1; }
  launch idle-file "$SHORT_IDLE_RELEASE" || { remove_idle_file; finish; return 1; }
  local batch="$MEASURE/idle-file.batch" off
  # The fresh data dir has one untitled tab: close it, so the file tab is the only one.
  printf 'show\nopen %s\ncloseTab 0\nhide\n' "$IDLE_FILE" >"$batch"
  off="$(log_size)"
  if ! send_batch "$batch"; then
    remove_idle_file; FAILED=1; result "setup batch FAIL"; finish; return 1
  fi
  if ! wait_log "$off" "$WAIT_SECONDS" "watcher started paths=1"; then
    remove_idle_file; FAILED=1; result "FAIL: no 'watcher started paths=1' line"; finish; return 1
  fi
  if ! wait_log "$off" "$((SHORT_IDLE_RELEASE + WAIT_SECONDS))" "webview released"; then
    remove_idle_file; FAILED=1; result "FAIL: no 'webview released' line"; finish; return 1
  fi
  sleep 2
  local sampled=1
  cpu_sample "$APP_PID" "$IDLE_SECONDS" || sampled=0
  if (( sampled )); then
    mem_report "memory" "$APP_PID"
    check "avg CPU ($IDLE_SECONDS s)" "$CPU_AVG" "$IDLE_CPU_MAX_PCT" %
    check "idle wakeups/s ($WAKEUPS in $IDLE_SECONDS s)" "$WAKEUPS_PER_S" "$IDLE_FILE_WAKEUPS_PER_S" /s
    result "FlyPad memory: $MEM_TOTAL MB (info)"
  else
    FAILED=1
  fi
  if has_line "$(log_since "$off")" "reload path=" || has_line "$(log_since "$off")" "missing path="; then
    result "note: the watcher reacted during the run (info)"
  fi
  quit_app "$APP_PID"
  stop_log
  remove_idle_file
  finish
}

write_fixture_md() {
  local i
  {
    printf '# %s\n\n' "$2"
    for i in $(seq 1 30); do
      printf 'Paragraph %d of the FlyPad measurement fixture, with **bold**, *italic* and `code` text.\n\n' "$i"
    done
    printf '```swift\nlet answer = 42\nprint(answer)\n```\n'
  } >"$1"
}

write_fixture_code() {
  local i
  {
    printf '// %s\n' "$2"
    for i in $(seq 1 60); do printf 'let value%d = %d * 2 // fixture line %d\n' "$i" "$i" "$i"; done
  } >"$1"
}

scenario_open() {
  SCENARIO=open; FAILED=0
  local dir="$MEASURE/open-fixtures"
  rm -rf "$dir"; mkdir -p "$dir"
  write_fixture_md "$dir/note.md" "Open scenario"
  write_fixture_code "$dir/Sample.swift" "Open scenario"
  launch open "$SHORT_IDLE_RELEASE" -panelPinned YES || { finish; return 1; }
  local before off batch="$MEASURE/open.batch"
  before="$(webkit_pids)"
  # The fresh data dir's untitled tab is the third tab.
  printf 'show\nopen %s\nopen %s\n' "$dir/note.md" "$dir/Sample.swift" >"$batch"
  off="$(log_size)"
  local rc=0
  send_batch "$batch" || rc=$?
  if (( rc != 0 )); then FAILED=1; result "batch FAIL (debug-send exit $rc)"; finish; return 1; fi
  if ! wait_log "$off" "$WAIT_SECONDS" "webview created pid="; then
    FAILED=1; result "FAIL: no 'webview created pid=' line"; finish; return 1
  fi
  sleep 5
  local wc
  wc="$(webcontent_pid "$off")"
  # shellcheck disable=SC2046
  mem_report "memory" "$APP_PID" $(flypad_webkit "$before" "$wc")
  check "FlyPad + WebKit memory (3 tabs)$MEM_NOTE" "$MEM_TOTAL" "$OPEN_MEM_MAX_MB" MB
  result "WebKit part: $MEM_WEBKIT MB (info)"
  quit_app "$APP_PID"
  stop_log
  finish
}

scenario_soak() {
  SCENARIO=soak; FAILED=0
  local cycles=300
  if [[ "${1:-}" == "--cycles" ]]; then cycles="${2:-}"; fi
  [[ "$cycles" =~ ^[0-9]+$ ]] && (( cycles >= 1 )) || usage

  # Fixtures: 5 files, each with its fixed original next to it.
  local dir="$MEASURE/soak" i
  rm -rf "$dir"; mkdir -p "$dir"
  local names=(notes.md todo.md main.swift app.js readme.md)
  write_fixture_md "$dir/notes.md" "Notes"
  write_fixture_md "$dir/todo.md" "Todo"
  write_fixture_code "$dir/main.swift" "main.swift"
  write_fixture_code "$dir/app.js" "app.js"
  write_fixture_md "$dir/readme.md" "Readme"
  for i in "${names[@]}"; do cp "$dir/$i" "$dir/$i.orig"; done

  # The baseline goes only once this run's app is up: launch exits early (FlyPad already running) when the app an
  # earlier soak left for release still runs, and that release still needs its baseline.
  launch soak "$SOAK_IDLE_RELEASE" -panelPinned YES || { rm -f "$BASELINE_FILE"; finish; return 1; }
  rm -f "$BASELINE_FILE"
  sleep 3
  local base_mb
  base_mb="$(footprint_mb "$APP_PID")"; base_mb="${base_mb%% *}"
  result "post-launch baseline: pid $APP_PID FlyPad $base_mb MB"

  # Setup: open the 5 files, close the fresh data dir's untitled tab (index 0), so tabs 0-4 are the fixtures.
  local before off batch="$MEASURE/soak-setup.batch" rc=0
  before="$(webkit_pids)"
  { echo show; for i in "${names[@]}"; do echo "open $dir/$i"; done; echo "closeTab 0"; echo hide; } >"$batch"
  off="$(log_size)"
  send_batch "$batch" || rc=$?
  if (( rc != 0 )); then FAILED=1; result "setup batch FAIL (debug-send exit $rc)"; finish; return 1; fi
  if ! wait_log "$off" "$WAIT_SECONDS" "webview created pid="; then
    FAILED=1; result "setup FAIL: no 'webview created pid=' line"; finish; return 1
  fi
  if has_line "$(log_since "$off")" 'debug error' || has_line "$(log_since "$off")" 'debug timeout'; then
    FAILED=1; result "setup FAIL: $(log_since "$off" | grep -o 'debug \(error\|timeout\).*' | head -1)"; finish; return 1
  fi
  # The insert target (tab 4) as the app logged it.
  local target size
  target="$( { log_since "$off" | grep -o 'open path=.*/readme\.md tabId=' || true; } | tail -1 \
    | sed -E 's/^open path=(.*) tabId=$/\1/')"
  [[ -n "$target" ]] || { FAILED=1; result "setup FAIL: no 'open path=…readme.md' line"; finish; return 1; }
  size="$(stat -f %z "$dir/readme.md.orig")"

  # One cycle's batch: show, select every tab (evicting and re-opening editors), insert 2 KB in the last one.
  local text="" cycle_batch="$MEASURE/soak-cycle.batch"
  while (( ${#text} < 2048 )); do text+="soak insert keeps documents the same size "; done
  # 2048 bytes, ending in a non-space (DebugHooks trims the line).
  text="${text:0:2047}."
  { echo show; for i in 0 1 2 3 4; do echo "selectTab $i"; done; echo "insert $text"; } >"$cycle_batch"

  local sample_at=()
  if (( cycles >= 30 )); then sample_at+=(30); fi
  sample_at+=("$cycles")
  local mem30="" wc first_off="$off" started=$SECONDS c step
  echo "==> Soak: $cycles cycles, insert target $target ($size bytes)"
  for (( c = 1; c <= cycles; c++ )); do
    step=""
    off="$(log_size)"; rc=0
    send_batch "$cycle_batch" || rc=$?
    if (( rc != 0 )); then step="batch (debug-send exit $rc)"
    elif has_line "$(log_since "$off")" 'debug error'; then step="batch ($(log_since "$off" | grep -o 'debug error.*' | head -1))"
    elif ! wait_log "$off" "$WAIT_SECONDS" "wrote path=$target "; then step="wrote"
    fi
    if [[ -z "$step" ]]; then
      off="$(log_size)"; rc=0
      send hide || rc=$?
      if (( rc != 0 )); then step="hide (debug-send exit $rc)"
      elif ! wait_log "$off" "$WAIT_SECONDS" "panel hidden"; then step="hide"
      fi
    fi
    if [[ -z "$step" ]]; then
      off="$(log_size)"
      cp "$dir/readme.md.orig" "$dir/readme.md.tmp"
      mv -f "$dir/readme.md.tmp" "$dir/readme.md"
      wait_log "$off" "$WAIT_SECONDS" "reload path=$target bytes=" "bytes=$size" || step="reload"
    fi
    if [[ -n "$step" ]]; then
      FAILED=1
      result "cycle $c FAIL step=$step"
      finish
      return 1
    fi
    if [[ " ${sample_at[*]} " == *" $c "* ]]; then
      sleep 2
      wc="$(webcontent_pid "$first_off")"
      echo "==> cycle $c ($((SECONDS - started)) s)"
      # shellcheck disable=SC2046
      mem_report "cycle $c" "$APP_PID" $(flypad_webkit "$before" "$wc")
      result "cycle $c: FlyPad + WebKit $MEM_TOTAL MB, WebKit $MEM_WEBKIT MB$MEM_NOTE"
      if (( c == 30 )); then mem30="$MEM_WEBKIT"; fi
    elif (( c % 10 == 0 )); then
      echo "    cycle $c ($((SECONDS - started)) s)"
    fi
  done
  result "$cycles cycles in $((SECONDS - started)) s, no FAIL step"
  # Every cycle ran: hand the app to `release`, even if the growth budget fails.
  {
    echo "pid=$APP_PID"
    echo "baseline_mb=$base_mb"
    echo "webcontent_pid=$wc"
    echo "hidden_at=$(now)"
    echo "idle_release_s=$SOAK_IDLE_RELEASE"
  } >"$BASELINE_FILE"
  KEEP_APP=1
  result "app left running for release (pid $APP_PID, $BASELINE_FILE)"
  if awk -v a="${mem30:-1}" -v b="$MEM_WEBKIT" 'BEGIN { exit !(a + 0 <= 0 || b + 0 <= 0) }'; then
    FAILED=1
    result "WebKit memory: none sampled (cycle 30 ${mem30:-n/a} MB, cycle $cycles $MEM_WEBKIT MB) FAIL"
  elif [[ -n "$mem30" ]]; then
    local growth
    growth="$(awk -v a="$mem30" -v b="$MEM_WEBKIT" 'BEGIN { printf "%.1f", (a > 0) ? (b - a) * 100 / a : 0 }')"
    check "WebKit growth cycle 30 -> $cycles" "$growth" "$SOAK_GROWTH_MAX_PCT" %
  else
    result "WebKit growth: n/a (fewer than 30 cycles)"
  fi
  stop_log
  finish
}

scenario_release() {
  SCENARIO=release; FAILED=0; KEEP_APP=0
  if [[ ! -f "$BASELINE_FILE" ]]; then
    result "FAIL: no $BASELINE_FILE (run soak first; release never launches an app)"
    return 1
  fi
  local pid base_mb wc hidden_at
  pid="$(sed -n 's/^pid=//p' "$BASELINE_FILE")"
  base_mb="$(sed -n 's/^baseline_mb=//p' "$BASELINE_FILE")"
  wc="$(sed -n 's/^webcontent_pid=//p' "$BASELINE_FILE")"
  hidden_at="$(sed -n 's/^hidden_at=//p' "$BASELINE_FILE")"
  rm -f "$BASELINE_FILE"
  if [[ -z "$pid" ]] || ! alive "$pid" || [[ "$(ps -p "$pid" -o comm= | sed 's#.*/##')" != FlyPad ]]; then
    result "FAIL: soak's FlyPad (pid ${pid:-?}) is no longer running"
    return 1
  fi
  APP_PID="$pid"
  start_log release
  echo "==> Attached to pid $pid; waiting for 'webview released' (up to $RELEASE_WAIT_SECONDS s)…"
  # Released before this run started? One `log show` since the soak's last hide, then the stream.
  local earlier
  earlier="$(/usr/bin/log show --start "$hidden_at" --predicate "subsystem == \"$SUBSYSTEM\"" 2>/dev/null || true)"
  if has_line "$earlier" 'webview released'; then
    echo "    already released"
  elif ! wait_log 0 "$RELEASE_WAIT_SECONDS" "webview released"; then
    FAILED=1; result "FAIL: no 'webview released' line in $RELEASE_WAIT_SECONDS s"
  fi
  sleep 3
  mem_report "after release" "$pid"
  check "FlyPad after release vs baseline $base_mb MB$MEM_NOTE" "$MEM_TOTAL" \
    "$(awk -v b="$base_mb" -v d="$RELEASE_MAX_DELTA_MB" 'BEGIN { printf "%.1f", b + d }')" MB
  if [[ -n "$wc" ]] && alive "$wc"; then
    result "WebContent pid $wc still running (info)"
  else
    result "WebContent pid ${wc:-?} gone (info)"
  fi
  quit_app "$pid"
  stop_log
  finish
}

# After a scenario that stopped early: quit its app (not the one soak hands to release) and stop its log stream.
end_scenario() {
  if [[ -n "$APP_PID" && "$KEEP_APP" != 1 ]]; then quit_app "$APP_PID"; fi
  stop_log
}

scenario_all() {
  local status=0
  scenario_idle || status=1; end_scenario
  scenario_idle_file || status=1; end_scenario
  remove_idle_file
  scenario_open || status=1; end_scenario
  scenario_soak "$@" || status=1; end_scenario
  scenario_release || status=1; end_scenario
  SCENARIO=all
  if (( status == 0 )); then result "PASS"; else result "FAIL"; fi
  return "$status"
}

# MARK: Main

cmd="${1:-}"
case "$cmd" in
  idle|idle-file|open|soak|release|all) shift ;;
  -h|--help|help) usage 0 ;;
  *) usage ;;
esac
if [[ -e "$SCRATCH" && ! -O "$SCRATCH" ]]; then die "$SCRATCH is not owned by $(id -un); set SCRATCH to a folder of yours"; fi
mkdir -p "$MEASURE"
if [[ "$cmd" != release ]]; then resolve_app; fi
ensure_debug_send
FAILED=0
case "$cmd" in
  idle)      scenario_idle ;;
  idle-file) scenario_idle_file ;;
  open)      scenario_open ;;
  soak)      scenario_soak "$@" ;;
  release)   scenario_release ;;
  all)       scenario_all "$@" ;;
esac
