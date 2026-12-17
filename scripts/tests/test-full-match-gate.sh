#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
workflow="$repo_root/.github/workflows/dotnet-test.yml"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT

# Run the Actions checks and summary with a fresh evidence tree for each case.
extract_run_block() {
  awk -v heading="$1" '
    $0 == "      - name: " heading { found = 1; next }
    found && /^      - / { exit }
    found && /^        run: \|$/ { body = 1; next }
    body && /^          / { print substr($0, 11); next }
    body && /^$/ { print; next }
    body { exit }
    END { if (!body) exit 1 }
  ' "$workflow"
}

extract_run_block 'MATCH-005の終了点と証跡保存を確認' > "$scratch/produce.sh"
extract_run_block 'Require a completed match with in-play referee progress' > "$scratch/require.sh"
extract_run_block 'Summarize the manual match' > "$scratch/summary.sh"
extract_run_block 'Check the short match replay' > "$scratch/replay.sh"

run_case() {
  local name="$1" expected_producer="$2" expected_gate="$3"
  local skip_recording=false sanitized=true
  local root="$scratch/$name" base match
  base="$root/artifacts/aspire-full-stack"
  match="$base/match"
  mkdir -p "$base/resource-logs" "$match/crane-recording"

  jq -n '{
    status:"passed", fullMatchPassed:true, match005EndpointReached:true, match005EndpointKind:"post_game",
    stageReached:"post_game", terminationKind:"PostGame", configuredMaximumDuration:"00:15:00",
    finalBlueScore:2, finalYellowScore:0, terminationCause:"ClockExpiry",
    initialKickoff:{stage:"NormalFirstHalfPre", refereeCommand:"NormalStart", commandCounter:7, packetTimestamp:99},
    inPlayProgress:{
      first:{stage:"NORMAL_FIRST_HALF", commandCounter:7, packetTimestamp:100,
        refereeCommand:"NormalStart", apiCommand:"NormalStart", gameControllerPhase:"Running", stageTimeLeft:"00:00:42.12"},
      later:{stage:"NORMAL_FIRST_HALF", commandCounter:7, packetTimestamp:101,
        refereeCommand:"NormalStart", apiCommand:"NormalStart", gameControllerPhase:"Running", stageTimeLeft:"00:00:41.422"}
    }
  }' > "$match/match-result.json"

  local resource
  for resource in simulator game-controller cm4-sim crane duck tigers-blue autoref-tigers ssl-log-recorder match-controller; do
    printf 'resource=%s\tcontainer_id=fixture\tstatus=captured\n' "$resource"
  done > "$base/resource-logs/live-log-capture-status.tsv"
  printf 'status=archived\nrecorder_shutdown_exit_code=0\ndiscovery_exit_code=0\n' > "$match/crane-recording/capture-status.txt"
  : > "$match/crane-recording/fixture.tar.gz"
  printf '{"eventName":"match_terminated"}\n' > "$match/match-transitions.stdout.log"

  local filter='.'
  if [[ "$name" == off_* ]]; then
    skip_recording=true
    rm "$match/crane-recording/fixture.tar.gz"
    printf 'status=disabled\n' > "$match/crane-recording/capture-status.txt"
  fi
  case "$name" in
    force_start)
      filter='.inPlayProgress |= (with_entries(.value |= (.commandCounter=12 | .refereeCommand="ForceStart" | .apiCommand="ForceStart")))'
      ;;
    failed_post_game) filter='.status="failed" | .fullMatchPassed=false' ;;
    missing_progress) filter='del(.inPlayProgress)' ;;
    missing_kickoff) filter='del(.initialKickoff)' ;;
    wrong_kickoff) filter='.initialKickoff.refereeCommand="ForceStart"' ;;
    stale_kickoff_packet) filter='.initialKickoff.packetTimestamp = .inPlayProgress.first.packetTimestamp' ;;
    same_counter_as_kickoff)
      filter='.inPlayProgress |= (with_entries(.value |= (.refereeCommand="ForceStart" | .apiCommand="ForceStart")))'
      ;;
    stopped_clock|off_stopped_clock) filter='.inPlayProgress.later.stageTimeLeft = .inPlayProgress.first.stageTimeLeft' ;;
    nonpositive_clock) filter='.inPlayProgress.later.stageTimeLeft="00:00:00"' ;;
    counter_changed) filter='.inPlayProgress.later.commandCounter += 1' ;;
    command_mismatch) filter='.inPlayProgress.later.apiCommand="ForceStart"' ;;
    command_changed) filter='.inPlayProgress.later.refereeCommand="ForceStart" | .inPlayProgress.later.apiCommand="ForceStart"' ;;
    stale_packet) filter='.inPlayProgress.later.packetTimestamp = .inPlayProgress.first.packetTimestamp - 1' ;;
    duplicate_packet) filter='.inPlayProgress.later.packetTimestamp = .inPlayProgress.first.packetTimestamp' ;;
    watchdog|off_watchdog)
      filter='.status="failed" | .fullMatchPassed=false | .match005EndpointKind="maximum_duration_watchdog"
        | .stageReached="maximum_time" | .terminationKind="MaximumTimeReached"
        | .maximumTimeContinuationState={stage:"NORMAL_SECOND_HALF",command:"STOP",stageTimeLeft:"00:00:14"}'
      ;;
    missing_recording|off_missing_status) rm "$match/crane-recording/capture-status.txt" ;;
    off_unverified) printf 'status=disable-not-verified\n' > "$match/crane-recording/capture-status.txt" ;;
    off_unexpected_archive) : > "$match/crane-recording/unexpected.tar.gz" ;;
    on_disabled) printf 'status=disabled\n' > "$match/crane-recording/capture-status.txt" ;;
    off_missing_resource) sed -i '/resource=crane/d' "$base/resource-logs/live-log-capture-status.tsv" ;;
    off_sanitization_failed) sanitized=false ;;
    off_score_difference) filter='.terminationCause="ScoreDifference" | .finalYellowScore=12' ;;
    off_readiness)
      filter='.status="failed" | .fullMatchPassed=false | .stageReached="readiness" | .terminationKind=null
        | .finalBlueScore=null | .finalYellowScore=null | .match005EndpointReached=false'
      ;;
    off_failed_post_game)
      filter='.status="failed" | .fullMatchPassed=false | .failure="MATCH_FINAL_EVIDENCE_MISSING: private-value"
        | .finalBlueScore=null | .finalYellowScore=null'
      ;;
  esac
  jq "$filter" "$match/match-result.json" > "$match/result.tmp"
  mv "$match/result.tmp" "$match/match-result.json"
  jq '{fullMatchPassed}' "$match/match-result.json" > "$match/match-acceptance.json"
  if [[ "$name" == off_missing_result ]]; then rm "$match/match-result.json"; fi

  local producer=0 gate=0
  GITHUB_WORKSPACE="$root" GITHUB_STEP_SUMMARY="$root/summary.md" MATCH_ARCHIVE_SUCCESS=true MATCH_SANITIZATION_SUCCESS="$sanitized" \
    SKIP_CRANE_RECORDING="$skip_recording" \
    bash "$scratch/produce.sh" > "$root/produce.log" 2>&1 || producer=$?
  GITHUB_WORKSPACE="$root" bash "$scratch/require.sh" > "$root/require.log" 2>&1 || gate=$?
  GITHUB_WORKSPACE="$root" GITHUB_STEP_SUMMARY="$root/summary.md" SANITIZED="$sanitized" \
    EVIDENCE="$producer" FULL_MATCH="$gate" bash "$scratch/summary.sh"
  case "$name" in
    post_game) grep -Fxq 'craneBag=finalized-and-archived' "$match/match-005-acceptance.txt" ;;
    off_post_game)
      grep -Fxq 'craneBag=disabled' "$match/match-005-acceptance.txt"
      grep -Fq '青 2 対 黄 0' "$root/summary.md"
      grep -Fq '試合終了：時計満了' "$root/summary.md"
      ;;
    off_watchdog) grep -Fq '中断：監視上限' "$root/summary.md" ;;
    off_score_difference)
      grep -Fq '青 2 対 黄 12' "$root/summary.md"
      grep -Fq '試合終了：得点差' "$root/summary.md"
      ;;
    off_readiness) grep -Fq '未完走：参加サービスの準備中に停止' "$root/summary.md" ;;
    off_missing_result) grep -Fq '得点・終了状態は未取得' "$root/summary.md" ;;
    off_failed_post_game)
      grep -Fq '青 未取得 対 黄 未取得' "$root/summary.md"
      grep -Fq '未完走：MATCH_FINAL_EVIDENCE_MISSING' "$root/summary.md"
      if grep -Fq 'private-value' "$root/summary.md"; then exit 1; fi
      ;;
    off_sanitization_failed)
      grep -Fq 'サニタイズ未完了' "$root/summary.md"
      if grep -Fq '青 2' "$root/summary.md"; then exit 1; fi
      ;;
  esac
  if [[ "$producer" -ne "$expected_producer" ]] || [[ "$gate" -eq 0 && "$expected_gate" -ne 0 ]] ||
      [[ "$gate" -ne 0 && "$expected_gate" -eq 0 ]]; then
    printf '%s: unexpected producer=%s, strict_gate=%s\n' "$name" "$producer" "$gate" >&2
    cat "$root/produce.log" "$root/require.log" >&2
    exit 1
  fi
  printf '%s: producer=%s strict_gate=%s\n' "$name" "$producer" "$gate"
}

