#!/usr/bin/env bash
set -euo pipefail

# Isolated macOS launcher for the copied SlayTheSpire2.app (v0.114.0).
# Never touches Steam's installation or the user's real Application Support data.
# All created/written/deleted paths must resolve (segment-by-segment POSIX symlink expansion)
# strictly inside ~/.local/share/sls2/live/ without root symlink migration.

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "ERROR: run_live_macos.sh only supports macOS (Darwin)." >&2
  exit 1
fi

# Pre-rename variables (LiveBridge -> Modelib) fail closed instead of being silently ignored.
LEGACY_ENV=""
for old in $(env | grep -oE '^(ADPORT_LIVE_[A-Za-z0-9_]*|ADPORT_PUBLIC_ENGINE)=' | tr -d '=' | sort || true); do
  case "$old" in
    ADPORT_LIVE_CATALOG_DIR) new=MODELIB_AD_CATALOG_DIR ;;
    ADPORT_PUBLIC_ENGINE) new='(none: unset it, the encoder is vendored)' ;;
    *) new="MODELIB_${old#ADPORT_LIVE_}" ;;
  esac
  LEGACY_ENV+="$old -> $new; "
done
if [[ -n "$LEGACY_ENV" ]]; then
  echo "ERROR: pre-rename environment variables are set (LiveBridge is now Modelib); use the new names (unset the old ones first): $LEGACY_ENV" >&2
  exit 1
fi

RAW_PW_HOME="$(python3 -c 'import os, pwd; print(pwd.getpwuid(os.getuid()).pw_dir)')"
REAL_HOME="$(python3 -c 'import os, pwd; print(os.path.realpath(pwd.getpwuid(os.getuid()).pw_dir))')"
TRUSTED_LIVE_ROOT="$REAL_HOME/.local/share/sls2/live"

LIVE_ROOT="${MODELIB_ROOT:-$TRUSTED_LIVE_ROOT}"
ISOLATED_HOME="$LIVE_ROOT/home"
START_PROFILE_DIR="$LIVE_ROOT/start-profile"
START_PROFILE_PROGRESS="$START_PROFILE_DIR/progress.save"
APP_BUNDLE="${MODELIB_APP:-$LIVE_ROOT/v0.114.0/SlayTheSpire2.app}"
EXEC_BIN="$APP_BUNDLE/Contents/MacOS/Slay the Spire 2"
RELEASE_INFO="$APP_BUNDLE/Contents/Resources/release_info.json"
MOD_DIR="$APP_BUNDLE/Contents/MacOS/mods/Modelib"
LEGACY_MOD_DIR="$APP_BUNDLE/Contents/MacOS/mods/LiveBridge"
PID_FILE="$LIVE_ROOT/live_client.pid"
LOG_DIR="$LIVE_ROOT/logs"
LOG_FILE="${MODELIB_LOG:-$LOG_DIR/godot-live.log}"
STDOUT_LOG="$LOG_DIR/stdout.log"
PORT="${MODELIB_PORT:-8765}"
RESOLUTION="${MODELIB_RESOLUTION:-1280x720}"
CATALOG_DIR="${MODELIB_AD_CATALOG_DIR:-$REAL_HOME/workspace/sts2-ai-artifacts/alphadefect-public/game-v0.114.0/engine/catalog}"

ACCT_DIR="$ISOLATED_HOME/Library/Application Support/SlayTheSpire2/default/1"
SETTINGS_FILE="$ACCT_DIR/settings.save"
SETTINGS_TMP_FILE="$ACCT_DIR/settings.save.tmp"
SETTINGS_BACKUP_FILE="$ACCT_DIR/settings.save.backup"
SETTINGS_BACKUP_TMP_FILE="$ACCT_DIR/settings.save.backup.tmp"
PROFILE_SAVES_DIR="$ACCT_DIR/modded/profile1/saves"
PREFS_FILE="$PROFILE_SAVES_DIR/prefs.save"
PREFS_TMP_FILE="$PROFILE_SAVES_DIR/prefs.save.tmp"
PREFS_BACKUP_FILE="$PROFILE_SAVES_DIR/prefs.save.backup"
PREFS_BACKUP_TMP_FILE="$PROFILE_SAVES_DIR/prefs.save.backup.tmp"
PROGRESS_FILE="$PROFILE_SAVES_DIR/progress.save"
PROGRESS_TMP_FILE="$PROFILE_SAVES_DIR/progress.save.tmp"
PROGRESS_BACKUP_FILE="$PROFILE_SAVES_DIR/progress.save.backup"
PROGRESS_BACKUP_TMP_FILE="$PROFILE_SAVES_DIR/progress.save.backup.tmp"
CURRENT_RUN_FILE="$PROFILE_SAVES_DIR/current_run.save"
CURRENT_RUN_TMP_FILE="$PROFILE_SAVES_DIR/current_run.save.tmp"
CURRENT_RUN_BACKUP_FILE="$PROFILE_SAVES_DIR/current_run.save.backup"
CURRENT_RUN_BACKUP_TMP_FILE="$PROFILE_SAVES_DIR/current_run.save.backup.tmp"
HISTORY_DIR="$PROFILE_SAVES_DIR/history"
HISTORY_PROBE_FILE="$HISTORY_DIR/.isolation_probe"

