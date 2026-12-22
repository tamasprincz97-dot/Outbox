#!/usr/bin/env bash
# Build the claim before and after the single-round-trip change from one snapshot, then run both in alternating order.
# Usage: compare.sh [rounds] [claims] [group size] [snapshot]. Files in the checkout are not changed.
set -euo pipefail
cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
rounds=${1:-4}
claims=${2:-500}
group=${3:-100}
snapshot=${4:-HEAD}
if ! [[ $rounds =~ ^[1-9][0-9]*$ ]] || ((rounds % 2)); then
    echo 'Choose an even number of rounds for balanced ordering.' >&2
    exit 2
fi
: "${OUTBOX_COMPARISON_CONNECTION:?Select a disposable PostgreSQL server}"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
project=benchmarks/Experiments/e19-inbox-lock-wait
claim=Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql
previous=0567450
for build in before after; do
    root=$work/$build
    mkdir -p "$root"
    git archive "$snapshot" Directory.Build.props Directory.Build.targets Directory.Packages.props nuget.config README.md \
        Princz.Outbox{,.Abstractions,.Persistence.Npgsql} | tar -x -C "$root"
    mkdir -p "$root/$project"
    cp "$project"/{Program.cs,*.csproj} "$root/$project/"
    if [[ $build == before ]]; then
        rm "$root/$claim/NpgsqlLockLimitedInsert.cs"
        git show "$previous:$claim/NpgsqlInboxInsert.cs" > "$root/$claim/NpgsqlInboxInsert.cs"
    fi
done
for build in before after; do
    dotnet build "$work/$build/$project" -c Release -v q -nologo -p:GeneratePackageOnBuild=false -p:RunAnalyzers=false \
        -o "$work/$build/out" >&2 &
done
wait %1
wait %2
for build in before after; do cp Princz.Outbox.Persistence.Npgsql/outbox.sql "$work/$build/out/"; done
for ((round=1; round<=rounds; round++)); do
    order=(before after)
    if ((round % 2 == 0)); then order=(after before); fi
    for build in "${order[@]}"; do
        dotnet "$work/$build/out/e19-inbox-lock-wait.dll" "$round" "$claims" "$group" "$build"
    done
done
