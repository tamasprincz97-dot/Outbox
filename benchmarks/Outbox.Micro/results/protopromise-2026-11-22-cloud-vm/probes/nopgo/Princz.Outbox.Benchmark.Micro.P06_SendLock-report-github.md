```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-IGYXJZ : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  EnvironmentVariables=DOTNET_TieredPGO=0  IterationCount=12  
IterationTime=250ms  LaunchCount=3  WarmupCount=6  

```
| Method  | Waiters | Round | Mean        | Error      | StdDev     | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------- |-------- |------ |------------:|-----------:|-----------:|------:|--------:|----------:|------------:|
| **Control** | **0**       | **1**     |    **58.69 ns** |   **3.221 ns** |   **5.382 ns** |  **1.01** |    **0.13** |       **1 B** |        **1.00** |
|         |         |       |             |            |            |       |         |           |             |
| **Control** | **15**      | **1**     | **2,398.52 ns** | **172.444 ns** | **273.515 ns** |  **1.01** |    **0.17** |       **1 B** |        **1.00** |
