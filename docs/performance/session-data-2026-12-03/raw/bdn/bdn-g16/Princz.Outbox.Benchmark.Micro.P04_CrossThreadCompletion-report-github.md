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
| **Control**      | **1**        | **1**     | **1,094.5 ns** |   **640.2 ns** |  **35.09 ns** |  **1.00** |    **0.04** |      **-** |         **-** |          **NA** |
| AsyncPromise | 1        | 1     |   776.6 ns | 4,628.1 ns | 253.68 ns |  0.71 |    0.20 |      - |         - |          NA |
|              |          |       |            |            |           |       |         |        |           |             |
| **Control**      | **16**       | **1**     |   **291.1 ns** |   **172.6 ns** |   **9.46 ns** |  **1.00** |    **0.04** | **0.0076** |     **133 B** |        **1.00** |
| AsyncPromise | 16       | 1     |   235.3 ns |   139.9 ns |   7.67 ns |  0.81 |    0.03 |      - |         - |        0.00 |