# Verify EVERY path that could be created, written, or deleted resolves inside TRUSTED_LIVE_ROOT
# BEFORE touching the filesystem at all. Resolves symlinks segment-by-segment BEFORE applying '..'
# (POSIX kernel semantics), rejects root symlink migration, and fails closed on any permission/IO error.
verify_isolated_targets_before_write() {
  python3 - "$RAW_PW_HOME" "$REAL_HOME" "$TRUSTED_LIVE_ROOT" "$LIVE_ROOT" \
    "$ISOLATED_HOME" \
    "$START_PROFILE_DIR" \
    "$START_PROFILE_PROGRESS" \
    "$APP_BUNDLE" \
    "$EXEC_BIN" \
    "$MOD_DIR" \
    "$MOD_DIR/Modelib.dll" \
    "$MOD_DIR/Modelib.json" \
    "$LEGACY_MOD_DIR" \
    "$LEGACY_MOD_DIR/LiveBridge.dll" \
    "$LEGACY_MOD_DIR/LiveBridge.json" \
    "$PID_FILE" \
    "$LOG_DIR" \
    "$LOG_FILE" \
    "$STDOUT_LOG" \
    "$ACCT_DIR" \
    "$SETTINGS_FILE" \
    "$SETTINGS_TMP_FILE" \
    "$SETTINGS_BACKUP_FILE" \
    "$SETTINGS_BACKUP_TMP_FILE" \
    "$PROFILE_SAVES_DIR" \
    "$PREFS_FILE" \
    "$PREFS_TMP_FILE" \
    "$PREFS_BACKUP_FILE" \
    "$PREFS_BACKUP_TMP_FILE" \
    "$PROGRESS_FILE" \
    "$PROGRESS_TMP_FILE" \
    "$PROGRESS_BACKUP_FILE" \
    "$PROGRESS_BACKUP_TMP_FILE" \
    "$CURRENT_RUN_FILE" \
    "$CURRENT_RUN_TMP_FILE" \
    "$CURRENT_RUN_BACKUP_FILE" \
    "$CURRENT_RUN_BACKUP_TMP_FILE" \
    "$HISTORY_DIR" \
    "$HISTORY_PROBE_FILE" \
    "$@" <<'PY'
import errno
import os
import stat
import sys

raw_pw_home = sys.argv[1]
real_home = sys.argv[2]
trusted_raw = sys.argv[3]
live_root_raw = sys.argv[4]
targets = sys.argv[5:]

def resolve_posix_physical(raw_path: str, depth: int = 0, allow_final_symlink: bool = False) -> str:
    if depth > 40:
        raise RuntimeError(f"symlink loop while resolving {raw_path!r}")
    if not raw_path or not raw_path.startswith("/"):
        raise RuntimeError(f"path must be absolute: {raw_path!r}")
    raw_segments = [s for s in raw_path.split("/") if s != ""]
    cur = "/"
    nonexistent_tail = False
    for idx, seg in enumerate(raw_segments):
        is_last = idx == len(raw_segments) - 1
        if seg == ".":
            continue
        if seg == "..":
            if nonexistent_tail:
                raise RuntimeError(f"refusing '..' after non-existent path component in {raw_path!r}")
            cur = os.path.dirname(cur.rstrip("/")) or "/"
            continue
        cand = os.path.join(cur, seg)
        if nonexistent_tail:
            cur = cand
            continue
        try:
            st = os.lstat(cand)
        except OSError as exc:
            if exc.errno == errno.ENOENT:
                nonexistent_tail = True
                cur = cand
                continue
            raise RuntimeError(f"cannot lstat {cand!r}: {exc}") from exc

        if stat.S_ISLNK(st.st_mode):
            if allow_final_symlink and is_last:
                cur = cand
                continue
            try:
                link_target = os.readlink(cand)
            except OSError as exc:
                raise RuntimeError(f"cannot readlink {cand!r}: {exc}") from exc
            nxt = link_target if link_target.startswith("/") else os.path.join(cur, link_target)
            cur = resolve_posix_physical(nxt, depth + 1, allow_final_symlink=False)
        else:
            cur = cand
    return cur.rstrip("/") or "/"

def split_parent_raw(raw_path: str) -> str:
    trimmed = raw_path.rstrip("/")
    if not trimmed or trimmed == "/":
        raise RuntimeError(f"path has no parent directory: {raw_path!r}")
    idx = trimmed.rfind("/")
    return "/" if idx <= 0 else trimmed[:idx]

try:
    pw_home_phys = resolve_posix_physical(raw_pw_home)
    if pw_home_phys != real_home.rstrip("/"):
        raise RuntimeError(f"pw_dir physical mismatch: {pw_home_phys!r} != {real_home!r}")
    expected_trusted = real_home.rstrip("/") + "/.local/share/sls2/live"
    if trusted_raw.rstrip("/") != expected_trusted:
        raise RuntimeError(f"trusted root string mismatch: {trusted_raw!r} != {expected_trusted!r}")
    trusted = resolve_posix_physical(trusted_raw)
    if trusted != expected_trusted:
        raise RuntimeError(f"trusted live root has symlink migration: {trusted_raw!r} -> {trusted!r}")
    if not os.path.isdir(trusted) or os.path.islink(trusted):
        raise RuntimeError(f"trusted live root directory missing or symlink: {trusted!r}")
    live_root = resolve_posix_physical(live_root_raw)
except RuntimeError as exc:
    print(f"ERROR: {exc}", file=sys.stderr)
    sys.exit(1)

prefix = trusted + "/"
if live_root != trusted and not live_root.startswith(prefix):
    print(f"ERROR: target root '{live_root_raw}' resolves to '{live_root}', outside trusted root '{trusted}'.", file=sys.stderr)
    sys.exit(1)

for raw in targets:
    if not raw:
        continue
    try:
        phys_self = resolve_posix_physical(raw, allow_final_symlink=True)
        phys_target = resolve_posix_physical(raw, allow_final_symlink=False)
        parent_raw = split_parent_raw(raw)
        phys_parent = resolve_posix_physical(parent_raw, allow_final_symlink=False)
    except RuntimeError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        sys.exit(1)
    for label, phys in (("entry", phys_self), ("resolved target", phys_target)):
        if not phys.startswith(prefix) or len(phys) <= len(prefix):
            print(f"ERROR: {label} of '{raw}' resolves to '{phys}', outside trusted root '{trusted}'.", file=sys.stderr)
            sys.exit(1)
    if phys_parent != trusted and not phys_parent.startswith(prefix):
        print(f"ERROR: parent of '{raw}' resolves to '{phys_parent}', outside trusted root '{trusted}'.", file=sys.stderr)
        sys.exit(1)
PY
}

