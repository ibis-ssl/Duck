#!/usr/bin/env bash
# Test the real publication control flow with local fakes. No credentials, Docker or registry.
set -euo pipefail
export GITHUB_EVENT_NAME=push GITHUB_REF=refs/heads/main GITHUB_REPOSITORY=ibis-ssl/Duck
export GITHUB_SHA=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa GITHUB_ACTOR=fake GH_TOKEN=unused
export IMAGE=ghcr.io/ibis-ssl/duck-tracker GITHUB_STEP_SUMMARY=/dev/null
export RUNNER_TEMP
RUNNER_TEMP=$(mktemp -d)
trap 'rm -f "$RUNNER_TEMP/requests" "$RUNNER_TEMP/duck-manifest"; rmdir "$RUNNER_TEMP"' EXIT
calls="$RUNNER_TEMP/requests"
gh() {
  if [[ "$scenario" = stale || ( "$scenario" = advanced && -s "$calls" ) ]]; then echo newer; else echo "$GITHUB_SHA"; fi
}
curl() {
  if [[ "$*" = *ghcr.io/token* ]]; then echo '{"token":"fake"}'; return; fi
  cat >/dev/null
  echo '{"errors":[{"code":"MANIFEST_UNKNOWN"}]}' > "$RUNNER_TEMP/duck-manifest"
  case "$scenario" in
    exists) echo 200 ;;
    denied) echo 403 ;;
    invalid) echo '{}' > "$RUNNER_TEMP/duck-manifest"; echo 404 ;;
    *) echo 404 ;;
  esac
}
docker() {
  case "$1" in
    login) cat >/dev/null ;;
    push) echo "${2##*:}" >> "$calls" ;;
    buildx)
      if [[ "$scenario" = mismatch && "$4" = *:main ]]; then printf 'Digest: sha256:%064d\n' 2
      else printf 'Digest: sha256:%064d\n' 1; fi ;;
    tag|logout) ;;
    *) return 1 ;;
  esac
}
# Fresh subshell per scenario: preserve errexit inside the script under test.
check() {
  scenario=$1
  : > "$calls"
  set +e
  ( source scripts/tracker-release/publish.sh )
  rc=$?
  set -e
  test "$rc" = "$2"
  test "$(paste -sd, "$calls")" = "$3"
  echo "PASS $scenario"
}
check stale 0 ''
check exists 1 ''
check denied 1 ''
check invalid 1 ''
check advanced 0 "sha-$GITHUB_SHA"
check mismatch 1 "sha-$GITHUB_SHA,main"
check current 0 "sha-$GITHUB_SHA,main"
