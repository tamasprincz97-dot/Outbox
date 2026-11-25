```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-KGUSQP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=3  WarmupCount=6  

```
| Method  | Waiters | Round | Mean        | Error      | StdDev     | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------- |-------- |------ |------------:|-----------:|-----------:|------:|--------:|----------:|------------:|
| **Control** | **0**       | **1**     |    **56.73 ns** |   **2.868 ns** |   **4.712 ns** |  **1.01** |    **0.12** |       **1 B** |        **1.00** |
|         |         |       |             |            |            |       |         |           |             |
| **Control** | **15**      | **1**     | **2,301.08 ns** | **201.243 ns** | **324.969 ns** |  **1.02** |    **0.21** |       **1 B** |        **1.00** |
