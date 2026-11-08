# QueryUnprocessedOutboxMessagesBenchmark — 2026-11-08

Same environment, 1 000 000 rows, 10 000 per batch. Legacy rows exercise OutboxDbMethods / GetUnprocessedMessagesService; the baseline row was run separately with the same settings.

| Method                      | TotalItems | BatchSize | Mean     | Error   | StdDev  | Rank | Completed Work Items | Lock Contentions | Allocated |
|---------------------------- |----------- |---------- |---------:|--------:|--------:|-----:|---------------------:|-----------------:|----------:|
| EfCoreRawSqlAsyncEnumerable | 1000000    | 10000     | 163.0 ms | 1.05 ms | 0.87 ms |    1 |              48.0000 |                - |   3.84 MB |
| EfCoreRawSql                | 1000000    | 10000     | 389.8 ms | 3.30 ms | 2.75 ms |    2 |              77.0000 |                - |   3.85 MB |
| EfCoreLinq                  | 1000000    | 10000     | 388.1 ms | 4.46 ms | 3.72 ms |    2 |              63.0000 |                - |   3.85 MB |
| NpgSqlCommand               | 1000000    | 10000     | 410.9 ms | 4.42 ms | 4.14 ms |    3 |               6.0000 |                - |    3.2 MB |

| CurrentStoreReadBatch (baseline) | 1000000 | 10000 | 12.14 ms | 1.401 ms | 1.242 ms | – | 72 | – | 32.82 KB |
