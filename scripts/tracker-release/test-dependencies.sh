#!/usr/bin/env bash
# Run after prepare.sh. Fixtures are separate from the real release context.
set -euo pipefail
out=$RUNNER_TEMP/duck-release
testroot=$(mktemp -d "$RUNNER_TEMP/dependency-test.XXXXXX")
cp -R "$out/src" "$testroot/src"
props="$testroot/src/Directory.Packages.props"
build() {
  docker buildx build --platform linux/amd64 --progress=plain --output type=cacheonly \
    --build-arg DUCK_REVISION="$(cat "$out/dist/revision")" --build-context "distribution=$out" \
    -f "$out/dist/Dockerfile" "$testroot/src"
}
# An unrelated central declaration must not change the resolved tracker graph.
sed -i '/Include="Celly"/a\    <PackageVersion Include="Duck.Unreferenced.Test" Version="1.0.0" />' "$props"
grep -q Duck.Unreferenced.Test "$props"
build > "$testroot/unrelated.log" 2>&1 || { tail -40 "$testroot/unrelated.log"; exit 1; }
echo 'PASS unrelated central package'
# A successful restore of a different shipped version must fail at the comparison, not on a network error.
sed -i '/Include="Google.Protobuf"/s/3\.34\.1/3.34.0/' "$props"
if build > "$testroot/changed.log" 2>&1; then echo 'Accepted a changed dependency' >&2; exit 1; fi
grep -F 'google.protobuf/3.34.0/google.protobuf.3.34.0.nupkg' "$testroot/changed.log"
grep -F 'google.protobuf/3.34.1/google.protobuf.3.34.1.nupkg' "$testroot/changed.log"
echo 'PASS changed Google.Protobuf refused'
