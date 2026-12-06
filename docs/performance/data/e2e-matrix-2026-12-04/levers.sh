#!/usr/bin/env bash
# usage: levers.sh <rounds> <arms-file>   arms-file: one arm per line, "label | harness args [| other dll]"
# Interleaved rounds, one line per run: handler-entry rate, business commit rate, p50/p99 commit-to-handler,
# the longest pause between two handler entries (a stall marker), mean inbox group size.
set -u
rounds=$1; arms=$2
here=$(cd "$(dirname "$0")" && pwd -W)
dll=/c/Users/tamas/source/repos/Outbox/benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll
for round in $(seq "$rounds"); do
    while IFS='|' read -r label args armdll; do
        [ -z "${label// }" ] && continue
        out="$here/lever-run.json"; rm -f "$out" "$out.incomplete.json"
        # shellcheck disable=SC2086
        armdll=$(echo "${armdll:-}" | xargs); dotnet "${armdll:-$dll}" $args --output "$out" > "$here/lever-run.log" 2>&1 < /dev/null
        python -I - "$out" "$round" "$label" <<'EOF'
import json, sys
path, rnd, label = sys.argv[1:]
try:
    d = json.load(open(path, encoding='utf-8-sig'))
except Exception as e:
    print(f"r{rnd} {label.strip():34s} FAILED {e}"); sys.exit()
r = d['report']
t = sorted(x['firstHandlerAtMs'] for x in d['results'] if x['firstHandlerAtMs'])
gap = max(b - a for a, b in zip(t, t[1:]))
h = r['inboxGroupHistogram']; groups = sum(x['count'] for x in h); mean = sum(x['size'] * x['count'] for x in h) / max(groups, 1)
c = r['producerCommitToFirstHandlerMs']
# rate after the producers stopped: the pipeline without the producers' load on PostgreSQL
last = max(x['producerCommitAtMs'] for x in d['results'])
tail = [x for x in t if x > last]
after = (len(tail) - 1) / (tail[-1] - tail[0]) * 1000 if len(tail) > 100 else float('nan')
print(f"r{rnd} {label.strip():34s} handler {r['firstBusinessHandlerMessagesPerSecond']:7.0f}/s  after-producers {after:7.0f}/s  producer {r['producerMessagesPerSecond']:7.0f}/s"
      f"  p50 {c['p50']:6.0f} ms  p99 {c['p99']:6.0f} ms  max-gap {gap:5.0f} ms  group {mean:4.1f}")
EOF
    done < "$arms"
done
