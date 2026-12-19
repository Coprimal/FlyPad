#!/usr/bin/env bash
#
# measure.sh — Check the Debug FlyPad against the Linux performance budget (README "Linux performance budget",
# spikes/decisions.md S5). Runs INSIDE the Linux test VM (copy it in with `vmpal cp`); it measures, it does not build.
#
#   measure.sh [all|idle|idle-file|open|soak] [--cycles N] [--bin <FlyPad executable>]
#
#   idle        60 s after launch, panel never opened: no WebKit process, FlyPad PSS <= 136 MB (skeleton + 25),
#               CPU <= 0.1 %, <= 1 wakeup/s.
#   idle-file   one real file tab, web view released (--idle-release-seconds 5): no WebKit process 10 s after
#               "webview released", FlyPad PSS <= 200 MB, 60 s CPU <= 0.1 %, <= 1 wakeup/s.
#   open        panel open with 3 tabs (all live): FlyPad + every WebKit process PSS <= 472 MB (363 x 1.3).
#   soak        300 cycles (show, selectTab 0-4, insert 2 KB, hide, the five documents restored from outside by
#               an atomic replace, new bytes each cycle so the tabs reload); WebKit PSS at the last cycle within +20 % of cycle 30; FlyPad PSS at the last cycle within
#               +15 MB of its PSS after the first release; then after the idle release: no WebKit process, PSS
#               <= 200 MB and within +15 MB of the first release. fd and thread counts at start and end are listed.
#
# Method: PSS from /proc/<pid>/smaps_rollup summed over FlyPad and every descendant process (WebKitWebProcess,
# WebKitNetworkProcess, their bwrap and xdg-dbus-proxy helpers); CPU from utime+stime in /proc/<pid>/stat over the
# window; wakeups = the voluntary_ctxt_switches delta per second over the FlyPad threads that exist at both ends. Stock tools only.
# Timings come from FlyPad's own log lines (tab ready click_to_placeholder_ms=, placeholder_to_content_ms=; DEBUGCMD shows
# are not clicks, so click_to_shown_ms is -1 there).
#
# Every scenario starts its own FlyPad as a transient user unit with --data-dir <fresh temp folder>, so the real
# FlyPad data is never read or written, and stops it again. It refuses to run when a FlyPad already runs (DEBUGCMD
# reaches the primary instance). All temp files live under one folder in $HOME that is removed on exit.
# Prints a markdown table (measured, budget, PASS/FAIL) and exits 1 on any FAIL, 2 on usage error or FlyPad running.
#
# Env: MEASURE_APP_ENV="A=1 B=2" (extra environment for the app, to try a fix), KEEP_WORK=1 (keep the temp folder and logs to look at a failure), FLYPAD_BIN (default ~/Downloads/flypad-perf/FlyPad), WINDOW (idle window in seconds, default 60).
set -uo pipefail
export LC_ALL=C

BIN="${FLYPAD_BIN:-$HOME/Downloads/flypad-perf/FlyPad}"
WINDOW="${WINDOW:-60}"
CYCLES=300
WHICH=all

# Budgets (README "Linux performance budget").
IDLE_PSS_MAX_MB=136
IDLE_RELEASED_PSS_MAX_MB=200
CPU_MAX_PCT=0.1
WAKEUPS_MAX=1
THREE_TABS_MAX_MB=472
SOAK_WEBKIT_GROWTH_MAX_PCT=20
SOAK_FLYPAD_DELTA_MAX_MB=15
RELEASE_CHILDREN_WAIT_S=10
INSERT_BYTES=2047

usage() { sed -n '3,25p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }

while (( $# )); do
  case "$1" in
    all|idle|idle-file|open|soak) WHICH="$1" ;;
    --cycles) shift; CYCLES="${1:-}"; [[ "$CYCLES" =~ ^[0-9]+$ ]] && (( CYCLES >= 1 )) || usage ;;
    --bin) shift; BIN="${1:-}" ;;
    *) usage ;;
  esac
  shift
done
[[ -x "$BIN" ]] || { echo "measure.sh: $BIN is not executable (set FLYPAD_BIN or --bin)" >&2; exit 2; }

