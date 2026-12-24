#!/usr/bin/env bash
# Idea 11: the handler path of the library (marker, business insert, commit) against one statement, in alternating rounds.
# Usage: statement.sh [rounds, even, default 6] [messages per arm, default 1000] [delay ms each way, default 0.25]
# A delay above 0 puts benchmarks/Outbox.Gates/delay_proxy.py in front of OUTBOX_COMPARISON_CONNECTION, so every round trip
# grows by twice the delay plus the proxy's own cost; 0 connects directly. Each round runs a fresh process with the arms
# handler, statement and round-trip, in reversed order every second round. The last lines apply the rule of idea 11:
# the statement's p50 is lower than the handler's by at least the round-trip arm's p50 of the same round.
set -euo pipefail
cd "$(dirname "$0")/../../.."
rounds=${1:-6}
messages=${2:-1000}
delay=${3:-0.25}
if ! [[ $rounds =~ ^[1-9][0-9]*$ ]] || ((rounds % 2)) || ! [[ $messages =~ ^[1-9][0-9]*$ ]] || ((messages < 100)) ||
    ! [[ $delay =~ ^[0-9]+(\.[0-9]+)?$ ]]; then
    echo 'Usage: statement.sh [rounds, even] [messages per arm, at least 100] [delay ms each way, 0 for none]' >&2
    exit 2
fi
: "${OUTBOX_COMPARISON_CONNECTION:?Select a disposable PostgreSQL server}"
work=$(mktemp -d)
proxy=
trap '[ -z "$proxy" ] || kill "$proxy" 2>/dev/null; rm -rf "$work"' EXIT
dotnet build benchmarks/Experiments/e19-inbox-lock-wait -c Release -v q -nologo -p:GeneratePackageOnBuild=false -p:RunAnalyzers=false -o "$work/out" >&2
connection=$OUTBOX_COMPARISON_CONNECTION
if awk -v d="$delay" 'BEGIN { exit !(d > 0) }'; then
    host=$(grep -oiP '(^|;)\s*(host|server)\s*=\s*\K[^;]+' <<<"$connection") || { echo 'No Host in the connection string.' >&2; exit 2; }
    port=$(grep -oiP '(^|;)\s*port\s*=\s*\K[0-9]+' <<<"$connection") || port=5432
    local_port=$(python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
    python3 benchmarks/Outbox.Gates/delay_proxy.py "$local_port" "$host" "$port" "$delay" >&2 &
    proxy=$!
    sleep 1
    connection=$(sed -E 's/(^|;)\s*(host|server)\s*=[^;]*/\1Host=127.0.0.1/I; s/(^|;)\s*port\s*=[^;]*//I' <<<"$connection")";Port=$local_port"
fi
for ((round=1; round<=rounds; round++)); do
    OUTBOX_COMPARISON_CONNECTION=$connection dotnet "$work/out/e19-inbox-lock-wait.dll" "$round" "$messages" 2 "delay-$delay" handler,statement,round-trip
done | tee "$work/rounds.jsonl"
python3 - "$work/rounds.jsonl" <<'PY'
import json, sys, collections
p50 = collections.defaultdict(dict)
for line in open(sys.argv[1]):
    r = json.loads(line); p50[r["round"]][r["arm"]] = r["claimP50Us"]
wins = 0
for n, a in sorted(p50.items()):
    gain = a["handler"] - a["statement"]; win = gain >= a["round-trip"]; wins += win
    print(f"round {n}: handler p50 - statement p50 = {gain:.1f} us, one round trip {a['round-trip']:.1f} us, lower by a round trip: {'yes' if win else 'no'}")
print(f"lower by at least one round trip in {wins} of {len(p50)} rounds; the rule of idea 11 needs 5 of 6")
PY
