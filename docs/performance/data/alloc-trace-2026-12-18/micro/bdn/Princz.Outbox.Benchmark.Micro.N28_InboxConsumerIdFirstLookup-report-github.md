```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method       | Case | Round | Mean      | Error      | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------- |----- |------ |----------:|-----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **Control**      | **0**    | **1**     |  **13.70 ns** |   **1.806 ns** |  **0.099 ns** |  **1.00** |    **0.01** |      **-** |         **-** |          **NA** |
| ControlAgain | 0    | 1     |  13.78 ns |   2.589 ns |  0.142 ns |  1.01 |    0.01 |      - |         - |          NA |
| Direct       | 0    | 1     |  13.89 ns |   8.410 ns |  0.461 ns |  1.01 |    0.03 |      - |         - |          NA |
|              |      |       |           |            |           |       |         |        |           |             |
| **Control**      | **1**    | **1**     | **146.59 ns** |  **16.290 ns** |  **0.893 ns** |  **1.00** |    **0.01** | **0.0119** |     **200 B** |        **1.00** |
| ControlAgain | 1    | 1     | 145.49 ns |  19.352 ns |  1.061 ns |  0.99 |    0.01 | 0.0119 |     200 B |        1.00 |
| Direct       | 1    | 1     | 105.40 ns |   5.615 ns |  0.308 ns |  0.72 |    0.00 | 0.0019 |      32 B |        0.16 |
|              |      |       |           |            |           |       |         |        |           |             |
| **Control**      | **2**    | **1**     | **626.89 ns** |  **56.088 ns** |  **3.074 ns** |  **1.00** |    **0.01** | **0.0830** |    **1392 B** |        **1.00** |
| ControlAgain | 2    | 1     | 619.87 ns | 194.616 ns | 10.668 ns |  0.99 |    0.02 | 0.0830 |    1392 B |        1.00 |
| Direct       | 2    | 1     | 395.85 ns | 156.529 ns |  8.580 ns |  0.63 |    0.01 | 0.0067 |     112 B |        0.08 |
