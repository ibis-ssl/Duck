#!/usr/bin/env bash
# 試験専用。今回の短縮試合以外では実行しない。非公開の一時ファイルは成果物に含めない。
set -euo pipefail
umask 077
export LC_ALL=C
trap 'echo "::error::CM4 trial input verification failed (line $LINENO)" >&2' ERR
[[ "$GITHUB_ACTIONS" = true && "$RUNNER_ENVIRONMENT" = github-hosted ]]
[[ "$GITHUB_EVENT_NAME" = workflow_dispatch && "$SKIP_CRANE_RECORDING" = true ]]
[[ "$GITHUB_REPOSITORY" = ibis-ssl/Duck && "$GITHUB_REF" = refs/heads/ci/330-crane-feedback-probe ]]
stack="gha-$GITHUB_RUN_ID-$GITHUB_RUN_ATTEMPT"
[[ "$stack" =~ ^gha-[0-9]+-[0-9]+$ && "$stack" = "$DUCK_ASPIRE_STACK_ID" ]]
dir="$RUNNER_TEMP/duck307-$stack"
[[ -d "$dir" && ! -L "$dir" ]]
owned() {
  docker ps -q --no-trunc --filter label=duck.aspire.owner=duck-apphost \
    --filter "label=duck.aspire.stack=$stack" --filter "label=duck.aspire.run=$stack" \
    --filter "label=duck.aspire.resource=$1"
}
until [[ -f "$dir/finished" ]]; do
  sim="$(owned simulator)"
  cm4="$(owned cm4-sim)"
  crane="$(owned crane)"
  if [[ -n "$sim" && -n "$cm4" && -n "$crane" ]]; then break; fi
  (( SECONDS < 900 )) || exit 1
  sleep 1
done
[[ "$sim" =~ ^[a-f0-9]{64}$ && "$cm4" =~ ^[a-f0-9]{64}$ && "$sim" != "$cm4" ]]

[[ "$crane" =~ ^[a-f0-9]{64}$ && "$crane" != "$cm4" && "$crane" != "$sim" ]]

