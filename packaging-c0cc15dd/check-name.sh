#!/usr/bin/env bash
set -euo pipefail
api=https://api.github.com/orgs/ibis-ssl/packages/container/duck-tracker
body=$(mktemp)
trap 'rm -f "$body"' EXIT
status=$(curl -q -sS --max-time 20 -o "$body" -w '%{http_code}' \
  -H "Authorization: Bearer $GH_TOKEN" "$api")
case "$status" in
  404) ;;
  400)
    printf 'Package GET: 400; ' >&2
    jq -c '{message}' "$body" >&2
    echo 'Signed-in All view: 11 packages, tracker absent. SHA only.' >&2
    touch "$RUNNER_TEMP/duck-sha-only"
    ;;
  *) echo "Refusing initial publication: package GET $status" >&2; exit 1 ;;
esac
# Compare the entire public list with the 11 packages checked in the signed-in All view.
curl -q -fsS --max-time 20 https://github.com/orgs/ibis-ssl/packages -o "$body"
! grep -Eqi 'duck-tracker|next_page|rel="next"' "$body" || exit 1
export LC_ALL=C
names=$(grep -oE 'href="/orgs/ibis-ssl/packages/container/package/[^"]+"' "$body" |
  cut -d/ -f7 | cut -d'"' -f1 | sort)
diff -u <(printf '%s\n' "$names") - <<'EXPECTED'
autoref-erforce
crane
docker-ros2-images
framework
framework-simulatorcli
grsim
lichtblick
orion-cm4-sim
robot-manager
ssl-vision-client
ssl_auto_streamer
EXPECTED