run_case post_game 0 0
run_case force_start 0 0
run_case failed_post_game 0 1
run_case missing_progress 0 1
run_case missing_kickoff 0 1
run_case wrong_kickoff 0 1
run_case stale_kickoff_packet 0 1
run_case same_counter_as_kickoff 0 1
run_case stopped_clock 0 1
run_case nonpositive_clock 0 1
run_case counter_changed 0 1
run_case command_mismatch 0 1
run_case command_changed 0 1
run_case stale_packet 0 1
run_case duplicate_packet 0 1
run_case watchdog 0 1
run_case missing_recording 1 1
run_case on_disabled 1 1
run_case off_post_game 0 0
run_case off_score_difference 0 0
run_case off_readiness 1 1
run_case off_missing_result 1 1
run_case off_watchdog 0 1
run_case off_failed_post_game 0 1
run_case off_stopped_clock 0 1
run_case off_missing_status 1 1
run_case off_unverified 1 1
run_case off_unexpected_archive 1 1
run_case off_missing_resource 1 1
run_case off_sanitization_failed 1 1

# A missing or incomplete replay fails only its own check, not the referee result.
(
  export GITHUB_WORKSPACE="$scratch/off_post_game"
  export GITHUB_STEP_SUMMARY="$GITHUB_WORKSPACE/summary.md"
  export REPLAY_EXPORTED=true
  match="$GITHUB_WORKSPACE/artifacts/aspire-full-stack/match"
  printf 'incomplete' > "$match/replay.json.partial"
  if bash "$scratch/replay.sh"; then exit 1; fi
  grep -Fq '再生用 JSON を作成できませんでした' "$GITHUB_STEP_SUMMARY"
  : > "$match/replay.json"
  if bash "$scratch/replay.sh"; then exit 1; fi
  bash "$scratch/require.sh" > /dev/null
  grep -Fxq 'status=passed' "$match/match-005-acceptance.txt"
  grep -Fq '青 2 対 黄 0' "$GITHUB_STEP_SUMMARY"
  printf '{"observations":[{"kind":"gc_command","stage":"POST_GAME"}]}' > "$match/replay.json"
  if REPLAY_EXPORTED='' bash "$scratch/replay.sh"; then exit 1; fi
  bash "$scratch/replay.sh"
  grep -Fq 'match/replay.json' "$GITHUB_STEP_SUMMARY"
)

