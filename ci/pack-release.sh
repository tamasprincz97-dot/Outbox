#!/usr/bin/env bash
# Packs all library packages at one fixed release version (for nuget.org), into a clean output directory.
# Usage: ci/pack-release.sh <version> [out]. ci/pack.sh packs per-commit preview versions (the "Preview packages" workflow artifact).
set -euo pipefail
shopt -s nullglob
version="${1:?Usage: ci/pack-release.sh <version> [out]}"
out="${2:-artifacts/release}"

if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ ]]; then
  echo "Version '$version' is not SemVer (e.g. 0.2.0 or 0.3.0-preview.1)." >&2
  exit 1
fi
echo "version=$version"

# Most packages show README.md on nuget.org, and there it must describe the packages, not the main branch.
if grep -q 'This page describes the `main` branch' README.md; then
  echo "README.md still says that it describes the main branch. Remove that notice before packing a release." >&2
  exit 1
fi

if ! grep -q "^| Status |.*\`$version\`" README.md || grep -q 'from the version after' README.md; then
  echo "README.md does not describe version $version: update its Status row, and every 'from the version after ...'." >&2
  exit 1
fi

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

# The packages use each other's internals, so every Princz.Outbox.* dependency must be exactly this version
# ([version], set by Directory.Build.targets). A minimum range (>= version) lets NuGet mix versions.
bad=0
for package in "${packages[@]}"; do
  nuspec=$(unzip -p "$package" '*.nuspec')
  while IFS= read -r dependency; do
    [[ -z "$dependency" ]] && continue
    id=$(sed -n 's/.*id="\([^"]*\)".*/\1/p' <<<"$dependency")
    range=$(sed -n 's/.*version="\([^"]*\)".*/\1/p' <<<"$dependency")
    if [[ "$range" != "[$version]" ]]; then
      echo "$(basename -- "$package"): dependency $id has version '$range', expected '[$version]'." >&2
      bad=1
    fi
  done < <(grep -o '<dependency [^>]*id="Princz\.Outbox[^"]*"[^>]*>' <<<"$nuspec" || true)
done
if (( bad != 0 )); then
  echo "Sibling Princz.Outbox.* dependencies must be exact. See Directory.Build.targets." >&2
  exit 1
fi
echo "Every Princz.Outbox.* dependency is exactly [$version]."

# The schema scripts must be in the package: the error for a missing table points there.
npgsql="$out/Princz.Outbox.Persistence.Npgsql.$version.nupkg"
for script in outbox.sql outbox-split.sql; do
  if ! unzip -p "$npgsql" "sql/$script" | cmp -s - "Princz.Outbox.Persistence.Npgsql/$script"; then
    echo "$(basename -- "$npgsql") lacks sql/$script, or holds another version of it." >&2
    exit 1
  fi
done
echo "The schema scripts are in $(basename -- "$npgsql")."
echo "Packed ${#packages[@]} packages into $out."
