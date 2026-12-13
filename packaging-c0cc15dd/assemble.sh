#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C
pack=packaging-c0cc15dd
mkdir -p context/src
cp -R "$pack/dist" context/
cp "$pack/SHA256SUMS" context/
git -c core.autocrlf=false archive "$SOURCE_SHA" LICENSE Directory.Packages.props SslProto/SslProto.csproj \
  Testing/Duck.Testing.Diagnostics Tracker/Tracker.Core Tracker/Tracker.Diagnostics.Mcap \
  Tracker/Tracker.RuntimeHost TrackerConnectionLib | tar -xf - -C context/src
for repo in ssl-game-controller ssl-simulation-protocol; do
  path="SslProto/src/external/$repo"
  commit=$(git rev-parse "$SOURCE_SHA:$path")
  git init -q "$repo"
  git -C "$repo" fetch --no-tags --depth=1 "https://github.com/RoboCup-SSL/$repo.git" "$commit"
  test "$(git -C "$repo" rev-parse FETCH_HEAD)" = "$commit"
  mkdir -p "context/src/$path"
  git -c core.autocrlf=false -C "$repo" archive "$commit" LICENSE ':(glob)proto/**/*.proto' | tar -xf - -C "context/src/$path"
done
cd context
curl -q --proto '=https' -fsSL --max-time 90 -o dist/Fizzy-src.tar.gz https://codeload.github.com/0xfizzy/Fizzy.McapSharp/tar.gz/95a0571ff77078658475442be6cabb7320e50f04
curl -q --proto '=https' -fsSL --max-time 90 -o dist/Google.Protobuf-src.tar.gz https://codeload.github.com/protocolbuffers/protobuf/tar.gz/4b0c3aacf0657fbf38253b38918d3358dd4319ec
test "$(find src -type f | wc -l)" -eq 126
test "$(find src -name '*.proto' | wc -l)" -eq 31
test -z "$(find src dist -type l -print -quit)"
sha256sum -c --strict SHA256SUMS
find src dist -type f | sort | cmp - <(cut -c67- SHA256SUMS | sort)
tar --sort=name --mtime=@0 --mode=u+rwX,go+rX,go-w --owner=0 --group=0 --numeric-owner --format=gnu -cf - src dist SHA256SUMS | gzip -n > source.tar.gz