# 共有ネットワークのシミュレーターの IPv4 と、起動時のフィードバック先の CM4 アドレスを照合する。
read -r pid sim_ip cm4_ip < <(docker inspect "$sim" "$cm4" | jq -er '
  .[0] as $s | .[1] as $c |
  select($s.State.Running and $c.State.Running and $s.HostConfig.NetworkMode != "host") |
  select($s.Config.Image | startswith("ghcr.io/ibis-ssl/framework-simulatorcli")) |
  select($c.Config.Image | startswith("ghcr.io/ibis-ssl/orion-cm4-sim")) |
  ($s.Args | join(" ")) as $args |
  select(($args | contains("--ibis-team-color yellow")) and ($args | contains("--ibis-port 12346")) and ($args | contains("--realism None"))) |
  [($s.NetworkSettings.Networks|to_entries[]) as $n |
     $c.NetworkSettings.Networks[$n.key].IPAddress as $ip |
     select($ip != null and $ip != "" and ($args | contains("--ibis-feedback-addr " + $ip))) |
     [$s.State.Pid, $n.value.IPAddress, $ip]] |
  select(length == 1) | .[0] | @tsv')
[[ "$pid" =~ ^[1-9][0-9]+$ && "$pid" -gt 1 ]]
[[ "$sim_ip" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ && "$cm4_ip" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]]
[[ "$sim_ip" != "$cm4_ip" && "$(docker inspect -f '{{.State.Pid}}' "$sim")" = "$pid" ]]
sim_net="$(sudo -n readlink "/proc/$pid/ns/net")"
[[ "$sim_net" == net:* && "$sim_net" != "$(readlink /proc/self/ns/net)" ]]

# 同じ試合の Crane 受信口。宛先が同じポートでも採点用とは経路も記録も分ける。
crane_pid="$(docker inspect "$crane" "$cm4" | jq -er --arg sender "$cm4_ip" '
  .[0] as $r | .[1] as $c |
  select($r.State.Running and $c.State.Running and $r.HostConfig.NetworkMode != "host") |
  select($r.Config.Image | startswith("ghcr.io/ibis-ssl/crane")) |
  [($r.NetworkSettings.Networks | to_entries[]) as $n |
    select($c.NetworkSettings.Networks[$n.key].IPAddress == $sender) | $r.State.Pid] |
  select(length == 1) | .[0]')"
[[ "$crane_pid" =~ ^[1-9][0-9]+$ && "$crane_pid" -gt 1 ]]
crane_net="$(sudo -n readlink "/proc/$crane_pid/ns/net")"
[[ "$crane_net" == net:* && "$crane_net" != "$sim_net" && "$crane_net" != "$(readlink /proc/self/ns/net)" ]]
[[ "$(docker inspect -f '{{.State.Pid}}' "$crane")" = "$crane_pid" ]]
feedback_filter="ip and udp and src host $cm4_ip and dst net 224.5.20.96/27 and dst portrange 50100-50110 and udp[4:2] = 136"
timeout --signal=TERM --kill-after=5s 1200s sudo -n nsenter --target "$crane_pid" --net -- \
    tcpdump -p -n -i eth0 -U -B 4096 -s 0 -Z nobody --time-stamp-precision=nano -w - "$feedback_filter" \
    > "$dir/feedback.pcap" 2> "$dir/feedback-counts" &
receiver=$!
trap 'kill -TERM "$receiver" 2>/dev/null || true; wait "$receiver" || true' EXIT

# シミュレーターの名前空間で、この試合の3系統だけを非プロミスキャスで記録する。
# 先頭カメラの撮影はフィールド情報込みで MTU を超える。後続断片には UDP ポートがない。
filter="ip and udp and ((src host $cm4_ip and dst host $sim_ip and dst port 12346 and udp[4:2] = 723) or
  (src host $sim_ip and dst host $cm4_ip and dst portrange 50100-50110 and udp[4:2] = 136) or
  (src host $sim_ip and dst host 224.5.23.2 and (dst port 10020 or (ip[6:2] & 0x1fff != 0))))"
echo "CM4 comparison: owned simulator, yellow team, None, three trial streams."
timeout --signal=TERM --kill-after=5s 1200s sudo -n nsenter --target "$pid" --net -- \
    tcpdump -p -n -i eth0 -U -B 4096 -s 0 -Z nobody --time-stamp-precision=nano -w - "$filter" \
    > "$dir/trial.pcap" 2> "$dir/packet-counts" &
recorder=$!
trap 'kill -TERM "$receiver" 2>/dev/null || true; wait "$receiver" || true; if kill -0 "$recorder" 2>/dev/null; then kill -TERM "$recorder"; wait "$recorder" || true; fi' EXIT
until [[ -f "$dir/finished" ]]; do
  if ! kill -0 "$recorder" 2>/dev/null || ! kill -0 "$receiver" 2>/dev/null; then
    echo "CM4 comparison: recorder exited early." >&2
    head -c 400 "$dir/packet-counts" >&2
    exit 1
  fi
  sleep 1
done
kill -TERM "$receiver" "$recorder"
wait "$receiver" || true
wait "$recorder" || true
trap - EXIT
grep -E '^[0-9]+ packets ' "$dir/packet-counts" || true
test -s "$dir/trial.pcap"
grep -q '^0 packets dropped by kernel' "$dir/packet-counts"
[[ "$(owned simulator)" == "$sim" && "$(owned cm4-sim)" == "$cm4" ]]
[[ "$(owned crane)" == "$crane" ]]
echo "Crane receiver: CM4 multicast only."
grep -E '^[0-9]+ packets ' "$dir/feedback-counts" || true
test -s "$dir/feedback.pcap"
grep -q '^0 packets dropped by kernel' "$dir/feedback-counts"
