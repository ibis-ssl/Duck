#!/usr/bin/env bash
set -euo pipefail
out=artifacts/duck318-world-model
mkdir -p "$out"
lock=Testing/Duck.Testing.AppHost/linux-image-lock.json
digest=$(jq -er '.images.crane.platforms[] | select(.os=="linux" and .architecture=="amd64") | .digest' "$lock")
expected=sha256:40435ed83e7a6c4f79a029fe576f1e3c771b38f5606377b4450668ef5dd4392b
[[ "$digest" == "$expected" ]] || { echo "Not the #318 fixed Crane digest" >&2; exit 2; }
image="ghcr.io/ibis-ssl/crane@$digest"
printf 'duck_head=%s\ncrane_image=%s\n' "$(git rev-parse HEAD)" "$image" > "$out/context.txt"
docker pull --platform linux/amd64 "$image" > "$out/pull.log" 2>&1
docker image inspect --format '{{.Id}} {{json .RepoDigests}}' "$image" >> "$out/context.txt"

docker run --rm -i --network none --platform linux/amd64 \
  -e ROS_AUTOMATIC_DISCOVERY_RANGE=LOCALHOST -e ROS_DOMAIN_ID=91 \
  -e PYTHONUNBUFFERED=1 --entrypoint /bin/bash "$image" -s \
  2>&1 <<'ROS_PROBE' | tee "$out/transcript.log"
set -eo pipefail
source /root/ibis_ws/install/setup.bash
set -u
tmp=$(mktemp -d)
touch "$tmp/ros.tsv" "$tmp/crane.log" "$tmp/echo.log"
pub= sub=
on_exit() {
  local rc=$?
  set +e
  [[ -z "$sub" ]] || kill "$sub" 2>/dev/null
  [[ -z "$pub" ]] || kill "$pub" 2>/dev/null
  printf '\n-- ROS: index, header.sec, header.nanosec, group, x_m --\n'
  cat "$tmp/ros.tsv"
  printf '\n-- Crane startup/logs --\n'
  cat "$tmp/crane.log" "$tmp/echo.log"
  exit "$rc"
}
trap on_exit EXIT
fail() { printf 'PROBE_ERROR\t%s\n' "$*" >&2; exit 1; }
package=crane_world_model_publisher
prefix=$(ros2 pkg prefix "$package")
"$prefix/lib/$package/crane_world_model_publisher_node" --ros-args \
  -p tracker_address:=127.0.0.1 -p tracker_port:=39111 \
  -p vision_address:=127.0.0.1 -p vision_port:=39112 \
  -p field_geometry_config_path:=field_geometry_div_b.yaml > "$tmp/crane.log" 2>&1 &
pub=$!
(
  timeout 25s ros2 topic echo /world_model crane_msgs/msg/WorldModel --no-daemon \
    --qos-durability volatile --qos-reliability reliable --qos-depth 100 --full-length 2>"$tmp/echo.log" |
  awk 'BEGIN { OFS="\t" }
function robot() {
  if (side!="" && id==3 && tracked && x!="" && y==0.5) {
    hits++; observed=x; group=side
  }
  id=-1; tracked=0; x=""; y=""; pose=0
}
function frame() {
  robot()
  if (hits>1) { print "ROS_ERROR","two tracker detections for test ID"; fflush(); exit 3 }
  if (hits==1 && sec!="" && ns!="") { print "ROS",++n,sec,ns,group,observed; fflush() }
  hits=0; sec=""; ns=""; side=""; header=0
}
/^---[[:space:]]*$/ { frame(); next }
/^A message was lost!!!/ { print "ROS_LOST"; fflush(); next }
/^header:/ { header=1; next }
/^[^[:space:]-]/ {
  robot(); header=0; side=""
  if ($1=="robot_info_ours:") side="ours"
  if ($1=="robot_info_theirs:") side="theirs"
  next
}
header && $1=="sec:" { sec=$2; next }
header && $1=="nanosec:" { ns=$2; next }
side!="" && $1=="-" && $2=="id:" { robot(); id=$3; next }
side!="" && $1=="pose:" && x=="" { pose=1; next }
pose && $1=="x:" { x=$2; next }
pose && $1=="y:" { y=$2; pose=0; next }
side!="" && $1=="available_tracker:" { tracked=($2=="true"); next }' >"$tmp/ros.tsv"
) &
sub=$!
for ((i=0;i<100;i++)); do
  grep -Fq 'Tracker設定: 127.0.0.1:39111' "$tmp/crane.log" && break
  kill -0 "$pub" 2>/dev/null || fail "publisher exited at startup"
  sleep .05
