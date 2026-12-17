#!/usr/bin/env bash
# Only the serialized, tested upstream main job can promote a release.
set -euo pipefail
test "$GITHUB_REPOSITORY" = ibis-ssl/Duck
test "$GITHUB_REF" = refs/heads/main
test "$GITHUB_EVENT_NAME" = push
test "$IMAGE" = ghcr.io/ibis-ssl/duck-tracker
[[ "$GITHUB_SHA" =~ ^[0-9a-f]{40}$ ]]
check_tip() {
  local tip
  tip=$(gh api "repos/$GITHUB_REPOSITORY/git/ref/heads/main" --jq .object.sha)
  if [[ "$tip" != "$GITHUB_SHA" ]]; then
    echo "main has advanced; skipping promotion" >> "$GITHUB_STEP_SUMMARY"
    exit 0
  fi
}
digest() {
  docker buildx imagetools inspect "$1" | awk '$1=="Digest:"{print $2}'
}
check_tip
tag="$IMAGE:sha-$GITHUB_SHA"
# No credentials in this probe. Reject existing tags and ambiguous registry failures.
token=$(curl -q -fsS --max-time 20 'https://ghcr.io/token?service=ghcr.io&scope=repository:ibis-ssl/duck-tracker:pull' |
  jq -er '.token | select(length>0)')
response="$RUNNER_TEMP/duck-manifest"
status=$(printf 'header = "Authorization: Bearer %s"\n' "$token" |
  curl -q --config - -sS --max-time 20 -o "$response" -w '%{http_code}' \
    -H 'Accept: application/vnd.docker.distribution.manifest.v2+json, application/vnd.oci.image.manifest.v1+json' \
    "https://ghcr.io/v2/ibis-ssl/duck-tracker/manifests/sha-$GITHUB_SHA")
test "$status" = 404 || { echo "Refusing SHA tag write: HTTP $status" >&2; exit 1; }
jq -e '.errors[0].code == "MANIFEST_UNKNOWN"' "$response"
printf '%s' "$GH_TOKEN" | docker login ghcr.io -u "$GITHUB_ACTOR" --password-stdin
trap 'docker logout ghcr.io >/dev/null' EXIT
docker push "$tag"
published=$(digest "$tag")
[[ "$published" =~ ^sha256:[a-f0-9]{64}$ ]]
echo "$IMAGE@$published" >> "$GITHUB_STEP_SUMMARY"
check_tip
docker tag "$tag" "$IMAGE:main"
docker push "$IMAGE:main"
test "$(digest "$IMAGE:main")" = "$published"
