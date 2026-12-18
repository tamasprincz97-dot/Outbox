```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method       | Threads | Round | Mean           | Error         | StdDev       | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------- |-------- |------ |---------------:|--------------:|-------------:|------:|--------:|-------:|----------:|------------:|
| **Control**      | **1**       | **1**     |       **202.9 ns** |      **61.35 ns** |      **3.36 ns** |  **1.00** |    **0.02** |      **-** |         **-** |          **NA** |
| Relayed      | 1       | 1     |     1,168.0 ns |     666.53 ns |     36.53 ns |  5.76 |    0.18 | 0.0038 |      93 B |          NA |
| ControlAgain | 1       | 1     |       203.0 ns |      59.96 ns |      3.29 ns |  1.00 |    0.02 |      - |         - |          NA |
|              |         |       |                |               |              |       |         |        |           |             |
| **Control**      | **4**       | **1**     |    **19,964.6 ns** |  **26,592.67 ns** |  **1,457.63 ns** |  **1.00** |    **0.09** |      **-** |         **-** |          **NA** |
| Relayed      | 4       | 1     |    76,242.5 ns | 482,971.52 ns | 26,473.30 ns |  3.83 |    1.18 |      - |     108 B |          NA |
| ControlAgain | 4       | 1     |    83,544.1 ns | 284,782.72 ns | 15,609.90 ns |  4.20 |    0.73 |      - |         - |          NA |
|              |         |       |                |               |              |       |         |        |           |             |
| **Control**      | **16**      | **1**     | **1,217,028.3 ns** |  **46,203.89 ns** |  **2,532.59 ns** |  **1.00** |    **0.00** |      **-** |         **-** |          **NA** |
| Relayed      | 16      | 1     | 1,231,791.8 ns | 151,895.56 ns |  8,325.91 ns |  1.01 |    0.01 |      - |    1456 B |          NA |
| ControlAgain | 16      | 1     | 1,223,451.2 ns |  74,517.26 ns |  4,084.54 ns |  1.01 |    0.00 |      - |         - |          NA |
