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
| **Control**      | **1**       | **1**     |   **389.4 μs** |    **NA** |  **1.00** |         **-** |          **NA** |
| Relayed      | 1       | 1     | 1,840.8 μs |    NA |  4.73 |         - |          NA |
| ControlAgain | 1       | 1     |   358.6 μs |    NA |  0.92 |         - |          NA |
|              |         |       |            |       |       |           |             |
| **Control**      | **4**       | **1**     | **1,466.2 μs** |    **NA** |  **1.00** |         **-** |          **NA** |
| Relayed      | 4       | 1     | 4,056.7 μs |    NA |  2.77 |      96 B |          NA |
| ControlAgain | 4       | 1     | 1,257.4 μs |    NA |  0.86 |     336 B |          NA |
|              |         |       |            |       |       |           |             |
| **Control**      | **16**      | **1**     | **2,748.2 μs** |    **NA** |  **1.00** |         **-** |          **NA** |
| Relayed      | 16      | 1     | 2,402.4 μs |    NA |  0.87 |      32 B |          NA |
| ControlAgain | 16      | 1     | 2,521.4 μs |    NA |  0.92 |         - |          NA |
