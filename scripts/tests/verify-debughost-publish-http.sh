#!/usr/bin/env bash
set -euo pipefail

fail() { printf 'DebugHost HTTP: %s\n' "$*" >&2; exit 1; }
[[ $# == 2 || $# == 3 ]] || fail 'usage: verify-debughost-publish-http.sh PUBLISH_DIRECTORY HOST_LOG [REPLAY_FIXTURE]'
publish_dir=$(realpath -- "$1")
[[ -f $publish_dir/Tracker.DebugHost.dll ]] || fail 'missing published Tracker.DebugHost.dll'
host_log=$2
scratch=$(mktemp -d "${TMPDIR:-/tmp}/duck-debughost-http.XXXXXX")
host_pid=''

cleanup() {
  local result=$? cleanup_failed=0 host_status=0 i
  trap - EXIT
  if [[ -n $host_pid ]]; then
    if kill -TERM "$host_pid" 2>/dev/null; then
      for ((i = 0; i < 50; i++)); do
        kill -0 "$host_pid" 2>/dev/null || break
        sleep 0.1
      done
      if kill -0 "$host_pid" 2>/dev/null; then
        printf 'DebugHost cleanup: timed out waiting for shutdown; sending SIGKILL.\n' >&2
        kill -KILL "$host_pid" 2>/dev/null || true
        cleanup_failed=1
      fi
      wait "$host_pid" 2>/dev/null || host_status=$?
      if (( host_status != 0 && host_status != 143 )); then
        printf 'DebugHost cleanup: host exit code %s.\n' "$host_status" >&2
        cleanup_failed=1
      fi
    else
      wait "$host_pid" 2>/dev/null || host_status=$?
      printf 'DebugHost HTTP: host already exited (code %s).\n' "$host_status" >&2
      (( result != 0 )) || result=1
    fi
  fi
  if ! rm -rf -- "$scratch"; then
    printf 'DebugHost cleanup: could not remove the test directory.\n' >&2
    cleanup_failed=1
  fi
  if (( cleanup_failed && result == 0 )); then
    result=2
  elif (( result == 0 )); then
    printf 'DebugHost Production HTTP verification passed; host stopped.\n'
  fi
  exit "$result"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

if [[ $# == 3 ]]; then
  fixture=$3
  [[ -f $fixture ]] || fail "missing replay fixture: $fixture"
  size=$(wc -c < "$fixture")
  (( size > 8 )) || fail "replay fixture is too short: $fixture"
  mkdir -- "$scratch/captures"
  cp -- "$fixture" "$scratch/captures/valid.mcap"
  head -c "$((size - 8))" -- "$fixture" > "$scratch/captures/truncated.mcap"
  # 175 ms・比較距離 0.35 m・標本2件の固定録画を展開する。
  base64 --decode -- "$(dirname -- "$0")/fixtures/debughost-replay-b.mcap.gz.b64" |
    gzip -dc > "$scratch/captures/other.mcap"
  touch -r "$scratch/captures/truncated.mcap" -d "+1 minute" -- "$scratch/captures/valid.mcap"
  sha256sum -- "$scratch/captures/"*.mcap > "$scratch/replay.sha256"
fi

# 配布ディレクトリから起動し、リプレイ専用設定で外部への通信を行わない。
: > "$host_log"
(
  cd -- "$publish_dir"
  exec env -i "PATH=$PATH" "HOME=$scratch" "TMPDIR=$scratch" "DOTNET_ROOT=${DOTNET_ROOT:-}" \
    DOTNET_ENVIRONMENT=Production ASPNETCORE_ENVIRONMENT=Production \
    dotnet Tracker.DebugHost.dll --urls=http://127.0.0.1:0 \
    --Testing:ContainerMode=false --Testing:DebugHost:ReplayOnly=true \
    --Testing:IdentityControl:Enabled=false \
    --Logging:LogLevel:Microsoft.Hosting.Lifetime=Information \
    "--Tracker:Diagnostics:DirectoryPath=$scratch/diagnostics" \
    "--VisionReceiver:PacketCapture:DirectoryPath=$scratch/captures"
) >"$host_log" 2>&1 &
host_pid=$!

origin=''
deadline=$((SECONDS + 30))
while (( SECONDS < deadline )); do
  kill -0 "$host_pid" 2>/dev/null || fail "startup failed; see $host_log"
  origin=$(sed -nE 's@^[[:space:]]*Now listening on: (http://127\.0\.0\.1:[1-9][0-9]{0,4})[[:space:]]*$@\1@p' "$host_log")
  [[ -z $origin ]] || break
  sleep 0.1
done
[[ $origin =~ ^http://127\.0\.0\.1:[1-9][0-9]{0,4}$ ]] || fail "no unique loopback listener; see $host_log"

fetch() {
  local route=$1 expected="^($2)[[:blank:]]*(;|$)" body=$3 response media
  response=$(curl -q --silent --show-error --noproxy '*' --connect-timeout 2 --max-time 5 \
    --output "$body" --write-out '%{http_code} %{content_type}' -- "$origin$route") ||
    fail "GET $route failed; see $host_log"
  media=${response#* }
  if [[ $response != '200 '* || ! ${media,,} =~ $expected || ! -s $body ]]; then
    fail "GET $route: expected 200, Content-Type $2 and a non-empty body; got $response"
  fi
  printf 'GET %s -> %s\n' "$route" "$response"
}
fetch / 'text/html' "$scratch/index.html"

# 発行ページの有効なタグを読み、先頭の base を反映する。配布物の同一オリジン相対パスだけを許す。
references=$(perl -0777 - "$scratch/index.html" <<'PERL'
use strict;
use warnings;
my $html = <>;
my ($base, $template_depth) = (undef, 0);
my $prefix = qr{/?(?:[a-zA-Z0-9_~-]+/)*};
my @assets = (
  [qr{\A$prefix app(?:\.[a-zA-Z0-9_-]+)?\.css\z}x, 'app.css stylesheet', []],
  [qr{\A$prefix _framework/blazor\.web(?:\.[a-zA-Z0-9_-]+)?\.js\z}x, 'Blazor script', []],
);
while ($html =~ m{
    <!--.*?(?:-->|\z)(*SKIP)(*F)
  | <(/?)([a-z][a-z0-9:-]*)(?=[\s/>])((?:"[^"]*"|'[^']*'|[^"'<>])*)>
}gsix) {
  my ($closing, $tag, $attributes) = ($1, lc($2), $3);
  if (!$closing && $tag eq 'plaintext') { last; }
  if (!$closing && $tag =~ /\A(?:script|style|title|textarea|xmp|iframe|noembed|noframes|noscript)\z/) {
    $html =~ m{\G.*?</\Q$tag\E\s*>}gcis or die "unterminated $tag element\n";
  }
  if ($tag eq 'template') {
    if (!$closing) { ++$template_depth; }
    elsif ($template_depth) { --$template_depth; }
    next;
  }
  next if $closing || $template_depth || $tag !~ /\A(?:base|link|script)\z/;
  my %attribute;
  while ($attributes =~ /([^\s\/='"<>\x60]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s'"=<>\x60]+)))?/g) {
    $attribute{lc $1} //= $2 // $3 // $4 // '';
  }
  if ($tag eq 'base' && !defined($base) && exists($attribute{href})) {
    die "expected base href before the asset references\n" if @{$assets[0][2]} || @{$assets[1][2]};
    $base = $attribute{href};
    $base =~ /\A$prefix[a-zA-Z0-9_~-]*\z/ or die "unsupported base href (expected a local path)\n";
    $base = "/$base" unless $base =~ m{\A/};
    $base =~ s{[^/]+\z}{};
  } elsif ($tag eq 'link' && ($attribute{rel} // '') =~ /\A\s*stylesheet\s*\z/i && !exists($attribute{disabled})) {
    my $ref = $attribute{href} // '';
    push @{$assets[0][2]}, $ref if $ref =~ $assets[0][0];
  } elsif ($tag eq 'script' && ($attribute{type} // '') =~ /\A\s*(?:module|(?:text|application)\/javascript)?\s*\z/i
           && !exists($attribute{nomodule})) {
    my $ref = $attribute{src} // '';
    push @{$assets[1][2]}, $ref if $ref =~ $assets[1][0];
  }
}
$base //= '/';
for my $asset (@assets) {
  my %route = map { (m{\A/} ? $_ : "$base$_") => 1 } @{$asset->[2]};
  die "expected one local $asset->[1] reference\n" unless keys(%route) == 1;
  print keys(%route), "\n";
}
PERL
) || fail 'could not resolve the published CSS and Blazor script'
mapfile -t routes <<<"$references"
fetch "${routes[0]}" 'text/css' "$scratch/app.css"
fetch "${routes[1]}" 'text/javascript|application/javascript' "$scratch/blazor.js"

if [[ $# == 3 ]]; then
  bash "$(dirname -- "$0")/verify-debughost-replay-browser.sh" "$origin" "$scratch" "$host_log.chromedriver.log"
  sha256sum --check --quiet "$scratch/replay.sha256" || fail 'the browser replay modified a capture file'
fi