export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}"
export DBUS_SESSION_BUS_ADDRESS="${DBUS_SESSION_BUS_ADDRESS:-unix:path=$XDG_RUNTIME_DIR/bus}"
# The DEBUGCMD client is a second FlyPad process: it needs the session's display variables.
for var in DISPLAY WAYLAND_DISPLAY XAUTHORITY; do
  if [[ -z "${!var:-}" ]]; then
    value="$(systemctl --user show-environment 2>/dev/null | sed -n "s/^$var=//p" | head -n 1)"
    [[ -n "$value" ]] && export "$var=$value"
  fi
done

if pgrep -x FlyPad >/dev/null 2>&1; then
  echo "measure.sh: a FlyPad is already running; stop it first (DEBUGCMD would reach it)" >&2
  exit 2
fi

# A locked or blanked screen throttles WebKit's painting (a show then waits ~13 s for its content), so the session must stay
# awake: the idle delay is set to 0 and the idle lock off for the run, and put back on exit.
IDLE_DELAY="$(gsettings get org.gnome.desktop.session idle-delay 2>/dev/null | awk '{ print $NF }')"
LOCK_ENABLED="$(gsettings get org.gnome.desktop.screensaver lock-enabled 2>/dev/null)"
[[ "$IDLE_DELAY" =~ ^[0-9]+$ ]] && gsettings set org.gnome.desktop.session idle-delay 0 2>/dev/null
[[ "$LOCK_ENABLED" == true ]] && gsettings set org.gnome.desktop.screensaver lock-enabled false 2>/dev/null
if [[ "$(loginctl show-session "$(loginctl list-sessions --no-legend | awk '/seat0/ { print $1; exit }')" -p LockedHint --value 2>/dev/null)" == yes ]]; then
  echo "measure.sh: the screen is locked (WebKit would not paint): unlock the session first (vmpal_sign_in)" >&2
  [[ "$IDLE_DELAY" =~ ^[0-9]+$ ]] && gsettings set org.gnome.desktop.session idle-delay "$IDLE_DELAY" 2>/dev/null
  [[ "$LOCK_ENABLED" == true ]] && gsettings set org.gnome.desktop.screensaver lock-enabled true 2>/dev/null
  [[ "$LOCK_ENABLED" == true ]] && gsettings set org.gnome.desktop.screensaver lock-enabled true 2>/dev/null
  exit 2
fi

WORK="$(mktemp -d "$HOME/.flypad-measure.XXXXXX")"
UNIT=""
APP_PID=""
LOG=""
ROWS=()
FAILED=0
CLK="$(getconf CLK_TCK)"

stop_app() {
  if [[ -n "$UNIT" ]]; then
    systemctl --user stop "$UNIT" >/dev/null 2>&1 || true
    systemctl --user reset-failed "$UNIT" >/dev/null 2>&1 || true
    UNIT=""
  fi
  APP_PID=""
}
cleanup() {
  stop_app
  [[ "$IDLE_DELAY" =~ ^[0-9]+$ ]] && gsettings set org.gnome.desktop.session idle-delay "$IDLE_DELAY" 2>/dev/null
  [[ "$LOCK_ENABLED" == true ]] && gsettings set org.gnome.desktop.screensaver lock-enabled true 2>/dev/null
  if [[ "${KEEP_WORK:-}" == 1 ]]; then echo "measure: kept $WORK" >&2
  elif [[ -n "$WORK" && "$WORK" == "$HOME"/.flypad-measure.?????? ]]; then rm -rf -- "$WORK"
  fi
}
trap cleanup EXIT
trap 'exit 130' INT TERM

note() { echo "==> $*" >&2; }

# row <scenario> <metric> <measured> <budget> <PASS|FAIL|INFO>
row() {
  ROWS+=("| $1 | $2 | $3 | $4 | $5 |")
  [[ "$5" == FAIL ]] && FAILED=1
  note "$1: $2 = $3 (budget $4) $5"
}
# check_max <scenario> <metric> <value> <max> <unit>: PASS when value <= max.
check_max() {
  local verdict=FAIL
  awk -v a="$3" -v b="$4" 'BEGIN { exit !(a + 0 <= b + 0) }' && verdict=PASS
  row "$1" "$2" "$3 $5" "<= $4 $5" "$verdict"
}

# --- /proc readers --------------------------------------------------------------------------------------------

kb_to_mb() { awk -v k="$1" 'BEGIN { printf "%.1f", k / 1024 }'; }

