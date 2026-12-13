#!/usr/bin/env bash
set -euo pipefail
# The token can list only packages it may access. GHCR itself enforces namespace ownership.
api=orgs/ibis-ssl/packages
packages=$(gh api --paginate "$api?package_type=container&per_page=100" --jq '.[].name')
if grep -Fxiq duck-tracker <<< "$packages"; then
  echo 'Existing package; refusing initial publication.' >&2
  exit 1
fi
status=$(curl -q -sS --max-time 20 -o /dev/null -w '%{http_code}' \
  -H "Authorization: Bearer $GH_TOKEN" "https://api.github.com/$api/container/duck-tracker")
test "$status" = 404 || { echo "Unexpected package response: $status" >&2; exit 1; }
