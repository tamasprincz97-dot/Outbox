2026-12-18T15:11:59Z arm rabbit-msgpack (trace): dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker rabbitmq --codec messagepack --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/rabbit-msgpack.json
counts-before 2026-12-18T15:12:34.413Z 68800 68800 68800 68748 68748 
2026-12-18T15:12:34Z window start pid 843804
counts-at-60s 2026-12-18T15:13:34.558Z 152300 152300 151400 132832 132832 
2026-12-18T15:13:34Z trace end
counts-after-trace 2026-12-18T15:13:34.761Z 152300 152300 151400 132836 132836 
exit 0
2026-12-18T15:14:36Z harness end