# tree <pid>: pid and every descendant (children of the app and of its sandbox helpers).
tree() {
  ps -e -o pid=,ppid= | awk -v root="$1" '
    { parent[$1] = $2; pids[n++] = $1 }
    END {
      keep[root] = 1; changed = 1
      while (changed) {
        changed = 0
        for (i = 0; i < n; i++) { p = pids[i]; if (!(p in keep) && (parent[p] in keep)) { keep[p] = 1; changed = 1 } }
      }
      for (p in keep) print p
    }'
}
pss_kb() { awk '/^Pss:/ { print $2; exit }' "/proc/$1/smaps_rollup" 2>/dev/null || true; }
sum_pss_kb() {
  local total=0 p v
  for p in "$@"; do v="$(pss_kb "$p")"; [[ -n "$v" ]] && total=$((total + v)); done
  echo "$total"
}
# ticks <pid>: utime + stime; the comm field may hold spaces, so cut at the last ")".
ticks() {
  local s
  s="$(cat "/proc/$1/stat" 2>/dev/null)" || { echo 0; return; }
  s="${s##*) }"
  awk '{ print $12 + $13 }' <<<"$s"
}
sum_ticks() {
  local total=0 p
  for p in "$@"; do total=$((total + $(ticks "$p"))); done
  echo "$total"
}
# switches <pid>: "tid voluntary_ctxt_switches" per thread of the process.
switches() {
  local t
  for t in /proc/"$1"/task/*; do
    awk -v tid="${t##*/}" '/^voluntary_ctxt_switches:/ { print tid, $2 }' "$t/status" 2>/dev/null
  done
}
# switch_delta <before> <after>: the sum of the increases of the threads present in both (threads that ended are ignored).
switch_delta() {
  awk 'NR == FNR { before[$1] = $2; next } ($1 in before) { n += $2 - before[$1] } END { print n + 0 }' <(echo "$1") <(echo "$2")
}
fd_count() { ls "/proc/$1/fd" 2>/dev/null | wc -l; }
thread_count() { awk '/^Threads:/ { print $2 }' "/proc/$1/status" 2>/dev/null; }
alive() { [[ -n "$1" && -d "/proc/$1" ]]; }

# webkit_count <pids...>: the processes that are not GTK's image loader helpers (glycin: a bwrap and a loader that GTK starts
# for the logo and keeps), i.e. WebKit's web and network processes and their bwrap / xdg-dbus-proxy helpers.
webkit_count() {
  local p n=0
  for p in "$@"; do
    grep -qa glycin "/proc/$p/cmdline" 2>/dev/null || n=$((n + 1))
  done
  echo "$n"
}

# snapshot: sets OWN_KB, KIDS_KB (every descendant), NPROC (processes in the tree) and WKPROC (WebKit's) from the app's tree now.
snapshot() {
  local pids kids
  pids="$(tree "$APP_PID")"
  kids="$(grep -vx "$APP_PID" <<<"$pids" || true)"
  OWN_KB="$(pss_kb "$APP_PID")"; OWN_KB="${OWN_KB:-0}"
  # shellcheck disable=SC2086
  KIDS_KB="$( [[ -n "$kids" ]] && sum_pss_kb $kids || echo 0 )"
  NPROC="$(wc -l <<<"$pids" | tr -d ' ')"
  # shellcheck disable=SC2086
  WKPROC="$( [[ -n "$kids" ]] && webkit_count $kids || echo 0 )"
}

# window <seconds> <tree|own>: sets CPU_PCT (of one core) and WAKEUPS (per second) over the window.
window() {
  local secs="$1" scope="$2" pids t0 t1 w0 w1
  pids="$APP_PID"; [[ "$scope" == tree ]] && pids="$(tree "$APP_PID" | tr '\n' ' ')"
  # shellcheck disable=SC2086
  t0="$(sum_ticks $pids)"; w0="$(switches "$APP_PID")"
  sleep "$secs"
  alive "$APP_PID" || { CPU_PCT=-1; WAKEUPS=-1; return 1; }
  # shellcheck disable=SC2086
  t1="$(sum_ticks $pids)"; w1="$(switches "$APP_PID")"
  CPU_PCT="$(awk -v a="$t0" -v b="$t1" -v c="$CLK" -v s="$secs" 'BEGIN { printf "%.3f", (b - a) / c / s * 100 }')"
  WAKEUPS="$(awk -v n="$(switch_delta "$w0" "$w1")" -v s="$secs" 'BEGIN { printf "%.2f", n / s }')"
}

