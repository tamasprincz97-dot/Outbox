#!/usr/bin/env bash
# Copies the paths that exist into one directory for latchkey/artifact-upload, which fails on a path with no file.
#   collect.sh <directory> <path>...
set -uo pipefail
out=$1; shift
mkdir -p "$out"
for path in "$@"; do [ -e "$path" ] && cp -r --parents "$path" "$out"; done
[ -n "$(find "$out" -type f -print -quit)" ] || echo "nothing was written" > "$out/EMPTY.txt"
