#!/bin/sh
set -eu

if [ "$#" -ne 2 ]; then
  printf 'Usage: %s <source-root> <dedicated-output-directory>\n' "$0" >&2
  exit 2
fi

source_root="$1"
output_dir="$2"
output_jar="$output_dir/autoref-game-log-agent.jar"
output_hash="$output_jar.sha256"
if [ -e "$output_jar" ] || [ -e "$output_hash" ]; then
  printf 'Refusing to replace an existing AutoRef agent or comparison file in %s\n' "$output_dir" >&2
  exit 1
fi

build_root=$(mktemp -d "${TMPDIR:-/tmp}/duck-autoref-game-log-agent.XXXXXX")
trap 'rm -rf "$build_root"' EXIT HUP INT TERM
mkdir -p "$build_root/classes" "$output_dir"
javac --release 17 -d "$build_root/classes" \
  "$source_root/Testing/Duck.Testing.AppHost/AutoRefGameLogAgent/AutoRefGameLogAgent.java"
printf 'Premain-Class: edu.ibis.duck.autoref.AutoRefGameLogAgent\nCan-Redefine-Classes: false\n\n' \
  > "$build_root/manifest.mf"
jar --create --file "$output_jar" --manifest "$build_root/manifest.mf" -C "$build_root/classes" .
test -n "$(jar --list --file "$output_jar" | grep '^edu/ibis/duck/autoref/AutoRefGameLogAgent.class$')"
sha256sum "$output_jar" \
  "$source_root/Testing/Duck.Testing.AppHost/AutoRefGameLogAgent/AutoRefGameLogAgent.java" > "$output_hash"