# --- app control ----------------------------------------------------------------------------------------------

log_size() { stat -c %s "$LOG" 2>/dev/null || echo 0; }
log_since() { tail -c "+$(($1 + 1))" "$LOG" 2>/dev/null || true; }
# wait_log <offset> <seconds> <fixed string>: 0 when the line shows up.
wait_log() {
  local end=$((SECONDS + $2))
  while (( SECONDS <= end )); do
    grep -qF -- "$3" < <(log_since "$1") && return 0
    alive "$APP_PID" || return 1
    sleep 0.2
  done
  return 1
}

# launch <name> <idle-release-seconds>: the Debug app in a transient user unit, with a fresh data dir.
launch() {
  local name="$1" release="$2"
  DATA="$WORK/data-$name"; mkdir -p "$DATA"
  LOG="$WORK/$name.log"; : >"$LOG"
  UNIT="flypad-measure-$name-$$"
  local setenv=() item
  for item in ${MEASURE_APP_ENV:-}; do setenv+=("--setenv=$item"); done
  systemd-run --user --quiet --collect --unit "$UNIT" -p "StandardError=append:$LOG" -p "StandardOutput=append:$LOG" "${setenv[@]}" \
    "$BIN" --data-dir "$DATA" --no-hotkey --show-without-focus --idle-release-seconds "$release" >/dev/null \
    || { note "systemd-run failed"; return 1; }
  local end=$((SECONDS + 30))
  while (( SECONDS <= end )); do
    grep -qF "started pid=" "$LOG" 2>/dev/null && break
    sleep 0.2
  done
  APP_PID="$(systemctl --user show -p MainPID --value "$UNIT" 2>/dev/null)"
  if [[ -z "$APP_PID" || "$APP_PID" == 0 ]] || ! alive "$APP_PID" || ! grep -qF "started pid=" "$LOG"; then
    note "FlyPad did not start: $(tail -n 3 "$LOG" | tr '\n' '|')"
    return 1
  fi
  sleep 3   # let the first frame, the tray registration and the JIT settle
}

# send <cmd>...: one DEBUGCMD batch, waits until it is done (exit 0).
send() {
  local batch="" c
  for c in "$@"; do batch+="$c"$'\n'; done
  timeout 90 "$BIN" --debug "$batch" --wait >/dev/null 2>>"$LOG"
}

# --- fixtures -------------------------------------------------------------------------------------------------

md_fixture() {
  { printf '# %s\n\n' "$2"; for i in $(seq 1 40); do printf 'Line %d of the measurement fixture, a sentence of ordinary length.\n\n' "$i"; done; } >"$1"
}
code_fixture() {
  { printf '// %s\n' "$2"; for i in $(seq 1 60); do printf 'let value%d = %d // a line of the measurement fixture\n' "$i" "$i"; done; } >"$1"
}

# --- scenarios ------------------------------------------------------------------------------------------------

scenario_idle() {
  note "idle: WebView never created, ${WINDOW} s"
  launch idle 5 || { row idle "launch" "failed" "-" FAIL; return; }
  window "$WINDOW" own || { row idle "app alive for the window" "no" "yes" FAIL; return; }
  snapshot
  row idle "WebKit processes" "$WKPROC" "0" "$([[ $WKPROC -eq 0 ]] && echo PASS || echo FAIL)"
  check_max idle "FlyPad PSS (before the first panel open)" "$(kb_to_mb "$OWN_KB")" "$IDLE_PSS_MAX_MB" MB
  check_max idle "CPU over ${WINDOW} s" "$CPU_PCT" "$CPU_MAX_PCT" %
  check_max idle "wakeups (voluntary ctxt switches)" "$WAKEUPS" "$WAKEUPS_MAX" "/s"
  stop_app
}

