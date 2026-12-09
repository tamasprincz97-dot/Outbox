```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method        | InFlight | Source      | Round | Mean      | Error     | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|-------------- |--------- |------------ |------ |----------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **Control**       | **1**        | **Inline**      | **1**     |  **53.54 ns** |  **0.207 ns** |  **0.183 ns** |  **1.00** |    **0.00** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | Inline      | 1     |  65.48 ns |  0.137 ns |  0.128 ns |  1.22 |    0.00 |      - |         - |          NA |
| SourceOnly    | 1        | Inline      | 1     |  19.18 ns |  0.031 ns |  0.028 ns |  0.36 |    0.00 |      - |         - |          NA |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **1**        | **AsyncSource** | **1**     | **598.37 ns** |  **6.632 ns** |  **6.203 ns** |  **1.00** |    **0.01** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | AsyncSource | 1     | 557.95 ns |  6.982 ns |  6.189 ns |  0.93 |    0.01 | 0.0019 |      32 B |          NA |
| SourceOnly    | 1        | AsyncSource | 1     |  19.21 ns |  0.026 ns |  0.024 ns |  0.03 |    0.00 |      - |         - |          NA |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **1**        | **AsyncTask**   | **1**     | **619.96 ns** | **10.897 ns** | **12.112 ns** |  **1.00** |    **0.03** | **0.0067** |     **120 B** |        **1.00** |
| SharedPoolBox | 1        | AsyncTask   | 1     | 560.94 ns | 10.789 ns | 10.596 ns |  0.91 |    0.02 | 0.0095 |     160 B |        1.33 |
| SourceOnly    | 1        | AsyncTask   | 1     |  29.89 ns |  0.160 ns |  0.150 ns |  0.05 |    0.00 | 0.0072 |     120 B |        1.00 |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **16**       | **Inline**      | **1**     |  **64.12 ns** |  **0.357 ns** |  **0.334 ns** |  **1.00** |    **0.01** | **0.0104** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | Inline      | 1     |  63.86 ns |  0.145 ns |  0.135 ns |  1.00 |    0.01 |      - |         - |        0.00 |
| SourceOnly    | 16       | Inline      | 1     |  14.91 ns |  0.016 ns |  0.014 ns |  0.23 |    0.00 |      - |         - |        0.00 |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **16**       | **AsyncSource** | **1**     | **435.96 ns** |  **5.391 ns** |  **4.779 ns** |  **1.00** |    **0.01** | **0.0105** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncSource | 1     | 481.44 ns |  3.837 ns |  3.402 ns |  1.10 |    0.01 | 0.0019 |      32 B |        0.18 |
| SourceOnly    | 16       | AsyncSource | 1     |  14.80 ns |  0.017 ns |  0.015 ns |  0.03 |    0.00 |      - |         - |        0.00 |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **16**       | **AsyncTask**   | **1**     | **586.86 ns** |  **6.162 ns** |  **5.463 ns** |  **1.00** |    **0.01** | **0.0172** |     **295 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncTask   | 1     | 604.99 ns |  2.829 ns |  2.362 ns |  1.03 |    0.01 | 0.0095 |     160 B |        0.54 |
| SourceOnly    | 16       | AsyncTask   | 1     |  33.69 ns |  0.067 ns |  0.056 ns |  0.06 |    0.00 | 0.0072 |     120 B |        0.41 |
