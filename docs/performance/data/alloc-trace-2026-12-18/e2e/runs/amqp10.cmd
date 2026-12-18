2026-12-18T11:43:15Z arm amqp10: dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --offered-rate 2000 --messages 200000 --warmup 2000 --consumers 8 --run-timeout-seconds 400 --drain-timeout-seconds 120 --broker rabbitmq-amqp10 --output /home/tamas/wt/alloc-trace-data-2026-12-18/e2e/amqp10.json
counts-before 2026-12-18T11:43:50.419Z 68500 68500 68500 68434 68434 
2026-12-18T11:43:50Z trace start pid 770672
2026-12-18T11:44:50Z trace end
counts-after 2026-12-18T11:44:50.920Z 164100 164100 164000 139096 139096 
exit 134
2026-12-18T11:45:53Z harness end
2026-12-18T11:45:53Z trace end
counts-after 2026-12-18T11:45:53.096Z psql: error: connection to server on socket "/var/run/postgresql/.s.PGSQL.5432" failed: FATAL:  database "-At" does not exist 
exit 134
2026-12-18T11:45:53Z harness end
