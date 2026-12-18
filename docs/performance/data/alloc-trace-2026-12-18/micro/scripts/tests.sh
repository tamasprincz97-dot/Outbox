set -e
export PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH
export DOTNET_ROOT=$HOME/.dotnet
OUT=/mnt/c/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/micro/out
mkdir -p $OUT
cd ~/wt/alloc-trace-micro-22891ae
dotnet --version
dotnet build -c Release Princz.Outbox.Test/Princz.Outbox.Test.csproj > $OUT/test-build.log 2>&1 || { tail -40 $OUT/test-build.log; exit 1; }
F='FullyQualifiedName~OutboxDispatcherAllocationTests|FullyQualifiedName~OutboxWorkerAllocationTests|FullyQualifiedName~SerializerAllocationTests|FullyQualifiedName~InboxConsumerIdTests|FullyQualifiedName~TraceParentUtf8Tests|FullyQualifiedName~OutboxMessageBatchTests|FullyQualifiedName~OutboxDispatcherWindowTests|FullyQualifiedName~OutboxIntegrationBundleTests|FullyQualifiedName~OutboxPhaseDeadlineTests|FullyQualifiedName~OutboxDispatcherDetailTests|FullyQualifiedName~RabbitMqPublisherFastPathTests'
set +e
dotnet test -c Release --no-build Princz.Outbox.Test/Princz.Outbox.Test.csproj --filter "$F" --logger "trx;LogFileName=$OUT/tests.trx" --logger "console;verbosity=normal" > $OUT/tests.log 2>&1
echo "exit $?"
tail -15 $OUT/tests.log
