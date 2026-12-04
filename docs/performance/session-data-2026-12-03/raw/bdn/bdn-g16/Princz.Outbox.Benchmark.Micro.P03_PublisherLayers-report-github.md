```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method        | LockPending | Round | Mean     | Error     | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|-------------- |------------ |------ |---------:|----------:|---------:|------:|--------:|-------:|----------:|------------:|
| **Control**       | **False**       | **1**     | **269.5 ns** |  **51.68 ns** |  **2.83 ns** |  **1.00** |    **0.01** | **0.0167** |     **280 B** |        **1.00** |
| PromiseLayers | False       | 1     | 238.7 ns | 261.01 ns | 14.31 ns |  0.89 |    0.05 |      - |         - |        0.00 |
|               |             |       |          |           |          |       |         |        |           |             |
| **Control**       | **True**        | **1**     | **318.1 ns** | **131.09 ns** |  **7.19 ns** |  **1.00** |    **0.03** | **0.0167** |     **280 B** |        **1.00** |
| PromiseLayers | True        | 1     | 277.9 ns | 115.07 ns |  6.31 ns |  0.87 |    0.02 |      - |         - |        0.00 |
