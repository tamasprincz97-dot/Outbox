#!/usr/bin/env bash
# Packs all library packages at one fixed release version (for nuget.org), into a clean output directory.
# Usage: ci/pack-release.sh <version> [out]. ci/pack.sh packs per-commit preview versions (the "Preview packages" workflow artifact).
set -euo pipefail
shopt -s nullglob
version="${1:?Usage: ci/pack-release.sh <version> [out]}"
out="${2:-artifacts/release}"

if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ ]]; then
  echo "Version '$version' is not SemVer (e.g. 0.1.0 or 0.2.0-preview.1)." >&2
  exit 1
fi
echo "version=$version"

mkdir -p -- "$out"
existing=("$out"/*.nupkg)
if (( ${#existing[@]} != 0 )); then
  echo "Use a fresh output directory for each package build: $out already contains packages." >&2
  exit 1
fi

mapfile -t projects < <(grep -l '<PackageId>' ./*/*.csproj)
expected=14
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
