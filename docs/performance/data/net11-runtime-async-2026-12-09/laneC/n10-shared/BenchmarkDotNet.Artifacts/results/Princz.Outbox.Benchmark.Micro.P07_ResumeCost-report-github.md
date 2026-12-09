```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method        | InFlight | Source      | Round | Mean      | Error     | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|-------------- |--------- |------------ |------ |----------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **Control**       | **1**        | **Inline**      | **1**     |  **53.23 ns** |  **0.107 ns** |  **0.100 ns** |  **1.00** |    **0.00** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | Inline      | 1     |  67.55 ns |  0.239 ns |  0.224 ns |  1.27 |    0.00 |      - |         - |          NA |
| SourceOnly    | 1        | Inline      | 1     |  18.71 ns |  0.030 ns |  0.028 ns |  0.35 |    0.00 |      - |         - |          NA |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **1**        | **AsyncSource** | **1**     | **614.67 ns** |  **4.025 ns** |  **3.568 ns** |  **1.00** |    **0.01** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | AsyncSource | 1     | 574.75 ns |  7.205 ns |  6.387 ns |  0.94 |    0.01 | 0.0019 |      32 B |          NA |
| SourceOnly    | 1        | AsyncSource | 1     |  20.52 ns |  0.023 ns |  0.019 ns |  0.03 |    0.00 |      - |         - |          NA |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **1**        | **AsyncTask**   | **1**     | **586.29 ns** |  **8.177 ns** |  **7.248 ns** |  **1.00** |    **0.02** | **0.0067** |     **120 B** |        **1.00** |
| SharedPoolBox | 1        | AsyncTask   | 1     | 553.11 ns | 10.438 ns | 11.602 ns |  0.94 |    0.02 | 0.0095 |     160 B |        1.33 |
| SourceOnly    | 1        | AsyncTask   | 1     |  29.72 ns |  0.090 ns |  0.080 ns |  0.05 |    0.00 | 0.0072 |     120 B |        1.00 |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **16**       | **Inline**      | **1**     |  **64.34 ns** |  **0.355 ns** |  **0.332 ns** |  **1.00** |    **0.01** | **0.0104** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | Inline      | 1     |  63.79 ns |  0.132 ns |  0.123 ns |  0.99 |    0.01 |      - |         - |        0.00 |
| SourceOnly    | 16       | Inline      | 1     |  15.60 ns |  0.083 ns |  0.077 ns |  0.24 |    0.00 |      - |         - |        0.00 |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **16**       | **AsyncSource** | **1**     | **438.57 ns** |  **3.110 ns** |  **2.757 ns** |  **1.00** |    **0.01** | **0.0105** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncSource | 1     | 479.47 ns |  4.821 ns |  4.274 ns |  1.09 |    0.01 | 0.0019 |      32 B |        0.18 |
| SourceOnly    | 16       | AsyncSource | 1     |  15.71 ns |  0.136 ns |  0.127 ns |  0.04 |    0.00 |      - |         - |        0.00 |
|               |          |             |       |           |           |           |       |         |        |           |             |
| **Control**       | **16**       | **AsyncTask**   | **1**     | **588.53 ns** |  **8.177 ns** |  **7.248 ns** |  **1.00** |    **0.02** | **0.0172** |     **295 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncTask   | 1     | 609.57 ns |  5.024 ns |  4.699 ns |  1.04 |    0.01 | 0.0095 |     160 B |        0.54 |
| SourceOnly    | 16       | AsyncTask   | 1     |  34.43 ns |  0.229 ns |  0.203 ns |  0.06 |    0.00 | 0.0072 |     120 B |        0.41 |
