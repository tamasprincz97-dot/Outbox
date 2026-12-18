2026-12-18T15:05:10Z arm amqp10-rerun (trace): dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker rabbitmq-amqp10 --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/amqp10-rerun.json
counts-before 2026-12-18T15:05:46.044Z 69500 69500 69500 69487 69487 
2026-12-18T15:05:46Z window start pid 824630
2026-12-18T15:06:46Z trace end
counts-at-60s 2026-12-18T15:06:46.191Z 189800 189800 189700 176211 176211 
counts-after-trace 2026-12-18T15:06:46.367Z 189900 189900 189900 176280 176280 
exit 0
2026-12-18T15:07:37Z harness end
