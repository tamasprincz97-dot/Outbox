```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method        | InFlight | Source      | Round | Mean      | Error    | StdDev   | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|-------------- |--------- |------------ |------ |----------:|---------:|---------:|------:|--------:|-------:|-------:|----------:|------------:|
| **Control**       | **1**        | **Inline**      | **1**     |  **54.43 ns** | **0.245 ns** | **0.229 ns** |  **1.00** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | Inline      | 1     |  64.83 ns | 0.676 ns | 0.632 ns |  1.19 |    0.01 |      - |      - |         - |          NA |
| SourceOnly    | 1        | Inline      | 1     |  18.01 ns | 0.038 ns | 0.033 ns |  0.33 |    0.00 |      - |      - |         - |          NA |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **1**        | **AsyncSource** | **1**     | **490.86 ns** | **5.090 ns** | **4.250 ns** |  **1.00** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | AsyncSource | 1     | 578.80 ns | 6.874 ns | 6.093 ns |  1.18 |    0.02 | 0.0019 |      - |      32 B |          NA |
| SourceOnly    | 1        | AsyncSource | 1     |  18.19 ns | 0.031 ns | 0.029 ns |  0.04 |    0.00 |      - |      - |         - |          NA |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **1**        | **AsyncTask**   | **1**     | **569.71 ns** | **6.801 ns** | **6.029 ns** |  **1.00** |    **0.01** | **0.0067** |      **-** |     **120 B** |        **1.00** |
| SharedPoolBox | 1        | AsyncTask   | 1     | 659.73 ns | 6.265 ns | 5.554 ns |  1.16 |    0.02 | 0.0095 |      - |     160 B |        1.33 |
| SourceOnly    | 1        | AsyncTask   | 1     |  27.59 ns | 0.190 ns | 0.168 ns |  0.05 |    0.00 | 0.0072 |      - |     120 B |        1.00 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **16**       | **Inline**      | **1**     |  **65.10 ns** | **0.264 ns** | **0.234 ns** |  **1.00** |    **0.00** | **0.0104** |      **-** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | Inline      | 1     |  66.23 ns | 0.200 ns | 0.187 ns |  1.02 |    0.00 |      - |      - |         - |        0.00 |
| SourceOnly    | 16       | Inline      | 1     |  15.81 ns | 0.026 ns | 0.023 ns |  0.24 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **16**       | **AsyncSource** | **1**     | **354.21 ns** | **4.714 ns** | **3.937 ns** |  **1.00** |    **0.02** | **0.0105** |      **-** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncSource | 1     | 393.07 ns | 7.438 ns | 7.305 ns |  1.11 |    0.02 | 0.0019 |      - |      32 B |        0.18 |
| SourceOnly    | 16       | AsyncSource | 1     |  15.70 ns | 0.031 ns | 0.027 ns |  0.04 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |          |       |         |        |        |           |             |
| **Control**       | **16**       | **AsyncTask**   | **1**     | **457.13 ns** | **4.652 ns** | **4.124 ns** |  **1.00** |    **0.01** | **0.0176** | **0.0005** |     **296 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncTask   | 1     | 476.63 ns | 9.027 ns | 9.270 ns |  1.04 |    0.02 | 0.0095 |      - |     160 B |        0.54 |
| SourceOnly    | 16       | AsyncTask   | 1     |  30.33 ns | 0.228 ns | 0.213 ns |  0.07 |    0.00 | 0.0072 |      - |     120 B |        0.41 |
