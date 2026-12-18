2026-12-18T15:07:37Z arm rabbit-ef (trace): dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker rabbitmq --inbox ef --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/rabbit-ef.json
counts-before 2026-12-18T15:08:12.979Z 67700 67700 67700 65939 65939 
2026-12-18T15:08:13Z window start pid 833076
2026-12-18T15:09:13Z trace end
counts-at-60s 2026-12-18T15:09:13.134Z 142500 142500 141600 119089 119089 
counts-after-trace 2026-12-18T15:09:13.381Z 142500 142500 141600 119095 119095 
exit 0
2026-12-18T15:09:44Z harness end
