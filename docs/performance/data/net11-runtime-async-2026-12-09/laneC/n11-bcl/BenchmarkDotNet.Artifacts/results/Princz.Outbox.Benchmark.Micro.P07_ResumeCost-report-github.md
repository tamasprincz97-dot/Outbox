```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method        | InFlight | Source      | Round | Mean      | Error    | StdDev    | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|-------------- |--------- |------------ |------ |----------:|---------:|----------:|------:|--------:|-------:|-------:|----------:|------------:|
| **Control**       | **1**        | **Inline**      | **1**     |  **55.39 ns** | **0.397 ns** |  **0.372 ns** |  **1.00** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | Inline      | 1     |  66.34 ns | 0.095 ns |  0.089 ns |  1.20 |    0.01 |      - |      - |         - |          NA |
| SourceOnly    | 1        | Inline      | 1     |  18.58 ns | 0.025 ns |  0.022 ns |  0.34 |    0.00 |      - |      - |         - |          NA |
|               |          |             |       |           |          |           |       |         |        |        |           |             |
| **Control**       | **1**        | **AsyncSource** | **1**     | **509.29 ns** | **9.851 ns** | **12.809 ns** |  **1.00** |    **0.03** |      **-** |      **-** |         **-** |          **NA** |
| SharedPoolBox | 1        | AsyncSource | 1     | 584.06 ns | 3.154 ns |  2.634 ns |  1.15 |    0.03 | 0.0019 |      - |      32 B |          NA |
| SourceOnly    | 1        | AsyncSource | 1     |  18.10 ns | 0.011 ns |  0.010 ns |  0.04 |    0.00 |      - |      - |         - |          NA |
|               |          |             |       |           |          |           |       |         |        |        |           |             |
| **Control**       | **1**        | **AsyncTask**   | **1**     | **583.13 ns** | **5.057 ns** |  **4.223 ns** |  **1.00** |    **0.01** | **0.0067** |      **-** |     **120 B** |        **1.00** |
| SharedPoolBox | 1        | AsyncTask   | 1     | 658.14 ns | 6.317 ns |  5.275 ns |  1.13 |    0.01 | 0.0095 |      - |     160 B |        1.33 |
| SourceOnly    | 1        | AsyncTask   | 1     |  31.48 ns | 0.051 ns |  0.045 ns |  0.05 |    0.00 | 0.0072 |      - |     120 B |        1.00 |
|               |          |             |       |           |          |           |       |         |        |        |           |             |
| **Control**       | **16**       | **Inline**      | **1**     |  **66.19 ns** | **0.344 ns** |  **0.322 ns** |  **1.00** |    **0.01** | **0.0104** |      **-** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | Inline      | 1     |  66.84 ns | 0.131 ns |  0.122 ns |  1.01 |    0.01 |      - |      - |         - |        0.00 |
| SourceOnly    | 16       | Inline      | 1     |  15.85 ns | 0.032 ns |  0.030 ns |  0.24 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |           |       |         |        |        |           |             |
| **Control**       | **16**       | **AsyncSource** | **1**     | **373.18 ns** | **6.156 ns** |  **5.759 ns** |  **1.00** |    **0.02** | **0.0105** |      **-** |     **175 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncSource | 1     | 407.57 ns | 2.799 ns |  2.185 ns |  1.09 |    0.02 | 0.0019 |      - |      32 B |        0.18 |
| SourceOnly    | 16       | AsyncSource | 1     |  15.97 ns | 0.021 ns |  0.018 ns |  0.04 |    0.00 |      - |      - |         - |        0.00 |
|               |          |             |       |           |          |           |       |         |        |        |           |             |
| **Control**       | **16**       | **AsyncTask**   | **1**     | **475.42 ns** | **8.502 ns** |  **7.953 ns** |  **1.00** |    **0.02** | **0.0176** | **0.0005** |     **296 B** |        **1.00** |
| SharedPoolBox | 16       | AsyncTask   | 1     | 486.54 ns | 6.543 ns |  5.801 ns |  1.02 |    0.02 | 0.0095 |      - |     160 B |        0.54 |
| SourceOnly    | 16       | AsyncTask   | 1     |  32.75 ns | 0.113 ns |  0.100 ns |  0.07 |    0.00 | 0.0072 |      - |     120 B |        0.41 |