ensure_isolated_app_exists() {
  verify_isolated_targets_before_write
  if [[ ! -d "$APP_BUNDLE" ]]; then
    echo "ERROR: isolated app bundle not found: $APP_BUNDLE" >&2
    exit 1
  fi
  if [[ ! -x "$EXEC_BIN" ]]; then
    echo "ERROR: isolated game executable not found or not executable: $EXEC_BIN" >&2
    exit 1
  fi
  if [[ ! -f "$RELEASE_INFO" ]]; then
    echo "ERROR: release_info.json missing: $RELEASE_INFO" >&2
    exit 1
  fi
}

# Pre-write upload_data=false into isolated prefs.save so telemetry upload is disabled on disk before game boot.
ensure_prefs_upload_disabled() {
  verify_isolated_targets_before_write
  mkdir -p "$PROFILE_SAVES_DIR"
  python3 - "$PREFS_FILE" <<'PY'
import json
import os
import sys

prefs_path = sys.argv[1]
default_prefs = {
    "bestiary_actions_preferred": True,
    "fast_mode": "normal",
    "keyboard_mode": False,
    "long_press": False,
    "mute_in_background": True,
    "phobia_mode": False,
    "schema_version": 2,
    "screenshake": 2,
    "show_card_indices": False,
    "show_mp_drawings": True,
    "show_run_timer": False,
    "text_effects_enabled": True,
    "upload_data": False,
}
data = dict(default_prefs)
need_write = True
if os.path.exists(prefs_path):
    try:
        with open(prefs_path, "r", encoding="utf-8") as f:
            loaded = json.load(f)
    except Exception as exc:
        print(f"ERROR: failed reading isolated prefs.save at {prefs_path!r}: {exc}", file=sys.stderr)
        sys.exit(1)
    if not isinstance(loaded, dict):
        print(f"ERROR: isolated prefs.save at {prefs_path!r} is not a JSON object", file=sys.stderr)
        sys.exit(1)
    data = dict(loaded)
    if loaded.get("upload_data") is False:
        need_write = False
data["upload_data"] = False
if need_write:
    with open(prefs_path, "w", encoding="utf-8") as f:
        json.dump(data, f, indent=2, sort_keys=True)
        f.write("\n")
PY
}

