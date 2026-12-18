set -e
set -f
export PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH
export DOTNET_ROOT=$HOME/.dotnet
export DOTNET_CLI_TELEMETRY_OPTOUT=1
OUT=/mnt/c/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/micro/out
ART=$HOME/wt-artifacts-alloc-trace-micro
mkdir -p $OUT $ART
cd ~/wt/alloc-trace-micro-22891ae/Princz.Outbox.Benchmark
dotnet build -c Release > $OUT/bdn-build.log 2>&1 || { tail -40 $OUT/bdn-build.log; exit 1; }
FILTERS='*Amqp10MessageBenchmark* *KafkaClientMessageBenchmark* *BatchTimeLimitBenchmark* *AmqpTypeNameBenchmark* *N22_PerTypeSerializerWrite* *I01_* *I02_* *I03_* *I04_* *I05_* *I06_* *N28_* *N27_* *N23_* *N24_* *M01_* *M02_* *M08_* *M18_* *M19_* *M21_* *M22_* *M23_* *M03_* *M05_* *M11_* *M12_* *M13_* *M14_* *M15_* *M16_* *M04_* *M06_* *M07_* *M10_* *M20_* *M24_* *N02_* *N03_*'
dotnet bin/Release/net10.0/Princz.Outbox.Benchmark.dll --list flat --filter $FILTERS > $OUT/bdn-list.txt 2>&1
wc -l $OUT/bdn-list.txt
set +e
dotnet bin/Release/net10.0/Princz.Outbox.Benchmark.dll --filter $FILTERS --job Short --memory --artifacts $ART > $OUT/bdn-run.log 2>&1
echo "exit $?"
ls $ART/results
