2026-12-18T11:52:13Z arm jetstream: dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker jetstream --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/jetstream.json
counts-before 2026-12-18T11:52:48.551Z 68300 68300 68300 68147 68147 
2026-12-18T11:52:48Z trace start pid 775365
2026-12-18T11:53:48Z trace end
counts-after 2026-12-18T11:53:58.305Z 135700 135700 135600 108366 108366 
exit 0
2026-12-18T11:54:43Z harness end