# List active PIDs belonging to current UID whose kernel executable path (proc_pidpath)
# matches realpath(EXEC_BIN) byte-for-byte. Never matches by command-line substring (nor viewer copy).
list_isolated_exec_pids() {
  python3 - "$EXEC_BIN" <<'PY'
import ctypes
import os
import subprocess
import sys

exec_bin = sys.argv[1]
if not os.path.exists(exec_bin):
    sys.exit(0)
target_exec = os.path.realpath(exec_bin)
libproc = ctypes.CDLL("/usr/lib/libproc.dylib")
uid = str(os.getuid())
out = subprocess.check_output(["ps", "-u", uid, "-o", "pid="], text=True)
buf = ctypes.create_string_buffer(4096)
for token in out.split():
    try:
        pid = int(token)
    except ValueError:
        continue
    n = libproc.proc_pidpath(pid, buf, len(buf))
    if n <= 0:
        continue
    path = os.path.realpath(buf.value[:n].decode("utf-8", errors="surrogateescape"))
    if path == target_exec:
        print(pid)
PY
}

pid_matches_isolated_exec() {
  local pid="$1"
  local expected_lstart="${2:-}"
  python3 - "$pid" "$EXEC_BIN" "$expected_lstart" <<'PY'
import ctypes
import os
import subprocess
import sys

try:
    pid = int(sys.argv[1])
except ValueError:
    sys.exit(1)
exec_bin = sys.argv[2]
expected_lstart = sys.argv[3].strip()
if pid <= 1 or not os.path.exists(exec_bin):
    sys.exit(1)
try:
    os.kill(pid, 0)
except OSError:
    sys.exit(1)

libproc = ctypes.CDLL("/usr/lib/libproc.dylib")
buf = ctypes.create_string_buffer(4096)
n = libproc.proc_pidpath(pid, buf, len(buf))
if n <= 0:
    sys.exit(1)
actual_exec = os.path.realpath(buf.value[:n].decode("utf-8", errors="surrogateescape"))
if actual_exec != os.path.realpath(exec_bin):
    sys.exit(1)

if expected_lstart:
    res = subprocess.run(["ps", "-p", str(pid), "-o", "lstart="], capture_output=True, text=True)
    if res.returncode != 0 or res.stdout.strip() != expected_lstart:
        sys.exit(1)
sys.exit(0)
PY
}

terminate_verified_pid() {
  local pid="$1"
  if ! pid_matches_isolated_exec "$pid" ""; then
    return 0
  fi
  kill -TERM "$pid" 2>/dev/null || true
  for _ in $(seq 1 50); do
    if ! kill -0 "$pid" 2>/dev/null; then
      return 0
    fi
    sleep 0.2
  done
  if pid_matches_isolated_exec "$pid" ""; then
    kill -KILL "$pid" 2>/dev/null || true
    for _ in $(seq 1 25); do
      if ! kill -0 "$pid" 2>/dev/null; then
        return 0
      fi
      sleep 0.2
    done
  fi
}

