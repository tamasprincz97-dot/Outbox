2026-12-18T11:49:04Z arm dekaf: dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker kafka-dekaf --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/dekaf.json
counts-before 2026-12-18T11:49:39.758Z 67400 67400 67400 67356 67356 
2026-12-18T11:49:39Z trace start pid 772758
2026-12-18T11:50:40Z trace end
counts-after 2026-12-18T11:50:40.318Z 187100 187100 187000 175589 175589 
exit 0
2026-12-18T11:52:12Z harness end
