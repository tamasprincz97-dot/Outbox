#!/bin/bash
# usage: arm.sh <label> <harness args...>
# Runs the harness at a fixed offered rate, attaches dotnet-trace (gc-verbose) after a warm-up, collects 60 s.
export PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH
export DOTNET_ROOT=$HOME/.dotnet
# The container's /dev/shm is 64 MB; a parallel verification query failed with SQLSTATE 53100 in the first rabbit arm.
export OUTBOX_COMPARISON_CONNECTION='Host=127.0.0.1;Port=55432;Username=postgres;Password=outbox_compare;Options=-c max_parallel_workers_per_gather=0'
cd ~/wt/alloc-trace-e2e-22891ae
D=~/wt/alloc-trace-data-2026-12-18/e2e
label=$1; shift
dll=benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll
common="--offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120"
echo "$(date -u +%FT%TZ) arm $label: dotnet $dll $common $* --output $D/$label.json" | tee $D/$label.cmd
dotnet $dll $common "$@" --output $D/$label.json > $D/$label.log 2>&1 &
pid=$!
sleep 35
S=/mnt/c/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/e2e
echo "counts-before $(bash $S/counts.sh)" >> $D/$label.cmd
echo "$(date -u +%FT%TZ) trace start pid $pid" >> $D/$label.cmd
dotnet-trace collect -p $pid --profile gc-verbose --providers System.Runtime:0:5:EventCounterIntervalSec=1 --duration 00:00:01:00 -o $D/$label.nettrace > $D/$label.trace.log 2>&1
echo "$(date -u +%FT%TZ) trace end" >> $D/$label.cmd
echo "counts-after $(bash $S/counts.sh)" >> $D/$label.cmd
wait $pid
echo "exit $?" >> $D/$label.cmd
echo "$(date -u +%FT%TZ) harness end" >> $D/$label.cmd
cat $D/$label.cmd
ls -la $D/$label.nettrace
python3 /mnt/c/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/e2e/peek.py $D/$label.json cpu processScopes measurementWindowSeconds BacklogAtWindowEnd firstBusinessHandlerMessagesPerSecond inboxMeanGroup dispatchBatchSizes admittedMessages
