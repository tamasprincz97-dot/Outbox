```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-WCXHSB : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  Affinity=1100  IterationCount=12  
IterationTime=250ms  LaunchCount=1  WarmupCount=6  

```
| Method  | InFlight | Round | Mean       | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------- |--------- |------ |-----------:|----------:|----------:|------:|--------:|----------:|------------:|
| **Control** | **1**        | **1**     | **1,416.9 ns** | **221.94 ns** | **173.28 ns** |  **1.01** |    **0.17** |         **-** |          **NA** |
|         |          |       |            |           |           |       |         |           |             |
| **Control** | **16**       | **1**     |   **430.3 ns** |  **50.04 ns** |  **39.07 ns** |  **1.01** |    **0.12** |     **133 B** |        **1.00** |
