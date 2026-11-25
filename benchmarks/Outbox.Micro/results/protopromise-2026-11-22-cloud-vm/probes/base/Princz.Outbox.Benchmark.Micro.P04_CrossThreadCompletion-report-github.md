```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method  | InFlight | Round | Mean       | Error    | StdDev   | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------- |--------- |------ |-----------:|---------:|---------:|------:|--------:|----------:|------------:|
| **Control** | **1**        | **1**     | **1,454.4 ns** | **72.77 ns** | **52.62 ns** |  **1.00** |    **0.05** |         **-** |          **NA** |
|         |          |       |            |          |          |       |         |           |             |
| **Control** | **16**       | **1**     |   **441.0 ns** | **48.81 ns** | **38.11 ns** |  **1.01** |    **0.12** |     **133 B** |        **1.00** |
