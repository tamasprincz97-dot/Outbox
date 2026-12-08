#!/usr/bin/env bash
# Packs all library packages into a clean output directory. Publication is a separate CI step.
set -euo pipefail
shopt -s nullglob
out="${1:-artifacts/packages}"

if [[ "$(git rev-parse --is-shallow-repository)" == true ]]; then git fetch --quiet --unshallow; fi
base=$(sed -n 's:.*<Version>\([0-9]*\.[0-9]*\.[0-9]*\).*</Version>.*:\1:p' Princz.Outbox.Abstractions/Princz.Outbox.Abstractions.csproj)
[[ -n "$base" ]] || { echo "Could not read the package base version." >&2; exit 1; }

if [[ -n "${LATCHKEY_CI_RUN_ID:-}" ]]; then
  # Encode the opaque run identifier without losing characters that SemVer cannot accept.
  run_id=$(printf '%s' "$LATCHKEY_CI_RUN_ID" | od -An -v -tx1 | tr -d '[:space:]')
  attempt=${LATCHKEY_CI_ATTEMPT:?Latchkey must supply the attempt number}
  [[ "$attempt" =~ ^[0-9]+$ ]] || { echo "Invalid Latchkey attempt number." >&2; exit 1; }
  build_id="r$run_id.a$attempt"
elif [[ -n "${GITHUB_RUN_ID:-}" ]]; then
  # GitHub's run id and attempt are plain numbers, valid SemVer identifiers as they are.
  build_id="gh$GITHUB_RUN_ID.a${GITHUB_RUN_ATTEMPT:?GitHub must supply the attempt number}"
else
  build_id="local.$(date -u +%Y%m%d%H%M%S).p$$.n$RANDOM$RANDOM"
fi

version="$base-preview.$(git rev-list --count HEAD).g$(git rev-parse --short=7 HEAD).$build_id"
echo "version=$version"

mkdir -p -- "$out"
existing=("$out"/*.nupkg)
if (( ${#existing[@]} != 0 )); then
  echo "Use a fresh output directory for each package build: $out already contains packages." >&2
  exit 1
fi

mapfile -t projects < <(grep -l '<PackageId>' ./*/*.csproj)
expected=15
if (( ${#projects[@]} != expected )); then
  echo "Found ${#projects[@]} package projects, expected $expected." >&2
  exit 1
fi

dotnet build Princz.Outbox.sln -c Release -p:Version="$version" -p:GeneratePackageOnBuild=false
for project in "${projects[@]}"; do
  dotnet pack "$project" -c Release --no-build -p:Version="$version" -o "$out"
done

packages=("$out"/*."$version".nupkg)
if (( ${#packages[@]} != expected )); then
  echo "Packed ${#packages[@]} packages, expected $expected." >&2
  exit 1
fi
echo "Packed ${#packages[@]} packages into $out."
