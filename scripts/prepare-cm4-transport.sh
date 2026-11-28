#!/bin/sh
set -eu

if [ "$#" -ne 2 ]; then
  printf 'Usage: %s <source-root> <dedicated-output-directory>\n' "$0" >&2
  exit 2
fi

source_root="$1"
output_dir="$2"
mkdir -p "$output_dir"
helper="$output_dir/cm4-transport-control"
manifest="$output_dir/cm4-transport-control.sha256"
if [ -e "$helper" ] || [ -e "$manifest" ]; then
  printf 'Refusing to replace an existing CM4 helper or comparison file in %s\n' "$output_dir" >&2
  exit 1
fi

cd "$source_root"
if ! command -v cc >/dev/null 2>&1; then
  printf 'The selected fixed Crane image does not provide cc; no CM4 helper was generated and Duck was not started.\n' >&2
  exit 1
fi
cc -std=c11 -O2 -Wall -Wextra -Werror -pedantic -static \
  -I native/cm4-transport \
  native/cm4-transport/transport_core.c \
  native/cm4-transport/transport_control_frontend.c \
  native/cm4-transport/transport_path_policy.c \
  native/cm4-transport/transport_server_posix.c \
  native/cm4-transport/control_main_posix.c \
  -o "$helper"

program_headers=$(readelf --program-headers "$helper") || {
  printf 'Could not inspect CM4 helper program headers with readelf.\n' >&2
  exit 1
}
if printf '%s\n' "$program_headers" | grep -q 'INTERP'; then
  printf 'CM4 helper unexpectedly declares an ELF interpreter\n' >&2
  exit 1
fi
dynamic_entries=$(readelf --dynamic "$helper" 2>&1) || {
  printf 'Could not inspect CM4 helper dynamic entries with readelf.\n' >&2
  exit 1
}
if printf '%s\n' "$dynamic_entries" | grep -q '(NEEDED)'; then
  printf 'CM4 helper unexpectedly declares dynamic dependencies\n' >&2
  exit 1
fi

sha256sum \
  "$helper" \
  native/cm4-transport/control_main_posix.c \
  native/cm4-transport/transport_control_frontend.c \
  native/cm4-transport/transport_control_frontend.h \
  native/cm4-transport/transport_core.c \
  native/cm4-transport/transport_core.h \
  native/cm4-transport/transport_path_policy.c \
  native/cm4-transport/transport_path_policy.h \
  native/cm4-transport/transport_server_posix.c \
  native/cm4-transport/transport_server_posix.h > "$manifest"
test "$(wc -l < "$manifest" | tr -d ' ')" -eq 10
