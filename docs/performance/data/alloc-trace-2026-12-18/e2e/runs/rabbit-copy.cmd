2026-12-18T15:09:45Z arm rabbit-copy (trace): dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker rabbitmq --outbox-writer copy --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/rabbit-copy.json
counts-before 2026-12-18T15:10:20.204Z 69000 69000 68900 66608 66608 
2026-12-18T15:10:20Z window start pid 838255
2026-12-18T15:11:20Z trace end
counts-at-60s 2026-12-18T15:11:20.361Z 136700 136700 132500 110762 110762 
counts-after-trace 2026-12-18T15:11:20.583Z 136700 136700 132500 110762 110762 
exit 0
2026-12-18T15:11:58Z harness end
