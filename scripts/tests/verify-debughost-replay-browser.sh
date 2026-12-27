#!/usr/bin/env bash
set -euo pipefail

fail() { printf 'DebugHost browser: %s\n' "$*" >&2; exit 1; }
[[ $# == 3 ]] || fail 'usage: verify-debughost-replay-browser.sh LOOPBACK_ORIGIN SCRATCH DRIVER_LOG'
origin=$1 scratch=$2 driver_log=$3
[[ $origin =~ ^http://127\.0\.0\.1:[1-9][0-9]{0,4}$ ]] || fail 'expected a loopback DebugHost'
driver=${CHROMEWEBDRIVER:+$CHROMEWEBDRIVER/chromedriver}
[[ -x $driver ]] || driver=$(command -v chromedriver) || fail 'ChromeDriver is required for browser replay'
chrome=$(command -v google-chrome) || fail 'Google Chrome is required for browser replay'
command -v jq >/dev/null || fail 'jq is required for browser replay'

driver_pid='' driver_origin=''
cleanup() {
  local result=$? i
  trap - EXIT
  if [[ -n $driver_pid ]]; then
    if [[ -n $driver_origin ]]; then
      curl -q -fsS --noproxy '*' --max-time 5 -- "$driver_origin/shutdown" >/dev/null || true
    fi
    for ((i = 0; i < 20; i++)); do
      kill -0 "$driver_pid" 2>/dev/null || break
      sleep 0.1
    done
    if kill -0 "$driver_pid" 2>/dev/null; then
      kill -TERM -- "-$driver_pid" 2>/dev/null || kill -TERM "$driver_pid" 2>/dev/null || true
      for ((i = 0; i < 20; i++)); do
        kill -0 "$driver_pid" 2>/dev/null || break
        sleep 0.1
      done
      kill -KILL -- "-$driver_pid" 2>/dev/null || kill -KILL "$driver_pid" 2>/dev/null || true
      (( result != 0 )) || result=1
    fi
    wait "$driver_pid" 2>/dev/null || true
  fi
  exit "$result"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# 既定のループバック制限を維持し、OSが空きポートを割り当てる。
setsid env -i "PATH=$PATH" "HOME=$scratch" "TMPDIR=$scratch" "$driver" --port=0 >"$driver_log" 2>&1 &
driver_pid=$!
deadline=$((SECONDS + 15))
while (( SECONDS < deadline )); do
  kill -0 "$driver_pid" 2>/dev/null || fail "ChromeDriver stopped; see $driver_log"
  port=$(sed -nE 's/^ChromeDriver was started successfully on port ([1-9][0-9]{0,4})\.$/\1/p' "$driver_log")
  if [[ $port =~ ^[1-9][0-9]{0,4}$ ]]; then
    driver_origin="http://127.0.0.1:$port"
    break
  fi
  sleep 0.1
done
[[ -n $driver_origin ]] || fail "no ChromeDriver listener; see $driver_log"

post() {
  local response
  response=$(curl -q --silent --show-error --fail-with-body --noproxy '*' --connect-timeout 2 --max-time 20 \
    --header 'Content-Type: application/json' --data "$2" -- "$driver_origin/$1") ||
    fail "WebDriver $1: $response"
  printf '%s\n' "$response"
}

caps=$(jq -cn --arg binary "$chrome" --arg profile "--user-data-dir=$scratch/chrome-profile" '
  {capabilities:{alwaysMatch:{browserName:"chrome",
    "goog:chromeOptions":{binary:$binary,args:[$profile,"--headless","--window-size=1280,900",
      "--disable-dev-shm-usage","--disable-background-networking","--no-proxy-server"]}}}}')
session=$(post session "$caps" | jq -er '.value.sessionId | select(test("^[a-zA-Z0-9_-]+$"))')
post "session/$session/url" "$(jq -cn --arg url "$origin/diagnostics" '{url:$url}')" >/dev/null

click() {
  local element
  element=$(post "session/$session/element" "$(jq -cn --arg selector "$1" '{using:"xpath",value:$selector}')" |
    jq -er '.value["element-6066-11e4-a52e-4f735466cecf"] | select(test("^[a-zA-Z0-9_.-]+$"))')
  post "session/$session/element/$element/click" '{}' >/dev/null
}

wait_for() {
  local label=$1 script=$2 result until=$((SECONDS + 15))
  local request
  request=$(jq -cn --arg script "$script" '{script:$script,args:[]}')
  while (( SECONDS < until )); do
    result=$(post "session/$session/execute/sync" "$request" | jq -r '.value') || fail "$label"
    [[ $result != true ]] || { printf 'DebugHost browser: %s\n' "$label"; return; }
    sleep 0.1
  done
  fail "timed out waiting for: $label"
}

section='section[aria-label="録画の再生"]'
header="document.querySelector('$section h3')?.textContent"
profile="document.querySelector('$section > details > summary')?.textContent.includes('fast')"
selector='//select[@aria-label="Diagnostics log file"]'
selected='document.querySelector(`select[aria-label="Diagnostics log file"]`)?.selectedOptions[0]?.textContent.trim()'
error="document.body.textContent.includes('MCAP file ended in the middle of a record')"
interval="document.querySelector('$section > details > dl dd:nth-of-type(2)')?.textContent.trim()"
ball_gate="document.querySelector('$section > details > dl dd:nth-of-type(3)')?.textContent.trim()"
source="document.querySelector('$section select')?.value"
first_ball_x="document.querySelector('$section details[open] tbody td:nth-child(2)')?.textContent.trim()"
coordinates='//section[@aria-label="録画の再生"]//summary[normalize-space(.)="座標（mm）"]'

wait_for 'valid recording loads with its fast profile at sample 1/3' \
  "return $selected === 'valid.mcap' && $profile && $header?.includes('1 / 3') &&
          $interval === '100 ms' && $ball_gate === '0.75 m';"
# 接続前に入力イベントが消えても、同じ標本を指定し直すだけなので先へ飛び過ぎない。
wait_for 'changing the sample reaches 2/3' "
  if ($header?.includes('2 / 3')) return true;
  const slider = document.querySelector('$section input[aria-label=\"診断標本\"]');
  slider.value = '1';
  slider.dispatchEvent(new Event('input', {bubbles:true}));
  return false;"

click "$coordinates"
wait_for 'the first recording shows the Vision ball at 20 mm for sample 2/3' \
  "return $source === 'vision' && $header?.includes('2 / 3') && $first_ball_x === '20';"
click '//section[@aria-label="録画の再生"]//select/option[@value="own"]'
wait_for 'the first recording shows the Duck ball at 10 mm for sample 2/3' \
  "return $source === 'own' && $header?.includes('2 / 3') && $first_ball_x === '10';"

click "$selector/option[normalize-space(.)='truncated.mcap']"
wait_for 'truncated recording reports an error and clears the replay controls' \
  "return $selected === 'truncated.mcap' && $error && !document.querySelector('$section');"

click "$selector/option[normalize-space(.)='other.mcap']"
wait_for 'the other recording opens with its own settings and first Vision sample' \
  "return $selected === 'other.mcap' && !$error && $header?.includes('1 / 2') &&
          $interval === '175 ms' && $ball_gate === '0.35 m' && $source === 'vision' &&
          document.querySelector('$section')?.textContent.includes('フィールド形状の記録なし');"
click "$coordinates"
wait_for 'the first ball position is from the other recording' \
  "return $first_ball_x === '1010';"
click '//section[@aria-label="録画の再生"]//button[normalize-space(.)="次へ"]'
wait_for 'the other recording advances to its own last sample and position' \
  "return $header?.includes('2 / 2') && $first_ball_x === '1020';"

click "$selector/option[normalize-space(.)='valid.mcap']"
wait_for 'reopening the valid recording clears the error and resets to sample 1/3' \
  "return $selected === 'valid.mcap' && !$error && $profile && $header?.includes('1 / 3') &&
          $interval === '100 ms' && $ball_gate === '0.75 m' && $source === 'vision';"

click '//section[@aria-label="録画の再生"]//button[normalize-space(.)="再生"]'
wait_for 'playback of the reopened recording reaches sample 3/3' \
  "return $header?.includes('3 / 3');"
