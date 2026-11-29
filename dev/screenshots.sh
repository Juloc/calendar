#!/usr/bin/env bash
# The pictures of the README (docs/screenshots/README.md), made again from nothing:
#   a throwaway stack with the stand-in for Google (own Compose project "calendar-shots", no published port, so it runs next to anything else),
#   Playwright in a container in the app's network (dev/screenshots/) makes the account, the made-up data and the pictures,
#   ImageMagick makes them small, they land in docs/screenshots/, and the stack is removed with its volume.
# Usage: dev/screenshots.sh          keep the stack afterwards: SHOTS_KEEP=1 dev/screenshots.sh          remove it: dev/screenshots.sh down
# Never talks to Google: the stand-in answers inside the app (docker-compose.standin.yml).
set -euo pipefail
repo="$(cd "$(dirname "$0")/.." && pwd)"
cd "$repo"
project="${SHOTS_PROJECT:-calendar-shots}"
state="${XDG_CACHE_HOME:-$HOME/.cache}/calendar-shots"
dc() { docker compose -p "$project" -f docker-compose.yml -f docker-compose.standin.yml -f dev/screenshots/compose.yml "$@"; }
teardown() { [ "${SHOTS_KEEP:-}" = 1 ] || { dc --profile shots down -v --remove-orphans >/dev/null 2>&1 || true; rm -f "$state/out/auth.json"; }; }   # the session of the gone stack

if [ "${1:-}" = down ]; then dc --profile shots down -v --remove-orphans; exit; fi
command -v magick >/dev/null || { echo "ImageMagick (magick) is missing: it makes the pictures small." >&2; exit 1; }

mkdir -p "$state"; rm -rf "$state/out"; mkdir -p "$state/out"; : > "$state/stack.log"
quiet() { "$@" >>"$state/stack.log" 2>&1 || { echo "Failed: $* (output: $state/stack.log)" >&2; exit 1; }; }

# a fresh stack: no account yet, so the app writes a setup code to its log
dc --profile shots down -v --remove-orphans >/dev/null 2>&1 || true
trap teardown EXIT
quiet dc up -d --build --quiet-pull
quiet dc --profile shots build shots
code=""
for _ in $(seq 1 90); do
  code=$(dc logs app 2>&1 | sed -n 's/.*enter this setup code: \([A-Za-z0-9-]*\).*/\1/p' | tail -1)
  [ -n "$code" ] && break; sleep 1
done
[ -n "$code" ] || { echo "No setup code in the log: the app did not come up (docker compose -p $project logs app)." >&2; exit 2; }

# rootless Docker: root in the container is this user on the host; otherwise run as this user so the pictures belong to them
user="$(id -u):$(id -g)"
if docker info -f '{{.SecurityOptions}}' 2>/dev/null | grep -q rootless; then user=0:0; fi
dc --profile shots run --rm --no-deps -u "$user" -v "$state/out:/out" -e SHOTS_SETUP_CODE="$code" shots 2>&1 | grep -v '^ Container ' \
  || { echo "The pictures failed (traces and error pictures: $state/out/results)." >&2; exit 1; }
[ -n "$(ls "$state/out/screenshots/"*.png 2>/dev/null)" ] || { echo "No pictures were made (see above)." >&2; exit 1; }

# smaller: 256 colours, no metadata
mkdir -p docs/screenshots
for f in "$state/out/screenshots/"*.png; do
  magick "$f" -strip -dither None -colors 256 "PNG8:docs/screenshots/$(basename "$f")"
done
ls -l docs/screenshots/*.png
