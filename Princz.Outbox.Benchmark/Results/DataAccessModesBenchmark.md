# DataAccessModesBenchmark — 2026-11-08

PostgreSQL 17 (Docker, localhost), .NET 10.0.10, Server GC, BenchmarkDotNet 0.15.8, 3 warm-up + 15 iterations, one invocation per iteration.
`CurrentStoreReadBatch` is the production read (row locks in a transaction). The other rows run the older unlocked query, which does not match the partial pending index.

| Method                        | TotalItems | BatchSize | Mean      | Error     | StdDev    | Ratio | RatioSD | Allocated   | Alloc Ratio |
|------------------------------ |----------- |---------- |----------:|----------:|----------:|------:|--------:|------------:|------------:|
| EfCoreRawSqlAsyncEnumerable   | 100000     | 100       | 12.320 ms | 0.9063 ms | 0.8478 ms |  8.99 |    0.69 |    55.88 KB |        7.25 |
| EfCoreLinqAsyncEnumerable     | 100000     | 100       | 10.980 ms | 0.2108 ms | 0.1869 ms |  8.01 |    0.33 |    55.64 KB |        7.22 |
| CurrentStoreReadBatch         | 100000     | 100       |  1.372 ms | 0.0600 ms | 0.0532 ms |  1.00 |    0.05 |     7.71 KB |        1.00 |
| NpgSqlCommand                 | 100000     | 100       | 10.441 ms | 0.1979 ms | 0.1652 ms |  7.62 |    0.31 |    27.82 KB |        3.61 |
| NpgSqlCommandPrepare          | 100000     | 100       | 10.260 ms | 0.2798 ms | 0.2617 ms |  7.49 |    0.34 |    22.84 KB |        2.96 |
| NpgSqlCommandPreparePooling   | 100000     | 100       | 10.672 ms | 0.1903 ms | 0.1780 ms |  7.79 |    0.32 |      7.6 KB |        0.99 |
| NpgSqlCommandPreparePoolingV2 | 100000     | 100       | 10.831 ms | 0.3358 ms | 0.2976 ms |  7.90 |    0.37 |     7.91 KB |        1.03 |
| NpgSqlCommandPreparePoolingV3 | 100000     | 100       | 12.035 ms | 0.6822 ms | 0.6382 ms |  8.78 |    0.56 |     7.73 KB |        1.00 |
| NpgSqlCommandPreparePoolingV4 | 100000     | 100       | 10.254 ms | 0.1444 ms | 0.1351 ms |  7.48 |    0.30 |     2.45 KB |        0.32 |
| NpgSqlCommandPreparePoolingV5 | 100000     | 100       | 10.259 ms | 0.5638 ms | 0.5274 ms |  7.49 |    0.47 |     2.42 KB |        0.31 |
| NpgSqlCommandPreparePoolingV6 | 100000     | 100       | 10.077 ms | 0.2134 ms | 0.1782 ms |  7.35 |    0.31 |     2.12 KB |        0.27 |
|                               |            |           |           |           |           |       |         |             |             |
| EfCoreRawSqlAsyncEnumerable   | 100000     | 50000     | 53.701 ms | 0.8332 ms | 0.7794 ms |  1.09 |    0.07 | 19595.21 KB |      114.47 |
| EfCoreLinqAsyncEnumerable     | 100000     | 50000     | 52.723 ms | 0.6678 ms | 0.6247 ms |  1.07 |    0.07 | 19603.17 KB |      114.51 |
| CurrentStoreReadBatch         | 100000     | 50000     | 49.610 ms | 3.5425 ms | 2.9582 ms |  1.00 |    0.08 |   171.19 KB |        1.00 |
| NpgSqlCommand                 | 100000     | 50000     | 52.816 ms | 1.9648 ms | 1.8379 ms |  1.07 |    0.07 | 10206.04 KB |       59.62 |
| NpgSqlCommandPrepare          | 100000     | 50000     | 51.642 ms | 0.6741 ms | 0.5976 ms |  1.04 |    0.06 | 10213.82 KB |       59.66 |
| NpgSqlCommandPreparePooling   | 100000     | 50000     | 56.468 ms | 3.4000 ms | 3.1803 ms |  1.14 |    0.09 |  2743.07 KB |       16.02 |
| NpgSqlCommandPreparePoolingV2 | 100000     | 50000     | 54.050 ms | 1.0832 ms | 1.0132 ms |  1.09 |    0.07 |  2741.88 KB |       16.02 |
| NpgSqlCommandPreparePoolingV3 | 100000     | 50000     | 57.437 ms | 3.6590 ms | 3.4227 ms |  1.16 |    0.10 |  2743.05 KB |       16.02 |
| NpgSqlCommandPreparePoolingV4 | 100000     | 50000     | 57.686 ms | 3.2321 ms | 3.0233 ms |  1.17 |    0.09 |     4.81 KB |        0.03 |
| NpgSqlCommandPreparePoolingV5 | 100000     | 50000     | 56.018 ms | 4.3471 ms | 4.0663 ms |  1.13 |    0.11 |     1.91 KB |        0.01 |
| NpgSqlCommandPreparePoolingV6 | 100000     | 50000     | 52.241 ms | 0.8625 ms | 0.7646 ms |  1.06 |    0.07 |     1.79 KB |        0.01 |

## Previous run (initial commit)

| Method                      | TotalItems | BatchSize | Mean     | Error    | StdDev   | Median   | Gen0      | Allocated |
|---------------------------- |----------- |---------- |---------:|---------:|---------:|---------:|----------:|----------:|
| EfCoreRawSqlAsyncEnumerable | 100000     | 50000     | 52.17 ms | 5.773 ms | 16.75 ms | 47.43 ms | 1000.0000 |  34.36 MB |
| EfCoreLinqAsyncEnumerable   | 100000     | 50000     | 58.52 ms | 7.133 ms | 21.03 ms | 56.99 ms | 1000.0000 |  34.37 MB |
| NpgSqlCommand               | 100000     | 50000     | 41.15 ms | 5.972 ms | 17.33 ms | 33.39 ms |         - |   25.2 MB |
| NpgSqlCommandPrepare        | 100000     | 50000     | 40.47 ms | 5.465 ms | 15.32 ms | 34.19 ms |         - |   25.2 MB |
| NpgSqlCommandPreparePooling | 100000     | 50000     | 56.03 ms | 7.290 ms | 21.50 ms | 48.72 ms |         - |  17.93 MB |