#!/usr/bin/env bash
# Idea 9: EF saves with and without Npgsql's automatic preparation, from one build, in alternating rounds.
# Usage: prepare.sh [rounds, even, default 6] [saves, default 1000] [encoded bytes, default 8192] [arms, comma separated]
# Each round runs both connection arms in a fresh process: "unprepared" is OUTBOX_COMPARISON_CONNECTION as it is, "prepared"
# appends Max Auto Prepare=20;Auto Prepare Min Usages=2. The order flips every round. Every JSON line names its arm in
# "interceptor" and the connection's own values in "maxAutoPrepare" and "autoPrepareMinUsages".
set -euo pipefail
cd "$(dirname "$0")/../../.."
rounds=${1:-6}
saves=${2:-1000}
bytes=${3:-8192}
usage='Usage: prepare.sh [rounds, even] [saves] [encoded bytes, at least 128] [arms, comma separated]'
if ! [[ $rounds =~ ^[1-9][0-9]*$ ]] || ((rounds % 2)) || ! [[ $saves =~ ^[1-9][0-9]*$ ]] || ! [[ $bytes =~ ^[1-9][0-9]*$ ]] || ((bytes < 128)); then
    echo "$usage" >&2
    exit 2
fi
: "${OUTBOX_COMPARISON_CONNECTION:?Select a disposable PostgreSQL server}"
lower=${OUTBOX_COMPARISON_CONNECTION,,}
if [[ ${lower// /} == *autoprepare* ]]; then
    echo 'OUTBOX_COMPARISON_CONNECTION already sets automatic preparation, so the two arms would not differ.' >&2
    exit 2
fi
base=${OUTBOX_COMPARISON_CONNECTION%;}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
dotnet build benchmarks/Experiments/e18-ef-save -c Release -v q -nologo -p:GeneratePackageOnBuild=false -p:RunAnalyzers=false -o "$work" >&2
for ((round=1; round<=rounds; round++)); do
    order=(unprepared prepared)
    if ((round % 2 == 0)); then order=(prepared unprepared); fi
    for arm in "${order[@]}"; do
        connection=$base
        if [[ $arm == prepared ]]; then connection="$base;Max Auto Prepare=20;Auto Prepare Min Usages=2"; fi
        OUTBOX_COMPARISON_CONNECTION=$connection dotnet "$work/e18-ef-save.dll" "$round" "$saves" "$bytes" "$arm" ${4:+"$4"}
    done
done