scenario_idle_file() {
  note "idle-file: one real file tab, web view released, ${WINDOW} s"
  local file="$WORK/idle-note.md"
  md_fixture "$file" "Idle file"
  launch idlefile 5 || { row idle-file "launch" "failed" "-" FAIL; return; }
  local off; off="$(log_size)"
  send "show" "open $file" "hide" || { row idle-file "DEBUGCMD batch" "failed" "ok" FAIL; stop_app; return; }
  if ! wait_log "$off" 60 "webview released"; then
    row idle-file "webview released within 60 s" "no" "yes" FAIL; stop_app; return
  fi
  sleep "$RELEASE_CHILDREN_WAIT_S"
  snapshot
  row idle-file "WebKit processes ${RELEASE_CHILDREN_WAIT_S} s after release" "$WKPROC" "0" "$([[ $WKPROC -eq 0 ]] && echo PASS || echo FAIL)"
  check_max idle-file "FlyPad PSS (post-first-use baseline)" "$(kb_to_mb "$OWN_KB")" "$IDLE_RELEASED_PSS_MAX_MB" MB
  window "$WINDOW" tree || { row idle-file "app alive for the window" "no" "yes" FAIL; return; }
  check_max idle-file "CPU over ${WINDOW} s" "$CPU_PCT" "$CPU_MAX_PCT" %
  check_max idle-file "wakeups (voluntary ctxt switches)" "$WAKEUPS" "$WAKEUPS_MAX" "/s"
  stop_app
}

scenario_open() {
  note "open: panel open, 3 tabs"
  local md="$WORK/open-note.md" code="$WORK/open-code.swift"
  md_fixture "$md" "Open"; code_fixture "$code" "open-code.swift"
  launch open 600 || { row open "launch" "failed" "-" FAIL; return; }
  local off; off="$(log_size)"
  if ! send "show" "open $md" "open $code" "selectTab 0" "selectTab 1" "selectTab 2"; then
    row open "DEBUGCMD batch" "failed" "ok" FAIL; stop_app; return
  fi
  sleep 3
  snapshot
  local total=$((OWN_KB + KIDS_KB))
  row open "processes (tree, glycin helpers included)" "$NPROC" "-" INFO
  row open "FlyPad PSS" "$(kb_to_mb "$OWN_KB") MB" "-" INFO
  row open "WebKit PSS (all children)" "$(kb_to_mb "$KIDS_KB") MB" "-" INFO
  check_max open "total PSS, 3 tabs" "$(kb_to_mb "$total")" "$THREE_TABS_MAX_MB" MB
  local ph
  ph="$(log_since "$off" | grep -o 'tab ready .*' | grep -o 'click_to_placeholder_ms=[0-9.-]*\|placeholder_to_content_ms=[0-9.-]*' | tr '\n' ' ')"
  row open "tab ready timings (ms, cold)" "${ph:-n/a}" "-" INFO
  stop_app
}