stop_live() {
  verify_isolated_targets_before_write
  local stopped_any=0
  if [[ -f "$PID_FILE" ]]; then
    local rec_pid="" rec_lstart=""
    IFS=$'\t' read -r rec_pid rec_lstart < "$PID_FILE" || true
    rec_pid="${rec_pid//[[:space:]]/}"
    if [[ -n "$rec_pid" ]] && kill -0 "$rec_pid" 2>/dev/null; then
      if pid_matches_isolated_exec "$rec_pid" "$rec_lstart"; then
        terminate_verified_pid "$rec_pid"
        echo "Stopped isolated SlayTheSpire2 copy (PID $rec_pid)."
        stopped_any=1
      else
        echo "WARN: PID $rec_pid does not match isolated executable/lstart; refusing to signal." >&2
      fi
    fi
    rm -f "$PID_FILE"
  fi

  local extra_pids
  extra_pids="$(list_isolated_exec_pids)"
  if [[ -n "$extra_pids" ]]; then
    for ep in $extra_pids; do
      terminate_verified_pid "$ep"
      echo "Stopped isolated SlayTheSpire2 copy (PID $ep)."
      stopped_any=1
    done
  fi

  if [[ "$stopped_any" -eq 0 ]]; then
    echo "No active isolated SlayTheSpire2 process."
  fi
}

restore_start_profile_or_fail() {
  verify_isolated_targets_before_write
  if [[ ! -f "$START_PROFILE_PROGRESS" ]]; then
    echo "ERROR: fixed start-profile missing at $START_PROFILE_PROGRESS; refusing to start." >&2
    exit 1
  fi
  mkdir -p "$PROFILE_SAVES_DIR" "$HISTORY_DIR"
  cp -f "$START_PROFILE_PROGRESS" "$PROGRESS_FILE"
  rm -f \
    "$PROGRESS_TMP_FILE" "$PROGRESS_BACKUP_FILE" "$PROGRESS_BACKUP_TMP_FILE" \
    "$CURRENT_RUN_FILE" "$CURRENT_RUN_TMP_FILE" "$CURRENT_RUN_BACKUP_FILE" "$CURRENT_RUN_BACKUP_TMP_FILE"
  echo "Restored fixed start-profile progress.save into isolated profile1."
}

launch_isolated_client() {
  local require_start_profile="${1:-1}"
  ensure_isolated_app_exists
  mkdir -p "$ISOLATED_HOME" "$LOG_DIR"

  if [[ -f "$PID_FILE" ]]; then
    local old_pid="" old_lstart=""
    IFS=$'\t' read -r old_pid old_lstart < "$PID_FILE" || true
    old_pid="${old_pid//[[:space:]]/}"
    if [[ -n "$old_pid" ]] && pid_matches_isolated_exec "$old_pid" "$old_lstart"; then
      echo "ERROR: isolated client already running (PID $old_pid). Run '$0 stop' first." >&2
      exit 1
    fi
    rm -f "$PID_FILE"
  fi

  local stray_pids
  stray_pids="$(list_isolated_exec_pids)"
  if [[ -n "$stray_pids" ]]; then
    echo "ERROR: isolated client executable already running (PID: $(echo "$stray_pids" | tr '\n' ' ')). Run '$0 stop' first." >&2
    exit 1
  fi

  if [[ "$require_start_profile" == "1" ]]; then
    restore_start_profile_or_fail
  else
    verify_isolated_targets_before_write
    mkdir -p "$PROFILE_SAVES_DIR" "$HISTORY_DIR" "$START_PROFILE_DIR"
  fi
  ensure_prefs_upload_disabled

  local launch_ts
  launch_ts="$(date +%Y%m%d-%H%M%S)"
  local run_log_file="$LOG_DIR/godot-live-${launch_ts}-$$.log"
  local run_stdout_log="$LOG_DIR/stdout-${launch_ts}-$$.log"

  # Preserve any legacy regular-file godot-live.log / stdout.log before switching them to latest-log symlinks
  if [[ -f "$LOG_FILE" && ! -L "$LOG_FILE" ]]; then
    local prev_log="$LOG_DIR/godot-live-preserved-${launch_ts}-$$.log"
    verify_isolated_targets_before_write "$prev_log"
    mv "$LOG_FILE" "$prev_log"
  fi
  if [[ -f "$STDOUT_LOG" && ! -L "$STDOUT_LOG" ]]; then
    local prev_stdout="$LOG_DIR/stdout-preserved-${launch_ts}-$$.log"
    verify_isolated_targets_before_write "$prev_stdout"
    mv "$STDOUT_LOG" "$prev_stdout"
  fi

  verify_isolated_targets_before_write "$run_log_file" "$run_stdout_log"
  : > "$run_log_file"
  : > "$run_stdout_log"
  if [[ "$(dirname "$LOG_FILE")" == "$LOG_DIR" ]]; then
    ln -sfn "$(basename "$run_log_file")" "$LOG_FILE"
  else
    ln -sfn "$run_log_file" "$LOG_FILE"
  fi
  ln -sfn "$(basename "$run_stdout_log")" "$STDOUT_LOG"

  # The AlphaDefect encoder reads STS2_OBS_NO_FIX113 once per process; it is set only from MODELIB_AD_NO_FIX113.
  local nofix_env=(-u STS2_OBS_NO_FIX113)
  case "${MODELIB_AD_NO_FIX113:-}" in
    1) nofix_env=(STS2_OBS_NO_FIX113=1) ;;
    ""|0) ;;
    *) echo "ERROR: MODELIB_AD_NO_FIX113 must be 1, 0 or unset, got '${MODELIB_AD_NO_FIX113}'" >&2; exit 1 ;;
  esac

  env \
    -u SteamAppId \
    -u SteamGameId \
    -u STEAM_CLIENT_CONFIG_FILE \
    "${nofix_env[@]}" \
    HOME="$ISOLATED_HOME" \
    STS2_DEV_WINDOWED=1 \
    STS2_DEV_SKIP=1 \
    MODELIB_PORT="$PORT" \
    MODELIB_EXPECTED_HOME="$ISOLATED_HOME" \
    MODELIB_AD_CATALOG_DIR="$CATALOG_DIR" \
    MODELIB_START_PROFILE="$START_PROFILE_PROGRESS" \
    "$EXEC_BIN" \
      -ApplePersistenceIgnoreState YES \
      --windowed \
      --resolution "$RESOLUTION" \
      --log-file "$run_log_file" \
      --force-steam=off \
      </dev/null >"$run_stdout_log" 2>&1 &

  local new_pid=$!
  local new_lstart=""
  new_lstart="$(ps -p "$new_pid" -o lstart= 2>/dev/null | sed 's/^[[:space:]]*//;s/[[:space:]]*$//' || true)"
  printf '%s\t%s\n' "$new_pid" "$new_lstart" > "$PID_FILE"
  echo "Started isolated SlayTheSpire2 (PID $new_pid, port $PORT, log $run_log_file)"
}

