```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method       | InFlight | Round | Mean       | Error      | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------- |--------- |------ |-----------:|-----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **Control**      | **1**        | **1**     | **1,251.8 ns** | **4,152.1 ns** | **227.59 ns** |  **1.02** |    **0.22** |      **-** |         **-** |          **NA** |
| AsyncPromise | 1        | 1     | 1,187.0 ns | 2,784.3 ns | 152.62 ns |  0.97 |    0.18 |      - |         - |          NA |
|              |          |       |            |            |           |       |         |        |           |             |
| **Control**      | **16**       | **1**     |   **368.3 ns** |   **400.5 ns** |  **21.95 ns** |  **1.00** |    **0.07** | **0.0010** |     **133 B** |        **1.00** |
| AsyncPromise | 16       | 1     |   278.5 ns |   136.4 ns |   7.48 ns |  0.76 |    0.04 |      - |         - |        0.00 |
