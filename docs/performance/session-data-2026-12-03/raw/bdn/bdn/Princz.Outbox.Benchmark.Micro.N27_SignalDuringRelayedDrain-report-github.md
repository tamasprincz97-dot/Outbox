```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Dry    : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=Dry  IterationCount=1  LaunchCount=1  
RunStrategy=ColdStart  UnrollFactor=1  WarmupCount=1  

```
| Method       | Threads | Round | Mean       | Error | Ratio | Allocated | Alloc Ratio |
|------------- |-------- |------ |-----------:|------:|------:|----------:|------------:|
| **Control**      | **1**       | **1**     |   **359.1 μs** |    **NA** |  **1.00** |         **-** |          **NA** |
| Relayed      | 1       | 1     | 1,056.9 μs |    NA |  2.94 |         - |          NA |
| ControlAgain | 1       | 1     |   394.6 μs |    NA |  1.10 |         - |          NA |
|              |         |       |            |       |       |           |             |
| **Control**      | **4**       | **1**     |   **945.3 μs** |    **NA** |  **1.00** |         **-** |          **NA** |
| Relayed      | 4       | 1     | 2,428.3 μs |    NA |  2.57 |         - |          NA |
| ControlAgain | 4       | 1     | 1,141.2 μs |    NA |  1.21 |         - |          NA |
|              |         |       |            |       |       |           |             |
| **Control**      | **16**      | **1**     | **1,648.3 μs** |    **NA** |  **1.00** |         **-** |          **NA** |
| Relayed      | 16      | 1     | 3,139.7 μs |    NA |  1.90 |      64 B |          NA |
| ControlAgain | 16      | 1     | 2,112.0 μs |    NA |  1.28 |         - |          NA |
