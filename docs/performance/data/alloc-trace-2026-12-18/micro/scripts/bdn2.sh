set -e
set -f
export PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH
export DOTNET_ROOT=$HOME/.dotnet
export DOTNET_CLI_TELEMETRY_OPTOUT=1
OUT=/mnt/c/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/micro/out
ART=$HOME/wt-artifacts-alloc-trace-micro
cd ~/wt/alloc-trace-micro-22891ae/Princz.Outbox.Benchmark
set +e
dotnet bin/Release/net10.0/Princz.Outbox.Benchmark.dll --filter '*KafkaClientMessageBenchmark*' --job Short --memory --artifacts $ART > $OUT/bdn-run2.log 2>&1
echo "exit $?"
cat $ART/results/*KafkaClientMessageBenchmark-report-github.md
