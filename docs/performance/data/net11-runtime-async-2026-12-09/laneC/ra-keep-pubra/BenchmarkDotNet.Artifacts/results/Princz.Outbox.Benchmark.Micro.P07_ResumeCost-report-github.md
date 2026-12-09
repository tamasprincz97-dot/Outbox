```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method        | InFlight | Source      | Round | Mean      | Error    | StdDev   | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|-------------- |--------- |------------ |------ |----------:|---------:|---------:|------:|--------:|-------:|-------:|----------:|------------:|
| **Control**       | **1**        | **Inline**      | **1**     |  **54.70 ns** | **0.408 ns** | **0.381 ns** |  **1.00** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | Inline      | 1     |  66.76 ns | 0.123 ns | 0.109 ns |  1.22 |    0.01 |      - |      - |         - |          NA |
| SourceOnly    | 1        | Inline      | 1     |  16.23 ns | 0.019 ns | 0.018 ns |  0.30 |    0.00 |      - |      - |         - |          NA |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **1**        | **AsyncSource** | **1**     | **395.76 ns** | **5.540 ns** | **4.911 ns** |  **1.00** |    **0.02** |      **-** |      **-** |       **1 B** |        **1.00** |
| SharedPoolBox | 1        | AsyncSource | 1     | 450.49 ns | 6.598 ns | 5.510 ns |  1.14 |    0.02 | 0.0019 |      - |      32 B |       32.00 |
| SourceOnly    | 1        | AsyncSource | 1     |  16.26 ns | 0.026 ns | 0.023 ns |  0.04 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **1**        | **AsyncTask**   | **1**     | **459.42 ns** | **7.756 ns** | **8.298 ns** |  **1.00** |    **0.02** | **0.0072** |      **-** |     **121 B** |        **1.00** |
| SharedPoolBox | 1        | AsyncTask   | 1     | 483.09 ns | 8.196 ns | 6.844 ns |  1.05 |    0.02 | 0.0095 |      - |     160 B |        1.32 |
| SourceOnly    | 1        | AsyncTask   | 1     |  26.43 ns | 0.088 ns | 0.078 ns |  0.06 |    0.00 | 0.0072 |      - |     120 B |        0.99 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **16**       | **Inline**      | **1**     |  **62.61 ns** | **0.342 ns** | **0.320 ns** |  **1.00** |    **0.01** | **0.0104** |      **-** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | Inline      | 1     |  67.99 ns | 0.134 ns | 0.125 ns |  1.09 |    0.01 |      - |      - |         - |        0.00 |
| SourceOnly    | 16       | Inline      | 1     |  17.04 ns | 0.023 ns | 0.020 ns |  0.27 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **16**       | **AsyncSource** | **1**     | **360.17 ns** | **4.041 ns** | **3.375 ns** |  **1.00** |    **0.01** | **0.0105** |      **-** |     **176 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncSource | 1     | 377.69 ns | 4.590 ns | 4.069 ns |  1.05 |    0.01 | 0.0019 |      - |      32 B |        0.18 |
| SourceOnly    | 16       | AsyncSource | 1     |  17.41 ns | 0.025 ns | 0.022 ns |  0.05 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **16**       | **AsyncTask**   | **1**     | **431.12 ns** | **2.532 ns** | **1.977 ns** |  **1.00** |    **0.01** | **0.0176** | **0.0005** |     **296 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncTask   | 1     | 455.61 ns | 4.805 ns | 4.260 ns |  1.06 |    0.01 | 0.0095 |      - |     160 B |        0.54 |
| SourceOnly    | 16       | AsyncTask   | 1     |  27.78 ns | 0.172 ns | 0.144 ns |  0.06 |    0.00 | 0.0072 | 0.0000 |     120 B |        0.41 |
