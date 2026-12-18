2026-12-18T11:45:53Z arm kafka: dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker kafka --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/kafka.json
counts-before 2026-12-18T11:46:28.319Z 67000 67000 66900 65268 65268 
2026-12-18T11:46:28Z trace start pid 771826
2026-12-18T11:47:28Z trace end
counts-after 2026-12-18T11:47:29.243Z 184800 184800 184700 155740 155740 
exit 0
2026-12-18T11:49:03Z harness end