start_live() {
  launch_isolated_client 1
}

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
BUILD_OUT="$SCRIPT_DIR/../src/Modelib/bin/Release/net9.0"

install_live() {
  ensure_isolated_app_exists
  if [[ ! -f "$BUILD_OUT/Modelib.dll" || ! -f "$BUILD_OUT/Modelib.json" ]]; then
    echo "ERROR: build artifacts not found in $BUILD_OUT. Run dotnet build first." >&2
    exit 1
  fi

  mkdir -p "$MOD_DIR"
  rm -f "$MOD_DIR/Modelib.dll" "$MOD_DIR/Modelib.json"
  cp "$BUILD_OUT/Modelib.dll" "$MOD_DIR/Modelib.dll"
  if [[ -d "$BUILD_OUT/catalog" ]]; then mkdir -p "$MOD_DIR/catalog" && cp "$BUILD_OUT"/catalog/*.txt "$MOD_DIR/catalog/"; fi
  cp "$BUILD_OUT/Modelib.json" "$MOD_DIR/Modelib.json"
  echo "Installed Modelib mod into $MOD_DIR"
  # The bridge was called LiveBridge until 2026-11-29: drop the two files install used to write; anything else fails closed.
  rm -f "$LEGACY_MOD_DIR/LiveBridge.dll" "$LEGACY_MOD_DIR/LiveBridge.json"
  if [[ -d "$LEGACY_MOD_DIR" ]]; then
    if ! rmdir "$LEGACY_MOD_DIR"; then
      echo "ERROR: legacy mod directory is not empty, remove it by hand: $LEGACY_MOD_DIR" >&2
      exit 1
    fi
    echo "Removed legacy LiveBridge mod directory $LEGACY_MOD_DIR"
  fi

  mkdir -p "$ACCT_DIR"
  if [[ ! -f "$SETTINGS_FILE" ]]; then
    cat > "$SETTINGS_FILE" <<'JSON'
{
  "aspect_ratio": "sixteen_by_nine",
  "controller_mapping": {},
  "controller_mapping_type": "default",
  "fps_limit": 60,
  "fullscreen": false,
  "keyboard_mapping": {},
  "keyboard_only_mapping": {},
  "language": "zhs",
  "limit_fps_in_background": false,
  "mod_settings": {
    "mod_list": [
      {
        "id": "Modelib",
        "is_enabled": true,
        "source": "mods_directory"
      }
    ],
    "mods_enabled": true
  },
  "msaa": 2,
  "resize_windows": true,
  "schema_version": 8,
  "seen_ea_disclaimer": true,
  "skip_intro_logo": true,
  "target_display": -1,
  "volume_ambience": 0.0,
  "volume_bgm": 0.0,
  "volume_master": 0.0,
  "volume_sfx": 0.0,
  "vsync": "adaptive",
  "window_position": {
    "X": 40,
    "Y": 60
  },
  "window_size": {
    "X": 1280,
    "Y": 720
  }
}
JSON
    echo "Initialized isolated settings.save (mod consent enabled) at $SETTINGS_FILE"
  fi
  # Rename the pre-2026-11-29 mod_list entry in an existing settings.save (and its variants) so the game enables Modelib.
  python3 - "$SETTINGS_FILE" "$SETTINGS_TMP_FILE" "$SETTINGS_BACKUP_FILE" "$SETTINGS_BACKUP_TMP_FILE" <<'PY'
import os, re, sys
for path in sys.argv[1:]:
    if not os.path.isfile(path):
        continue
    with open(path, encoding="utf-8") as f:
        text = f.read()
    old_entry, new_entry = r'"id"\s*:\s*"LiveBridge"', r'"id"\s*:\s*"Modelib"'
    if re.search(old_entry, text) and re.search(new_entry, text):
        sys.exit(f"ERROR: both LiveBridge and Modelib entries are in mod_list, remove the LiveBridge entry by hand: {path}")
    new = re.sub(old_entry, '"id": "Modelib"', text)
    if new != text:
        with open(path, "w", encoding="utf-8", newline="") as f:
            f.write(new)
        print(f"Renamed mod_list entry LiveBridge -> Modelib in {path}")
PY
  ensure_prefs_upload_disabled
}

status_live() {
  verify_isolated_targets_before_write
  if [[ -f "$PID_FILE" ]]; then
    local pid="" lstart=""
    IFS=$'\t' read -r pid lstart < "$PID_FILE" || true
    pid="${pid//[[:space:]]/}"
    if [[ -n "$pid" ]] && pid_matches_isolated_exec "$pid" "$lstart"; then
      echo "RUNNING (PID $pid)"
      exit 0
    fi
  fi
  local stray_pids
  stray_pids="$(list_isolated_exec_pids)"
  if [[ -n "$stray_pids" ]]; then
    echo "RUNNING (PID $(echo "$stray_pids" | tr '\n' ' '))"
    exit 0
  fi
  echo "STOPPED"
}

init_start_profile() {
  ensure_isolated_app_exists
  if [[ ! -f "$MOD_DIR/Modelib.dll" || ! -f "$MOD_DIR/Modelib.json" ]]; then
    echo "ERROR: Modelib mod is not installed at $MOD_DIR. Run '$0 install' first." >&2
    exit 1
  fi
  launch_isolated_client 0
  trap 'stop_live >/dev/null 2>&1 || true' EXIT
  python3 "$SCRIPT_DIR/../python/modelib_status.py" --port "$PORT" --wait-menu 45 --op unlock_all --seq 1 >/dev/null
  verify_isolated_targets_before_write
  if [[ ! -f "$PROGRESS_FILE" ]]; then
    echo "ERROR: unlock_all finished but isolated progress.save was not found at $PROGRESS_FILE" >&2
    exit 1
  fi
  mkdir -p "$START_PROFILE_DIR"
  cp -f "$PROGRESS_FILE" "$START_PROFILE_PROGRESS"
  trap - EXIT
  stop_live
  echo "Generated fixed full-unlock start-profile at $START_PROFILE_PROGRESS"
}

cmd="${1:-start}"
case "$cmd" in
  install)
    install_live
    ;;
  init-start-profile)
    init_start_profile
    ;;
  start)
    start_live
    ;;
  stop)
    stop_live
    ;;
  status)
    status_live
    ;;
  *)
    echo "Usage: $0 {install|init-start-profile|start|stop|status}" >&2
    exit 2
    ;;
esac
