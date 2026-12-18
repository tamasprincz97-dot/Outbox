#!/bin/bash
# usage: smoke.sh <label> <harness args...>
export PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH
export DOTNET_ROOT=$HOME/.dotnet
cd ~/wt/alloc-trace-e2e-22891ae
D=~/wt/alloc-trace-data-2026-12-18/e2e/smoke
mkdir -p $D
label=$1; shift
dll=benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll
dotnet $dll "$@" --output $D/$label.json > $D/$label.log 2>&1
echo "exit $?"
grep -v '^\s*$' $D/$label.log | head -30
python3 - $D/$label.json <<'EOF'
import json,sys
r=json.load(open(sys.argv[1]))
for k in ['producerMessagesPerSecond','businessCommittedMessagesPerSecond','cpu','gc','measurementScope']:
    print(k, json.dumps(r.get(k))[:600])
print([k for k in r.keys()])
EOF
