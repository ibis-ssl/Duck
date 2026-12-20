#!/usr/bin/env bash
# 採取済みの自チーム黄の短縮試合だけを読む。ポートを開かず、生記録の作成・変更・公開はしない。
# 最終行の result は「複数機で比較できたか」であって「改善したか」ではない。
set -euo pipefail
umask 077
[[ $# == 2 && -f $1 && -f $2 ]] || { echo 'Usage: score-cm4-two-robot-match.sh Tracker.CaptureReplay.dll private-trial.pcap' >&2; exit 2; }
dll=$1
pcap=$2
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
fingerprint() { sha256sum -- "$pcap" | cut -d' ' -f1; }
before=$(fingerprint)
profile_code=0
"${DOTNET:-dotnet}" "$dll" compare-robots "$pcap" --cm4-trial-profile > "$scratch/profile.json" || profile_code=$?
case $profile_code in
  0) jq -e '.result == "verified_profile"' "$scratch/profile.json" > /dev/null || exit 2;;
  4|5)
    [[ $(fingerprint) == "$before" ]] || { echo '採点中に入力が変わりました。' >&2; exit 2; }
    jq -e --arg sha "$before" '. + {inputSha256: $sha, scorableRobotIds: [], robots: []}' "$scratch/profile.json" || exit 2
    exit "$profile_code";;
  *) exit 2;;
esac
for id in {0..10}; do
  code=0
  "${DOTNET:-dotnet}" "$dll" compare-robots "$pcap" --cm4-match --own-team Y --camera-gaps --score-robot "$id" > "$scratch/score.json" 2>"$scratch/score.err" || code=$?
  # 対象IDがいないなど、比較できない場合も0件として残す。壊れた記録や未知の版は区別して止める。
  [[ $code == 0 || $code == 2 ]] || exit 2
  jq -e --argjson id "$id" --argjson ok "$([[ $code == 0 ]] && echo true || echo false)" '
    select(.scoredRobotId == $id and .comparable == $ok and (.framesPerCamera | type) == "object" and
      .frames == ([.framesPerCamera[]] | add) and (.cameraCoverage.primaryMissing.onsets.firstOutputWithMovingCommand.count | type) == "number")
    | {id: .scoredRobotId, comparable, framesPerCamera, feedback, registered, breaks, wireJitterP95Ms,
       all: .results.all, jumps: .results.allOutputSteps, onset: .cameraCoverage.primaryMissing.onsets.firstOutputWithMovingCommand}
  ' "$scratch/score.json" >> "$scratch/rows.json" || { echo '比較器の出力または記録が不正です。' >&2; exit 2; }
done
[[ $(fingerprint) == "$before" ]] || { echo '採点中に入力が変わりました。' >&2; exit 2; }
jq -se --arg sha "$before" '
  select(length == 11 and (map(.framesPerCamera) | unique | length) == 1) |
  . as $rows | $rows[0].framesPerCamera as $frames |
  [.[] | select(.comparable and .onset.count > 0) | .id] as $ids |
  {result: (if ($frames | keys) != ["0","1"] then "wrong_camera_profile" elif (any(.[]; .comparable) | not)
    then "input_not_comparable" elif ($ids|length) < 2 then "fewer_than_two_scorable_robots" else "multiple_robots_scorable" end),
   inputSha256: $sha, framesPerCamera: $frames, scorableRobotIds: $ids, robots: map(del(.framesPerCamera))}
' "$scratch/rows.json" > "$scratch/result.json" || exit 2
cat "$scratch/result.json"
case $(jq -r .result "$scratch/result.json") in
  multiple_robots_scorable) exit 0;;
  fewer_than_two_scorable_robots) exit 3;;
  wrong_camera_profile) exit 4;;
  *) exit 2;;
esac
