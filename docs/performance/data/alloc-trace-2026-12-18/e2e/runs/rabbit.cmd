2026-12-18T11:40:20Z arm rabbit: dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker rabbitmq --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/rabbit.json
counts-before 2026-12-18T11:40:55.476Z 68800 68800 68700 68700 68700 
2026-12-18T11:40:55Z trace start pid 769872
2026-12-18T11:41:55Z trace end
counts-after 2026-12-18T11:41:56.370Z 186400 186400 186200 164461 164461 
exit 134
2026-12-18T11:43:15Z harness end
