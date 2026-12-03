```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method        | LockPending | Round | Mean     | Error     | StdDev  | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|-------------- |------------ |------ |---------:|----------:|--------:|------:|--------:|-------:|----------:|------------:|
| **Control**       | **False**       | **1**     | **274.4 ns** | **146.94 ns** | **8.05 ns** |  **1.00** |    **0.04** | **0.0019** |     **280 B** |        **1.00** |
| PromiseLayers | False       | 1     | 209.9 ns |  48.15 ns | 2.64 ns |  0.77 |    0.02 |      - |         - |        0.00 |
|               |             |       |          |           |         |       |         |        |           |             |
| **Control**       | **True**        | **1**     | **290.4 ns** |  **58.65 ns** | **3.21 ns** |  **1.00** |    **0.01** | **0.0019** |     **280 B** |        **1.00** |
| PromiseLayers | True        | 1     | 279.3 ns | 160.81 ns | 8.81 ns |  0.96 |    0.03 |      - |         - |        0.00 |
