2026-12-18T15:14:36Z arm rabbit-b512 (trace): dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker rabbitmq --bytes 512 --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/rabbit-b512.json
counts-before 2026-12-18T15:15:11.838Z 69000 69000 69000 68977 68977 
2026-12-18T15:15:11Z window start pid 849493
2026-12-18T15:16:12Z trace end
counts-at-60s 2026-12-18T15:16:11.987Z 189300 189300 189300 189207 189207 
counts-after-trace 2026-12-18T15:16:12.154Z 189600 189600 189600 189396 189396 
exit 0
2026-12-18T15:16:39Z harness end
