```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method        | InFlight | Source      | Round | Mean      | Error    | StdDev   | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|-------------- |--------- |------------ |------ |----------:|---------:|---------:|------:|--------:|-------:|-------:|----------:|------------:|
| **Control**       | **1**        | **Inline**      | **1**     |  **54.49 ns** | **0.098 ns** | **0.087 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | Inline      | 1     |  68.11 ns | 0.115 ns | 0.107 ns |  1.25 |    0.00 |      - |      - |         - |          NA |
| SourceOnly    | 1        | Inline      | 1     |  16.34 ns | 0.029 ns | 0.026 ns |  0.30 |    0.00 |      - |      - |         - |          NA |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **1**        | **AsyncSource** | **1**     | **382.98 ns** | **4.662 ns** | **4.133 ns** |  **1.00** |    **0.01** |      **-** |      **-** |       **1 B** |        **1.00** |
| SharedPoolBox | 1        | AsyncSource | 1     | 420.42 ns | 4.747 ns | 3.964 ns |  1.10 |    0.02 | 0.0019 |      - |      32 B |       32.00 |
| SourceOnly    | 1        | AsyncSource | 1     |  16.41 ns | 0.032 ns | 0.030 ns |  0.04 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **1**        | **AsyncTask**   | **1**     | **434.88 ns** | **6.959 ns** | **6.169 ns** |  **1.00** |    **0.02** | **0.0072** |      **-** |     **121 B** |        **1.00** |
| SharedPoolBox | 1        | AsyncTask   | 1     | 462.29 ns | 8.484 ns | 7.936 ns |  1.06 |    0.02 | 0.0095 |      - |     160 B |        1.32 |
| SourceOnly    | 1        | AsyncTask   | 1     |  26.83 ns | 0.268 ns | 0.251 ns |  0.06 |    0.00 | 0.0072 |      - |     120 B |        0.99 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **16**       | **Inline**      | **1**     |  **63.68 ns** | **0.358 ns** | **0.299 ns** |  **1.00** |    **0.01** | **0.0104** |      **-** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | Inline      | 1     |  66.86 ns | 0.196 ns | 0.174 ns |  1.05 |    0.01 |      - |      - |         - |        0.00 |
| SourceOnly    | 16       | Inline      | 1     |  17.14 ns | 0.048 ns | 0.045 ns |  0.27 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **16**       | **AsyncSource** | **1**     | **368.55 ns** | **7.366 ns** | **7.564 ns** |  **1.00** |    **0.03** | **0.0105** |      **-** |     **176 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncSource | 1     | 426.27 ns | 3.889 ns | 3.248 ns |  1.16 |    0.02 | 0.0019 |      - |      32 B |        0.18 |
| SourceOnly    | 16       | AsyncSource | 1     |  17.09 ns | 0.048 ns | 0.042 ns |  0.05 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **16**       | **AsyncTask**   | **1**     | **458.07 ns** | **6.590 ns** | **6.164 ns** |  **1.00** |    **0.02** | **0.0172** |      **-** |     **296 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncTask   | 1     | 488.53 ns | 8.668 ns | 8.108 ns |  1.07 |    0.02 | 0.0095 |      - |     160 B |        0.54 |
| SourceOnly    | 16       | AsyncTask   | 1     |  28.01 ns | 0.249 ns | 0.233 ns |  0.06 |    0.00 | 0.0072 | 0.0000 |     120 B |        0.41 |
