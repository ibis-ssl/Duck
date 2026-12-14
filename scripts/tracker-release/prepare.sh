#!/usr/bin/env bash
# From a clean checkout, assemble only the files used by the tracker release.
set -euo pipefail
export LC_ALL=C
revision=$(git rev-parse HEAD)
test "$revision" = "$GITHUB_SHA"
pack=$PWD/scripts/tracker-release
out=$RUNNER_TEMP/duck-release
mkdir "$out"
mkdir "$out/src"
cp -R "$pack/dist" "$out/"
git -c core.autocrlf=false archive "$revision" LICENSE Directory.Packages.props SslProto/SslProto.csproj \
  Configuration/Configuration.Composition/Configuration.Composition.csproj ':(glob)Configuration/Configuration.Composition/**/*.cs' \
  Testing/Duck.Testing.Diagnostics Tracker/Tracker.Core Tracker/Tracker.Diagnostics.Mcap \
  Tracker/Tracker.RuntimeHost TrackerConnectionLib | tar -xf - -C "$out/src"
for repo in ssl-game-controller ssl-simulation-protocol; do
  path="SslProto/src/external/$repo"
  commit=$(git rev-parse "$revision:$path")
  grep -Fq "https://github.com/RoboCup-SSL/$repo/tree/$commit" "$out/dist/SOURCE"
  mkdir -p "$out/src/$path"
  git -c core.autocrlf=false -C "$path" archive "$commit" LICENSE ':(glob)proto/**/*.proto' | tar -xf - -C "$out/src/$path"
done
cd "$out"
test -z "$(find src dist ! -type f ! -type d -print -quit)"
find src -type f ! -name '*.cs' ! -name '*.proto' | sort | cmp - "$pack/input-files"
curl -q --proto '=https' -fsSL --max-time 90 -o dist/Celly-src.tar.gz https://codeload.github.com/bsidio/celly/tar.gz/fb0b964efc541015fe2ce534be8e0ce25395c57d
curl -q --proto '=https' -fsSL --max-time 90 -o dist/YamlDotNet-src.tar.gz https://codeload.github.com/aaubry/YamlDotNet/tar.gz/748334a8fa7c227740018b284b71ad95cc6b7fc7
curl -q --proto '=https' -fsSL --max-time 90 -o dist/Fizzy-src.tar.gz https://codeload.github.com/0xfizzy/Fizzy.McapSharp/tar.gz/95a0571ff77078658475442be6cabb7320e50f04
curl -q --proto '=https' -fsSL --max-time 90 -o dist/Google.Protobuf-src.tar.gz https://codeload.github.com/protocolbuffers/protobuf/tar.gz/4b0c3aacf0657fbf38253b38918d3358dd4319ec
sha256sum -c --strict "$pack/pins.sha256"
sed -i "s/@REVISION@/$revision/g" dist/SOURCE
cp src/Tracker/Tracker.RuntimeHost/Dockerfile.source dist/Dockerfile
cat >> dist/Dockerfile <<'EOF'

# Compare only restored packages, including the private gRPC code generator.
RUN --mount=from=build,source=/root/.nuget/packages,target=/packages \
    --mount=from=distribution,source=/dist/dependencies.sha256,target=/expected \
    bash -o pipefail -ec 'cd /packages && find . -type f -name "*.nupkg" -print0 | LC_ALL=C sort -z | xargs -0 sha256sum | diff -u /expected -'
COPY --from=build /root/.nuget/packages/microsoft.extensions.hosting/10.0.7/THIRD-PARTY-NOTICES.TXT /app/licenses/Microsoft.Runtime.NOTICES.txt
COPY --from=distribution /dist/Celly.LICENSE /dist/YamlDotNet.LICENSE /dist/LICENSE-libyaml /app/licenses/
COPY --from=distribution /dist/Microsoft.Runtime.LICENSE /app/licenses/
COPY --from=distribution /dist/SOURCE /app/licenses/SOURCE
COPY --from=distribution --chmod=0444 /source.tar.gz /usr/share/duck/source.tar.gz
EOF
echo "$revision" > dist/revision
find src dist -type f -print0 | sort -z | xargs -0 sha256sum > SHA256SUMS
tar --sort=name --mtime=@0 --mode=u+rwX,go+rX,go-w --owner=0 --group=0 --numeric-owner --format=gnu -cf - src dist SHA256SUMS | gzip -n > source.tar.gz
