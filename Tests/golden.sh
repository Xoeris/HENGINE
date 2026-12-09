#!/bin/bash
# Golden-screenshot check (plan Rule 21). Builds the four Avalonia apps (the Editor twice: legacy and HRENDER viewport), launches each on a private Xvfb display with a
# scratch HOME (never touches the real desktop or profile), screenshots it and compares against Tests/Golden/*.png.
#   Tests/golden.sh            compare (exit 1 if any screen differs by more than the threshold)
#   Tests/golden.sh --update   overwrite the goldens (record the reason in the commit message)
set -u
ROOT=$(cd "$(dirname "$0")/.." && pwd)
WORK=$(mktemp -d)
DISP=:97
THRESH=${GOLDEN_THRESHOLD:-0.02}   # RMSE 0..1; the viewport sky/clouds are animated, so exact match is not expected
UPDATE=0; [ "${1:-}" = "--update" ] && UPDATE=1
trap 'rm -rf "$WORK"' EXIT

for p in editor/app/HENGINE.csproj hub/app/HENGINEHub.csproj installer/HENGINE-Installer.csproj uninstaller/HENGINE-Uninstaller.csproj; do
  dotnet build "$ROOT/$p" -v q -nologo >/dev/null || { echo "build failed: $p"; exit 2; }
done

if [ ! -S /tmp/.X11-unix/X97 ]; then
  (setsid Xvfb $DISP -screen 0 1600x1000x24 -nolisten tcp >/dev/null 2>&1 &)
  for _ in $(seq 50); do [ -S /tmp/.X11-unix/X97 ] && break; sleep 0.1; done
fi
mkdir -p "$WORK/home/.config"

shot() { # name seconds cmd...
  local name=$1 secs=$2; shift 2
  # the app leads its own session; the session leader writes its pid (= the session id) so every process it starts
  # can be killed afterwards (setsid may fork, so $! is not reliable, and pgrep raced the start)
  env -u WAYLAND_DISPLAY HOME="$WORK/home" XDG_CONFIG_HOME="$WORK/home/.config" XDG_DATA_HOME="$WORK/home/.local/share" \
      HENGINE_ALLOW_DIRECT=1 DISPLAY=$DISP setsid sh -c 'echo $$ > "$0"; exec "$@"' "$WORK/$name.sid" "$@" >"$WORK/$name.log" 2>&1 &
  disown
  sleep "$secs"
  import -display $DISP -window root "$WORK/$name.png"
  local sid=$(cat "$WORK/$name.sid" 2>/dev/null)
  if [ -n "$sid" ]; then
    pkill -9 -s "$sid" 2>/dev/null
    for _ in $(seq 50); do pgrep -s "$sid" >/dev/null || break; sleep 0.1; done   # gone before the next app starts
  fi
}

shot editor-scene 14 "$ROOT/editor/app/bin/Debug/net8.0/HENGINE" --scene
HENGINE_RENDERER=hengine shot editor-scene-hengine 14 "$ROOT/editor/app/bin/Debug/net8.0/HENGINE" --scene   # E2: viewport drawn by HRENDER
shot hub 10 "$ROOT/hub/app/bin/Debug/net8.0/HENGINEHub"
shot installer 8 "$ROOT/installer/bin/Debug/net10.0/HENGINE-Installer"
shot uninstaller 8 "$ROOT/uninstaller/bin/Debug/net10.0/uninstall"

fail=0
for n in editor-scene editor-scene-hengine hub installer uninstaller; do
  if [ $UPDATE = 1 ]; then cp "$WORK/$n.png" "$ROOT/Tests/Golden/$n.png"; echo "updated $n"; continue; fi
  d=$(compare -metric RMSE "$ROOT/Tests/Golden/$n.png" "$WORK/$n.png" null: 2>&1 | sed -E 's/.*\((.*)\).*/\1/')
  if awk "BEGIN{exit !($d <= $THRESH)}"; then echo "PASS $n ($d)"; else echo "FAIL $n ($d > $THRESH)"; cp "$WORK/$n.png" "$ROOT/Tests/Golden/.fail-$n.png"; fail=1; fi
done
exit $fail
