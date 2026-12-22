#!/usr/bin/env bash
# Build twice from one snapshot. Replace only one file, by default the interceptor, never files in the checkout.
# Usage: compare.sh [rounds] [saves] [bytes] [snapshot] [previous revision] [replaced file] [arms, comma separated]
set -euo pipefail
cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
rounds=${1:-6}
saves=${2:-1000}
bytes=${3:-8192}
if ! [[ $rounds =~ ^[1-9][0-9]*$ ]] || ((rounds % 2)); then
    echo 'Choose an even number of rounds for balanced ordering.' >&2
    exit 2
fi
: "${OUTBOX_COMPARISON_CONNECTION:?Select a disposable PostgreSQL server}"
snapshot=${4:-HEAD}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
project=benchmarks/Experiments/e18-ef-save
replaced=${6:-Princz.Outbox.Persistence.EFCore/EFCore/OutboxSaveChangesInterceptor.cs}
git archive "$snapshot" Directory.Build.props Directory.Build.targets Directory.Packages.props nuget.config README.md \
    Princz.Outbox{,.Abstractions,.Persistence.Npgsql,.Persistence.EFCore} | tar -x -C "$work"
mkdir -p "$work/$project"
cp "$project"/{Program.cs,*.csproj} "$work/$project/"
current=$(git rev-parse --short "$snapshot")
previous=${5:-22891ae}
for revision in "$previous" "$current"; do
    git show "$revision:$replaced" > "$work/$replaced"
    dotnet build "$work/$project" -c Release -p:GeneratePackageOnBuild=false -p:RunAnalyzers=false >&2
    cp -r "$work/$project/bin/Release/net10.0" "$work/$revision"
done
for ((round=1; round<=rounds; round++)); do
    order=("$previous" "$current")
    if ((round % 2 == 0)); then order=("$current" "$previous"); fi
    for revision in "${order[@]}"; do
        dotnet "$work/$revision/e18-ef-save.dll" "$round" "$saves" "$bytes" "$revision" ${7:+"$7"}
    done
done