done
grep -Fq 'Tracker設定: 127.0.0.1:39111' "$tmp/crane.log" || fail "tracker port not ready"
exec 9>/dev/udp/127.0.0.1/39111
send() {
  local number="$1" seq t x time pos
  printf -v seq '\\x%02x' "$number"
  case "$number" in
    1) t=1234.375; x=0.875; time='\x00\x00\x00\x00\x80\x49\x93\x40'; pos='\x00\x00\x60\x3f' ;;
    11) t=1234.500; x=1.000; time='\x00\x00\x00\x00\x00\x4a\x93\x40'; pos='\x00\x00\x80\x3f' ;;
    12) t=1234.500; x=1.125; time='\x00\x00\x00\x00\x00\x4a\x93\x40'; pos='\x00\x00\x90\x3f' ;;
    21) t=1234.625; x=0.750; time='\x00\x00\x00\x00\x80\x4a\x93\x40'; pos='\x00\x00\x40\x3f' ;;
    22) t=1234.625; x=1.250; time='\x00\x00\x00\x00\x80\x4a\x93\x40'; pos='\x00\x00\xa0\x3f' ;;
    32) t=1234.750; x=1.500; time='\x00\x00\x00\x00\x00\x4b\x93\x40'; pos='\x00\x00\xc0\x3f' ;;
    31) t=1234.750; x=1.375; time='\x00\x00\x00\x00\x00\x4b\x93\x40'; pos='\x00\x00\xb0\x3f' ;;
    33) t=1234.875; x=1.625; time='\x00\x00\x00\x00\x80\x4b\x93\x40'; pos='\x00\x00\xd0\x3f' ;;
    *) fail "unknown fixture frame $number" ;;
  esac
  # TrackerWrapperPacket > TrackedFrame > Yellow 3, y=0.5 m, visibility=1.
  # Bash printf can split the bytes into UDP packets; dd writes one complete frame.
  printf '%b' "\x0a\x07duck318\x1a\x29\x08$seq\x11$time\x22\x1c\x0a\x04\x08\x03\x10\x01\x12\x0a\x0d$pos\x15\x00\x00\x00\x3f\x1d\x00\x00\x00\x00\x35\x00\x00\x80\x3f" | dd bs=52 count=1 iflag=fullblock status=none >&9
  printf 'UDP_SENT\t%s\t%s\t%s\t%s\n' "$EPOCHREALTIME" "$number" "$t" "$x"
}
wait_x() {
  local x="$1" stable="${2:-1}" i
  for ((i=0;i<100;i++)); do
    if awk -v x="$x" -v stable="$stable" \
      '$1=="ROS" {n=($6+0==x+0?n+1:0)} END {exit !(n>=stable)}' "$tmp/ros.tsv"; then return 0; fi
    kill -0 "$pub" "$sub" 2>/dev/null || return 1
    sleep .025
  done
  return 1
}
need() { wait_x "$@" || fail "subscriber did not show x=$1"; }

send 1;  need .875
send 11; need 1.000
send 12; need 1.125
echo 'FORWARD_SEPARATE=observed_both'

send 21; send 22; need 1.250 3
awk '$1=="ROS" && $6+0==0.75 {n++} END {print "BURST_PREVIEW_MESSAGES=" n+0}' "$tmp/ros.tsv"

send 32; need 1.500
send 31
if wait_x 1.375; then echo 'REVERSE_OLDER=observed'; else echo 'REVERSE_OLDER=not_observed_inconclusive'; fi
send 33; need 1.625
echo 'ROS_CONTROL_CASES=complete'
ROS_PROBE
