```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method                 | Round | Mean      | Error      | StdDev     | Ratio | RatioSD | Allocated | Alloc Ratio |
|----------------------- |------ |----------:|-----------:|-----------:|------:|--------:|----------:|------------:|
| **Control**                | **1**     |  **77.75 ns** |   **4.112 ns** |   **2.720 ns** |  **1.00** |    **0.05** |         **-** |          **NA** |
| CancelationSourceToBcl | 1     | 602.96 ns | 102.299 ns |  79.868 ns |  7.76 |    1.02 |      86 B |          NA |
| ProtoTokenOnly         | 1     | 308.90 ns |  52.971 ns |  35.037 ns |  3.98 |    0.45 |         - |          NA |
|                        |       |           |            |            |       |         |           |             |
| **ProtoTokenOnly**         | **2**     | **307.68 ns** |  **12.713 ns** |   **9.925 ns** |  **3.46** |    **0.44** |         **-** |          **NA** |
| CancelationSourceToBcl | 2     | 600.94 ns | 130.927 ns | 102.219 ns |  6.76 |    1.39 |      86 B |          NA |
| Control                | 2     |  90.15 ns |  14.080 ns |  10.993 ns |  1.01 |    0.17 |         - |          NA |
|                        |       |           |            |            |       |         |           |             |
| **Control**                | **3**     |  **90.81 ns** |  **10.798 ns** |   **8.430 ns** |  **1.01** |    **0.13** |         **-** |          **NA** |
| CancelationSourceToBcl | 3     | 588.67 ns | 118.843 ns |  92.785 ns |  6.54 |    1.16 |      86 B |          NA |
| ProtoTokenOnly         | 3     | 303.16 ns |  51.161 ns |  36.993 ns |  3.37 |    0.50 |         - |          NA |
