#!/usr/bin/env bash
# Build the same local image for validation and publication. No registry writes.
set -euo pipefail
tag="$IMAGE:sha-$GITHUB_SHA"
bash scripts/tracker-release/test-publish.sh
bash scripts/tracker-release/prepare.sh
cd "$RUNNER_TEMP/duck-release"
docker buildx build --load --platform linux/amd64 --build-context distribution=. -f dist/Dockerfile \
  --build-arg DUCK_REVISION="$GITHUB_SHA" -t "$tag" src
test "$(docker image inspect "$tag" --format '{{index .Config.Labels "org.opencontainers.image.revision"}}')" = "$GITHUB_SHA"
test "$(docker image inspect "$tag" --format '{{index .Config.Labels "org.opencontainers.image.source"}}')" = "https://github.com/ibis-ssl/Duck"
docker run --rm --network none --entrypoint sh "$tag" -ec '
  test -f /app/Tracker.RuntimeHost.dll
  test -f /app/SslProto.dll
  test -s /app/appsettings.yaml
  test -s /app/Configuration.Composition.dll
  test -s /app/licenses/Celly.LICENSE
  test -s /app/licenses/YamlDotNet.LICENSE
  test -s /app/licenses/LICENSE-libyaml
  test -s /app/licenses/Microsoft.Runtime.NOTICES.txt
  test -s /app/licenses/Microsoft.Runtime.LICENSE
  test "$(stat -c %a /usr/share/duck/source.tar.gz)" = 444
  test -s /app/licenses/SOURCE
  test -z "$(find /app -type f ! -name "*.dll" ! -name "*.pdb" \
    ! -name "Tracker.RuntimeHost" ! -name "libfizzy_mcap_native.so" \
    ! -name "Tracker.RuntimeHost.deps.json" ! -name "Tracker.RuntimeHost.runtimeconfig.json" \
    ! -name "appsettings.yaml" ! -name "Configuration.Composition.xml" \
    ! -name "appsettings.json" ! -path "/app/licenses/*" -print)"
  cat /usr/share/duck/source.tar.gz
' | cmp - source.tar.gz
docker run --rm --network none --entrypoint cat "$tag" /app/licenses/SOURCE | cmp - dist/SOURCE
sha256sum source.tar.gz >> "$GITHUB_STEP_SUMMARY"
