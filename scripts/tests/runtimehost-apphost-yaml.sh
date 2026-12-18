#!/usr/bin/env bash
# Exercise an actual Linux AppHost/DCP child, not a directly launched RuntimeHost.
# --replay and --fixture do not access Docker, the network, or write files.
set -Eeuo pipefail
old=10020
new=41611
wire_bytes=24
die() { printf 'runtimehost-yaml: %s\n' "$*" >&2; exit 1; }
packet() {
  # SSL_WrapperPacket.Detection: frame=7, t_capture=t_sent=1.0, camera=0.
  printf '%b' '\x0a\x16\x08\x07\x11\x00\x00\x00\x00\x00\x00\xf0\x3f\x19\x00\x00\x00\x00\x00\x00\xf0\x3f\x20\x00'
}
send_datagram() {
  # Each socket write is one UDP datagram. Bash printf can write a payload in pieces.
  dd if="$2" bs="$wire_bytes" count=1 iflag=fullblock status=none >&"$1"
}
digest() { sha256sum | cut -d' ' -f1; }
verify() {
  local expected
  expected=$(packet | digest)
  jq -es --arg head "$head" --arg hash "$expected" --argjson old "$old" --argjson new "$new" '
    def int: type=="number" and (floor==.);
    def ipv4: type=="string" and test("^([0-9]{1,3}[.]){3}[0-9]{1,3}$");
    def port: int and .>=1 and .<=65535;
    def snapshot($m;$label):
      .kind==$label and .child==$m.child and .start==$m.start and .restart==0
      and (.at|int) and (.epoch|int and .>0) and .input=="vision"
      and (.http==200 or .http==503) and .errors==0 and (.count|int and .>=0);
    def sent($m;$label;$port):
      .kind==$label and .ip==$m.ip and .port==$port and .sourceIp==$m.gateway
      and (.sourcePort|port) and (.at|int) and .frameSha==$hash;
    . as $all | .[0] as $m | .[1] as $b | .[2] as $w
      | .[3:-2] as $n | .[-2] as $p | .[-1] as $r
      | ($all|length)>=8
        and $m.kind=="linux-runtimehostonly" and $m.head==$head
        and $m.os=="Linux" and $m.arch=="x86_64" and $m.dockerDriver=="bridge"
        and ($m.sdk|type=="string" and startswith("10."))
        and ($m.docker|type=="string" and length>0)
        and ($m.child|type=="string" and test("^[a-f0-9]{64}$"))
        and ($m.start|type=="string" and length>0)
        and ($m.image|type=="string" and test("^sha256:[a-f0-9]{64}$"))
        and ($m.network|type=="string" and length>0)
        and ($m.ip|ipv4) and ($m.gateway|ipv4) and $m.ip!=$m.gateway
        and ($m.yamlHash|type=="string" and test("^[a-f0-9]{64}$"))
        and $m.containerYamlHash==$m.yamlHash and $m.noPortOverride==true
        and $m.configuredPort==$new and $m.wrongPort==$old
        and ($b|snapshot($m;"baseline") and .count==0 and .peer==null)
        and ($w|sent($m;"send-wrong";$old)) and $w.at >= $b.at
        and ($n|length)>=3
        and all($n[]; snapshot($m;"wrong") and .epoch==$b.epoch
          and .count==0 and .peer==null and .at >= $w.at and .at <= $p.at)
        and ($n[-1].at - $w.at)>=1000
        and ($p|sent($m;"send-right";$new)) and $p.sourcePort!=$w.sourcePort
        and ($r|snapshot($m;"right") and .epoch==$b.epoch and .count==1
          and (.decode==1 or .decode=="Succeeded") and .at >= $p.at
          and .peer==($m.gateway+":"+($p.sourcePort|tostring)))' "${1:-/dev/stdin}" >/dev/null
}
case "${1:-}" in
  --fixture) [[ $# == 1 ]] || die 'arguments to --fixture'; packet; exit ;;
  --replay) [[ $# == 3 ]] || die 'use --replay EVIDENCE_JSONL EXPECTED_SHA'; head=$3 ;;
  --run) [[ $# == 4 ]] || die 'use --run DISPOSABLE_CHECKOUT NEW_OUTPUT_DIR EXPECTED_SHA'; head=$4 ;;
  *) die 'use --fixture, --replay, or --run' ;;
esac
[[ $head =~ ^[0-9a-f]{40}$ ]] || die 'pass an independent full Git commit SHA'
if [[ $1 == --replay ]]; then
  verify "$2" || die 'evidence rejected'
  printf 'evidence accepted (no transport executed)\n'
  exit
fi

# This branch is for a dedicated, empty local Linux Docker runner only.
[[ "${DUCK_ISOLATED_DOCKER:-}" == confirmed && $(uname -sm) == 'Linux x86_64' ]] ||
  die 'a disposable Linux x86_64 runner must be explicitly confirmed'
for tool in docker dotnet git ip jq curl awk grep readlink sha256sum dd wc; do
  command -v "$tool" >/dev/null || die "missing $tool"
done
[[ ! -v DOCKER_HOST && ! -v DOCKER_CONTEXT && -S /var/run/docker.sock ]] ||
  die 'no approved local Docker socket/context'
docker_host=$(docker context inspect "$(docker context show)" --format '{{.Endpoints.docker.Host}}')
existing=$(docker ps -aq) || die 'cannot list containers'
[[ $docker_host == unix:///var/run/docker.sock && -z $existing ]] ||
  die 'Docker engine is not local and empty'
sdk=$(dotnet --version)
engine=$(docker version --format '{{.Server.Version}}')
[[ $sdk == 10.* && -n $engine ]] || die 'needs .NET 10 and Docker server'
initial_nets=$(docker network ls -q --no-trunc | sort)

root=$(git -C "$2" rev-parse --show-toplevel)
[[ $(git -C "$root" rev-parse HEAD) == "$head" &&
   -z $(git -C "$root" status --porcelain --ignore-submodules=none) ]] || die 'takes a clean checkout at the exact HEAD'
submodules=$(git -C "$root" submodule status --recursive)
if grep -q '^[+U-]' <<<"$submodules"; then die 'initialize pinned submodules'; fi
umask 077
out=$(realpath -m -- "$3")
case "$out/" in "$root/"*) die 'put evidence outside the disposable checkout' ;; esac
mkdir -- "$out"
cd "$root"
runtime=Tracker/Tracker.RuntimeHost
app=Testing/Duck.Testing.AppHost
publish="$runtime/bin/Release/net10.0/publish"
[[ ! -e $publish && ! -e "$app/bin/Debug/net10.0/Duck.Testing.AppHost.dll" ]] ||
  die 'an unbuilt disposable checkout is required'
dotnet build "$app/Duck.Testing.AppHost.csproj" -m:1 /nr:false >"$out/build.log" 2>&1 || die 'AppHost build failed'
dotnet publish "$runtime/Tracker.RuntimeHost.csproj" -c Release -o "$publish" -m:1 /nr:false >"$out/publish.log" 2>&1 || die 'RuntimeHost publish failed'
test -f "$publish/appsettings.yaml"
if compgen -G "$publish/appsettings*.json" >/dev/null; then die 'old RuntimeHost JSON in publish output'; fi
# Touch only the generated test context. Fail if the pinned YAML shape changes.
awk -v port="$new" '
  /^      VisionReceiver:[[:space:]]*$/ { r=1 }
  r && /^      [^ ]/ && $0 !~ /^      VisionReceiver:/ { r=0 }
  r && /^        Port: 10020[[:space:]]*$/ { $0="        Port: " port; n++ }
  { print }
  END { if (n!=1) exit 1 }' "$publish/appsettings.yaml" >"$out/fixture.yaml" || die 'YAML edit did not match exactly once'
cp -- "$out/fixture.yaml" "$publish/appsettings.yaml"
yaml_hash=$(digest <"$publish/appsettings.yaml")
wire="$out/vision.datagram"
packet >"$wire"
[[ $(wc -c <"$wire") -eq $wire_bytes ]] || die 'unexpected Vision fixture size'
wire_hash=$(digest <"$wire")
run="duck-yaml-$(cat /proc/sys/kernel/random/uuid)"
events="$out/evidence.jsonl"
pid=''
child=''
cleanup() {
  local rc=$? i containers networks host_exit=0 cleaned=false
  trap - EXIT INT TERM
  if [[ -n $pid ]]; then
    # Signal the actual AppHost, not its whole group: DCP must be able to clean up.
    kill -TERM "$pid" 2>/dev/null || :
    for ((i=0; i<120; i++)); do
      kill -0 "$pid" 2>/dev/null || break
      sleep .25
    done
    if kill -0 "$pid" 2>/dev/null; then
      printf 'AppHost did not stop\n' >&2; host_exit=timeout; rc=1
    else
      wait "$pid" || host_exit=$?
      [[ $host_exit == 0 ]] || rc=1
    fi
    for ((i=0; i<60; i++)); do
      containers=$(docker ps -aq --no-trunc) && networks=$(docker network ls -q --no-trunc | sort) &&
        [[ -z $containers && $networks == "$initial_nets" ]] && { cleaned=true; break; }
      sleep .5
    done
    [[ $cleaned == true ]] || { printf 'container/network cleanup not established\n' >&2; rc=1; }
  fi
  printf 'exit=%s apphostExit=%s containersAndNetworksRestored=%s child=%s\n' \
    "$rc" "$host_exit" "$cleaned" "$child" >"$out/cleanup.txt"
  exit "$rc"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# Keep the standard executable and DCP route; allow no inherited config override.
# Raw AppHost output can contain private dashboard links. Never upload it.
env -i HOME="$HOME" PATH="$PATH" "DOTNET_ROOT=${DOTNET_ROOT:-}" \
  DOTNET_ENVIRONMENT=Development ASPNETCORE_ENVIRONMENT=Development \
  dotnet "$app/bin/Debug/net10.0/Duck.Testing.AppHost.dll" \
  --Testing:RuntimeHostOnly=true --Testing:Mode=base --Testing:ContainerLifetime:Mode=session \
  --Testing:IdentityControl:DesktopBridgeEnabled=false \
  "--Testing:StackOwnership:LockPath=$out/apphost.lock" --Testing:StackOwnership:StackId="$run" \
  --Testing:Diagnostics:RunId="$run" >"$out/apphost.private.log" 2>&1 &
pid=$!

# Only the newly started child with this run marker can supply evidence.
for ((i=0; i<300; i++)); do
  kill -0 "$pid" 2>/dev/null || die 'AppHost stopped before launching the child'
  running=$(docker ps -q --no-trunc)
  if [[ -n $running ]]; then
    mapfile -t ids <<<"$running"
    matches=$(docker inspect "${ids[@]}" | jq -r --arg mark "Testing__Diagnostics__RunId=$run" \
      '.[] | select(.State.Running and (.Config.Env | index($mark) != null)) | .Id') || { sleep 1; continue; }
    [[ $matches != *$'\n'* ]] || die 'multiple containers with this unique run marker'
    if [[ $matches =~ ^[0-9a-f]{64}$ ]]; then child=$matches; break; fi
  fi
  sleep 1
done
[[ -n $child ]] || die 'no unique running DCP Duck child with the test run marker'

inspect() { docker inspect "$child" | jq -ce '.[0]|select(.State.Running and .RestartCount==0)'; }
st=$(inspect)
started=$(jq -er '.State.StartedAt' <<<"$st")
image=$(jq -er '.Image' <<<"$st")
jq -e '
  (.Config.Env | index("Testing__IdentityControl__ExpectedRole=duck") != null)
  and (.Config.Env | all((split("=")[0] | ascii_downcase | sub("^dotnet_";"") | gsub("__";":")
    | test("^(visionreceiver(:|$)|runtimeyaml$|contentroot$)")) | not))
  and .Config.WorkingDir=="/app" and .Path=="dotnet" and .Args==["Tracker.RuntimeHost.dll"]
' <<<"$st" >/dev/null || die 'unexpected child entrypoint or Vision overrides'
net=$(jq -ce '.NetworkSettings.Networks | to_entries | select(length==1)|.[0]' <<<"$st")
netid=$(jq -er '.value.NetworkID' <<<"$net")
ip4=$(jq -er '.value.IPAddress | select(test("^([0-9]{1,3}[.]){3}[0-9]{1,3}$"))' <<<"$net")
gateway=$(jq -er '.value.Gateway | select(test("^([0-9]{1,3}[.]){3}[0-9]{1,3}$"))' <<<"$net")
driver=$(docker network inspect "$netid" --format '{{.Driver}}')
# The runner is the separate sender on the host end of the child's bridge.
src=$(ip -j route get "$ip4" | jq -er '.[0]|select(.gateway==null)|.prefsrc')
[[ $driver == bridge && $src == "$gateway" && $src != "$ip4" ]] ||
  die 'no direct, isolated bridge route from the runner'
docker cp "$child:/app/appsettings.yaml" "$out/container.yaml"
container_yaml_hash=$(digest <"$out/container.yaml")
[[ $container_yaml_hash == "$yaml_hash" ]] || die 'the launched child does not have this YAML'
jq -nc --arg head "$head" --arg sdk "$sdk" --arg docker "$engine" --arg child "$child" \
  --arg start "$started" --arg image "$image" --arg network "$netid" --arg ip "$ip4" --arg gw "$gateway" \
  --arg y "$yaml_hash" --arg cy "$container_yaml_hash" --argjson old "$old" --argjson new "$new" \
  '{kind:"linux-runtimehostonly",$head,os:"Linux",arch:"x86_64",$sdk,$docker,$child,$start,$image,$network,
  dockerDriver:"bridge",$ip,gateway:$gw,yamlHash:$y,containerYamlHash:$cy,noPortOverride:true,
  configuredPort:$new,wrongPort:$old}' >"$events"

now() { date +%s%3N; }
running_same() {
  inspect | jq -e --arg started "$started" --arg id "$child" \
    '.Id==$id and .State.StartedAt==$started' >/dev/null
}
observe() {
  local label=$1 code
  running_same || return 2
  code=$(curl --silent --noproxy '*' --max-time 2 --write-out '%{http_code}' \
    --output "$out/health.current.private.json" "http://$ip4:39108/health/vision") || return 3
  [[ $code == 200 || $code == 503 ]] || return 2
  running_same || return 2
  jq -ce --arg label "$label" --arg id "$child" --arg begin "$started" \
    --argjson at "$(now)" --argjson http "$code" '
    (.Diagnostics|with_entries(.key |= ascii_downcase)) as $d |
    {kind:$label,child:$id,start:$begin,restart:0,$at,$http,
    input:$d.inputid,epoch:$d.receiverepoch,count:$d.successfullydecodedcount,errors:$d.decodefailurecount,
    decode:$d.decodestatus,peer:$d.remoteendpoint}' "$out/health.current.private.json" || return 2
}
ready=false
for ((i=0; i<80; i++)); do
  if docker logs "$child" 2>&1 | grep -F 'RuntimeHost receiving SSL-Vision packets from 224.5.23.2:41611' >/dev/null &&
     baseline=$(observe baseline); then ready=true; break; fi
  sleep .25
done
[[ $ready == true ]] || die 'no adopted-port log and same-child /health/vision'
epoch=$(jq -er 'select(.count==0 and .errors==0 and .input=="vision" and .peer==null)
   | .epoch | select(type=="number" and floor==. and .>0)' <<<"$baseline") ||
  die 'not an empty, running receiver generation'
printf '%s\n' "$baseline" >>"$events"

# Two live sockets, not one recycled peer: a late negative cannot pass positive.
exec {wrong_fd}>"/dev/udp/$ip4/$old"
exec {right_fd}>"/dev/udp/$ip4/$new"
socket_tuple() {
  local link inode raw address port
  link=$(readlink "/proc/$$/fd/$1")
  [[ $link =~ ^socket:\[([0-9]+)\]$ ]] || return 1
  inode=${BASH_REMATCH[1]}
  raw=$(awk -v inode="$inode" '$10==inode { print $2; n++ } END { if (n!=1) exit 1 }' /proc/net/udp) || return 1
  [[ $raw =~ ^([0-9A-F]{8}):([0-9A-F]{4})$ ]] || return 1
  address=${BASH_REMATCH[1]}; port=${BASH_REMATCH[2]}
  printf '%d.%d.%d.%d:%d\n' "$((16#${address:6:2}))" "$((16#${address:4:2}))" \
    "$((16#${address:2:2}))" "$((16#${address:0:2}))" "$((16#$port))"
}
wrong_peer=$(socket_tuple "$wrong_fd")
right_peer=$(socket_tuple "$right_fd")
[[ $wrong_peer == "$src":* && $right_peer == "$src":* && $wrong_peer != "$right_peer" ]] ||
  die 'cannot correlate the two isolated sender sockets to the bridge'
mark_sent() {
  jq -nc --arg label "$1" --arg ip "$ip4" --arg sourceIp "$src" --arg frameSha "$wire_hash" \
    --argjson port "$2" --argjson sourcePort "$3" --argjson at "$(now)" \
    '{kind:$label,$ip,$sourceIp,$sourcePort,$frameSha,$port,$at}' >>"$events"
}
check_sample() {
  jq -e --argjson epoch "$epoch" '.epoch==$epoch and .input=="vision" and .errors==0' <<<"$1" >/dev/null ||
    die 'receiver generation changed or packet decoding failed'
}
send_datagram "$wrong_fd" "$wire" || die 'negative-control datagram was not sent'
mark_sent send-wrong "$old" "${wrong_peer#*:}"
for ((i=0; i<4; i++)); do
  sleep .30
  snapshot=$(observe wrong) || die 'lost the same receiver during negative control'
  printf '%s\n' "$snapshot" >>"$events"
  check_sample "$snapshot"
  jq -e '.count==0 and .peer==null' <<<"$snapshot" >/dev/null || die 'packet arrived on wrong port'
done
send_datagram "$right_fd" "$wire" || die 'positive-control datagram was not sent'
mark_sent send-right "$new" "${right_peer#*:}"
for ((i=0; i<30; i++)); do
  snapshot=$(observe right) || die 'lost the same receiver during positive control'
  check_sample "$snapshot"
  if jq -e '.count!=0' <<<"$snapshot" >/dev/null; then
    printf '%s\n' "$snapshot" >>"$events"
    break
  fi
  sleep .2
done
exec {wrong_fd}>&- {right_fd}>&-
verify "$events" || die 'no verified 0->1 detection with the same child/epoch and the exact positive sender'
printf 'data plane accepted; cleanup follows. Share evidence.jsonl, not private logs.\n'