# Exercise the actual upload patterns with diagnostics and raw recordings side by side.
(
  cd "$scratch/off_watchdog"
  match=artifacts/aspire-full-stack/match
  mkdir -p "$match/ssl-archive-raw" "$match/autoref" artifacts/aspire-full-stack-raw/crane-recording
  touch "$match/replay.json" "$match/replay.json.partial"
  touch "$match/ssl-archive-raw/game.log.gz" "$match/autoref/game.log.gz" "$match/recording.mcap" \
    "$match/crane-recording/game.tar.gz" artifacts/aspire-full-stack-raw/crane-recording/bag.db3
  awk '
    /- name: Upload sanitized short match results without recordings/ { found = 1 }
    found && /^            artifacts\// { print $1 }
    found && /^          if-no-files-found:/ { exit }
  ' "$workflow" | while read -r pattern; do compgen -G "$pattern" || true; done > "$scratch/paths"
  grep -Fxq "$match/match-result.json" "$scratch/paths"
  grep -Fxq "$match/replay.json" "$scratch/paths"
  grep -Fxq "$match/match-transitions.stdout.log" "$scratch/paths"
  grep -Fxq "$match/crane-recording/capture-status.txt" "$scratch/paths"
  if grep -Eq '\.(gz|mcap|db3|partial)$|/[^/]+-raw/' "$scratch/paths"; then exit 1; fi
)