scenario_soak() {
  note "soak: $CYCLES cycles"
  local dir="$WORK/soak" names=(notes.md todo.md main.swift app.js readme.md) n
  mkdir -p "$dir"
  md_fixture "$dir/notes.md" "Notes"; md_fixture "$dir/todo.md" "Todo"
  code_fixture "$dir/main.swift" "main.swift"; code_fixture "$dir/app.js" "app.js"
  md_fixture "$dir/readme.md" "Readme"
  for n in "${names[@]}"; do cp "$dir/$n" "$dir/$n.orig"; done
  local target="$dir/readme.md"

  launch soak 8 || { row soak "launch" "failed" "-" FAIL; return; }
  local open_cmds=() off
  for n in "${names[@]}"; do open_cmds+=("open $dir/$n"); done
  off="$(log_size)"
  # The fresh data dir starts with one empty untitled tab (index 0): close it so tabs 0-4 are the fixtures.
  if ! send "show" "${open_cmds[@]}" "closeTab 0" "selectTab 0" "hide"; then
    row soak "setup batch" "failed" "ok" FAIL; stop_app; return
  fi
  if ! wait_log "$off" 60 "webview released"; then
    row soak "first webview release" "no" "yes" FAIL; stop_app; return
  fi
  sleep "$RELEASE_CHILDREN_WAIT_S"
  snapshot
  local r1_kb="$OWN_KB"
  row soak "FlyPad PSS after the first release (baseline)" "$(kb_to_mb "$r1_kb") MB" "-" INFO
  row soak "WebKit processes after the first release" "$WKPROC" "0" "$([[ $WKPROC -eq 0 ]] && echo PASS || echo FAIL)"

  local text="" cycle_cmds
  while (( ${#text} < INSERT_BYTES )); do text+="soak insert keeps documents the same size "; done
  text="${text:0:INSERT_BYTES-1}."
  cycle_cmds=("show" "selectTab 0" "selectTab 1" "selectTab 2" "selectTab 3" "selectTab 4" "newTab" "insert $text")

  local c step delta="" size bytes started=$SECONDS
  local start_fd start_thr start_pss end_fd end_thr end_pss w30_kb="" w_last_kb="" own_last_kb=""
  for (( c = 1; c <= CYCLES; c++ )); do
    step=""
    off="$(log_size)"
    send "${cycle_cmds[@]}" || step="show/select/insert batch"
    if [[ -z "$step" ]]; then
      # The insert goes into a fresh untitled tab (tab 5): a file tab keeps unsaved edits as a draft that no external change
      # replaces, so inserting into the fixtures would grow them by 2 KB a cycle. The tab is closed again (its text goes to the
      # trash, as a user's would) in the same batch as the hide.
      wait_log "$off" 10 "changed tab=" || step="no changed line after the insert"
      if [[ -z "$step" ]]; then
        bytes="$(log_since "$off" | grep -o 'changed tab=[^ ]* rev=[0-9]* bytes=[0-9]*' | tail -n 1 | sed 's/.*bytes=//')"
        if [[ -z "$delta" ]]; then delta="$bytes"; fi
        [[ "$bytes" == "$delta" ]] || step="the insert made a $bytes byte document, expected $delta"
      fi
    fi
    if [[ -z "$step" && ( $c -eq 30 || $c -eq CYCLES ) ]]; then
      sleep 1; snapshot
      if (( c == 30 )); then w30_kb="$KIDS_KB"; fi
      if (( c == CYCLES )); then w_last_kb="$KIDS_KB"; own_last_kb="$OWN_KB"; fi
      note "cycle $c: FlyPad $(kb_to_mb "$OWN_KB") MB, WebKit $(kb_to_mb "$KIDS_KB") MB, $NPROC processes ($((SECONDS - started)) s)"
    fi
    if [[ -z "$step" && $c -eq 1 ]]; then
      sleep 1
      start_fd="$(fd_count "$APP_PID")"; start_thr="$(thread_count "$APP_PID")"; start_pss="$(pss_kb "$APP_PID")"
    fi
    if [[ -z "$step" ]]; then
      off="$(log_size)"
      send "closeTab 5" "hide" || step="closeTab 5 and hide"
    fi
    if [[ -z "$step" ]]; then
      # Restore from outside, as a sync tool would: each document is replaced atomically by its original plus a revision line,
      # so its bytes differ from what FlyPad last read and the tabs reload (identical bytes would be ignored).
      for n in "${names[@]}"; do
        { cat "$dir/$n.orig"; printf '\nrevision %d\n' "$c"; } >"$dir/$n.tmp" && mv -f "$dir/$n.tmp" "$dir/$n" || step="restore"
      done
    fi
    if [[ -z "$step" ]] && (( c % 100 == 0 && c < CYCLES )); then
      # Let the release (and the re-creation on the next show) happen inside the soak too.
      wait_log "$off" 60 "webview released" || step="webview released (cycle $c)"
      sleep 2
    fi
    if [[ -n "$step" ]]; then
      row soak "cycle $c" "step failed: $step" "no failed step" FAIL
      alive "$APP_PID" || row soak "app alive" "no (crashed or quit)" "yes" FAIL
      stop_app; return
    fi
    (( c % 25 == 0 )) && note "cycle $c ($((SECONDS - started)) s) $(awk '/^Pss:|^Pss_Anon|^Pss_File|^Pss_Shmem/ { printf "%s %.1f ", $1, $2 / 1024 }' "/proc/$APP_PID/smaps_rollup")"
  done
  row soak "cycles completed" "$CYCLES in $((SECONDS - started)) s, insert delta $delta bytes" "$CYCLES" PASS

  if [[ -n "$w30_kb" && -n "$w_last_kb" ]]; then
    local growth
    growth="$(awk -v a="$w30_kb" -v b="$w_last_kb" 'BEGIN { printf "%.1f", (a > 0) ? (b - a) * 100 / a : 0 }')"
    row soak "WebKit PSS cycle 30 / cycle $CYCLES" "$(kb_to_mb "$w30_kb") / $(kb_to_mb "$w_last_kb") MB" "-" INFO
    check_max soak "WebKit PSS growth cycle 30 -> $CYCLES" "$growth" "$SOAK_WEBKIT_GROWTH_MAX_PCT" %
  else
    row soak "WebKit PSS growth" "needs >= 30 cycles" "-" INFO
  fi
  if [[ -n "$own_last_kb" ]]; then
    check_max soak "FlyPad PSS at cycle $CYCLES minus first-release baseline" "$(kb_to_mb $((own_last_kb - r1_kb)))" "$SOAK_FLYPAD_DELTA_MAX_MB" MB
  fi

  # Were the fixtures reloaded from outside every cycle? The last restore wrote revision $CYCLES: an insert into tab 4 must give
  # a document of exactly that file plus the insert (a tab that never reloaded would be an older revision).
  off="$(log_size)"
  if send "show" "selectTab 4" "insert $text" && wait_log "$off" 10 "changed tab="; then
    bytes="$(log_since "$off" | grep -o 'changed tab=[^ ]* rev=[0-9]* bytes=[0-9]*' | tail -n 1 | sed 's/.*bytes=//')"
    size="$(stat -c %s "$target")"
    row soak "tabs reloaded from outside (document - file bytes after the insert)" "$((bytes - size)) bytes" "$INSERT_BYTES bytes" "$([[ $((bytes - size)) -eq $INSERT_BYTES ]] && echo PASS || echo FAIL)"
  else
    row soak "tabs reloaded from outside" "no insert" "$INSERT_BYTES bytes" FAIL
  fi
  send "hide" || row soak "final hide" "failed" "ok" FAIL

  # After the idle release: the last hide armed the one-shot timeout.
  end=$((SECONDS + 60))
  while (( SECONDS <= end )); do
    snapshot; [[ "$WKPROC" == 0 ]] && break
    sleep 1
  done
  sleep "$RELEASE_CHILDREN_WAIT_S"
  snapshot
  end_fd="$(fd_count "$APP_PID")"; end_thr="$(thread_count "$APP_PID")"; end_pss="$(pss_kb "$APP_PID")"
  row soak "WebKit processes after the final release" "$WKPROC" "0" "$([[ $WKPROC -eq 0 ]] && echo PASS || echo FAIL)"
  check_max soak "FlyPad PSS after the final release" "$(kb_to_mb "$OWN_KB")" "$IDLE_RELEASED_PSS_MAX_MB" MB
  check_max soak "FlyPad PSS after the final release minus first-release baseline" "$(kb_to_mb $((OWN_KB - r1_kb)))" "$SOAK_FLYPAD_DELTA_MAX_MB" MB
  row soak "leak watch: PSS (cycle 1 alive / final released)" "$(kb_to_mb "$start_pss") / $(kb_to_mb "$end_pss") MB" "-" INFO
  row soak "leak watch: fds (cycle 1 / final)" "$start_fd / $end_fd" "-" INFO
  row soak "leak watch: threads (cycle 1 / final)" "$start_thr / $end_thr" "-" INFO
  local key timing
  for key in click_to_placeholder_ms placeholder_to_content_ms; do
    timing="$(grep -o "tab ready .*" "$LOG" | grep -o "$key=[0-9.]*" | cut -d= -f2 | sort -n \
      | awk '{ a[NR] = $1 } END { if (NR) printf "n=%d median=%s max=%s ms", NR, a[int((NR + 1) / 2)], a[NR] }')"
    row soak "$key over the soak (tab ready lines)" "${timing:-n/a}" "-" INFO
  done
  stop_app
}

# --- run ------------------------------------------------------------------------------------------------------

case "$WHICH" in
  all)       scenario_idle; scenario_idle_file; scenario_open; scenario_soak ;;
  idle)      scenario_idle ;;
  idle-file) scenario_idle_file ;;
  open)      scenario_open ;;
  soak)      scenario_soak ;;
esac

echo
echo "| Scenario | Metric | Measured | Budget | Result |"
echo "| --- | --- | --- | --- | --- |"
printf '%s\n' "${ROWS[@]}"
echo
if (( FAILED )); then echo "measure: FAIL"; exit 1; fi
echo "measure: PASS"
