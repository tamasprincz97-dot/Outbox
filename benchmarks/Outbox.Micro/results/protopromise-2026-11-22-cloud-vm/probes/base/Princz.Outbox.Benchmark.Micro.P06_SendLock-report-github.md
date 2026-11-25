```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method  | Waiters | Round | Mean        | Error      | StdDev     | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------- |-------- |------ |------------:|-----------:|-----------:|------:|--------:|----------:|------------:|
| **Control** | **0**       | **1**     |    **75.83 ns** |   **6.974 ns** |   **5.445 ns** |  **1.00** |    **0.10** |       **1 B** |        **1.00** |
|         |         |       |             |            |            |       |         |           |             |
| **Control** | **15**      | **1**     | **2,610.50 ns** | **319.609 ns** | **249.530 ns** |  **1.01** |    **0.13** |       **1 B** |        **1.00** |
