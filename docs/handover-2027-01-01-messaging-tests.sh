# The messaging and writer tests in both layouts, and the transaction handlers on PostgreSQL 18. Four parts at a time, about 11 minutes
# on 4 cores. Needs docker and a finished Release build. Run it from the root of the repository.
S=${OUT:-$(mktemp -d)}; export S; echo "output in $S"
N=FullyQualifiedName~; M="${N}Messaging"; T="${N}MessagingTracingTests"
r(){ # name layout image filter
 [ $2 = Split ] && export OUTBOX_TEST_LAYOUT=Split OUTBOX_TEST_SCHEMA=orders; [ $3 != - ] && export OUTBOX_TEST_POSTGRES_IMAGE=$3
 s=$(date +%s); dotnet test Princz.Outbox.Test -c Release --no-build --blame-hang-timeout 3m --blame-hang-dump-type none --results-directory $S/tr-$1 --logger "console;verbosity=detailed" --filter "$4" > $S/$1.txt 2>&1
 echo "== $1 $(($(date +%s)-s))s $(grep -E 'Total tests|^\s+(Passed|Failed|Skipped): ' $S/$1.txt | tr -s ' \n' ' ')"; grep -E '^\s+Failed Princz' $S/$1.txt|cut -c1-200; grep -A7 'Error Message' $S/$1.txt|cut -c1-200|head -24; }
export -f r
P1="${N}RabbitMqReceiverTests"; P2="${N}RabbitMqSessionTests"
P3="${N}GroupProcessorTests|${N}TransactionHandlerTests|${N}EntityFrameworkHandler|${N}HandlerTestTests"
P4="${N}NpgsqlRecordedBatchTests|${N}OutboxWriter|${N}EFCore|${N}TraceParentUtf8|${N}RecordedSql|${N}PackageBoundary"
P5="$M|${N}UnknownNameTests"; P6="${N}WireFormat|${N}OutboxSerializers|${N}PayloadFormat|${N}MessagePackOutbox|${N}StandaloneOutbox"
j(){ printf '%s\0' "$@"; }
{ for l in SingleTable Split; do for i in 1 5 4 6 3 2; do v=P$i; j ${l:0:2}$i $l - "${!v}"; done; done
j pg18 SingleTable postgres:18-alpine "${N}TransactionHandlerTests|${N}EntityFrameworkHandler"; } | xargs -0 -n4 -P4 bash -c 'r "$@"' _
echo finished
