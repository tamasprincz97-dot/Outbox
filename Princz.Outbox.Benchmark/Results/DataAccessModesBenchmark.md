| Method                      | TotalItems | BatchSize | Mean     | Error    | StdDev   | Median   | Gen0      | Allocated |
|---------------------------- |----------- |---------- |---------:|---------:|---------:|---------:|----------:|----------:|
| EfCoreRawSqlAsyncEnumerable | 100000     | 50000     | 52.17 ms | 5.773 ms | 16.75 ms | 47.43 ms | 1000.0000 |  34.36 MB |
| EfCoreLinqAsyncEnumerable   | 100000     | 50000     | 58.52 ms | 7.133 ms | 21.03 ms | 56.99 ms | 1000.0000 |  34.37 MB |
| NpgSqlCommand               | 100000     | 50000     | 41.15 ms | 5.972 ms | 17.33 ms | 33.39 ms |         - |   25.2 MB |
| NpgSqlCommandPrepare        | 100000     | 50000     | 40.47 ms | 5.465 ms | 15.32 ms | 34.19 ms |         - |   25.2 MB |
| NpgSqlCommandPreparePooling | 100000     | 50000     | 56.03 ms | 7.290 ms | 21.50 ms | 48.72 ms |         - |  17.93 MB |