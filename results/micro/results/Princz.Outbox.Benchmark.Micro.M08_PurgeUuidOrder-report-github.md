```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method    | Round | Mean       | Error    | StdDev   | Ratio | Allocated | Alloc Ratio |
|---------- |------ |-----------:|---------:|---------:|------:|----------:|------------:|
| **Control**   | **1**     | **7,068.4 ns** |  **9.78 ns** |  **7.07 ns** |  **1.00** |         **-** |          **NA** |
| CompareTo | 1     |   765.6 ns |  2.05 ns |  1.60 ns |  0.11 |         - |          NA |
|           |       |            |          |          |       |           |             |
| **CompareTo** | **2**     |   **756.6 ns** | **16.46 ns** | **10.89 ns** |  **0.11** |         **-** |          **NA** |
| Control   | 2     | 7,065.1 ns | 16.14 ns | 12.60 ns |  1.00 |         - |          NA |
|           |       |            |          |          |       |           |             |
| **Control**   | **3**     | **7,063.6 ns** | **11.21 ns** |  **7.41 ns** |  **1.00** |         **-** |          **NA** |
| CompareTo | 3     |   700.9 ns |  2.54 ns |  1.98 ns |  0.10 |         - |          NA |
|           |       |            |          |          |       |           |             |
| **CompareTo** | **4**     |   **706.8 ns** |  **2.59 ns** |  **2.02 ns** |  **0.10** |         **-** |          **NA** |
| Control   | 4     | 7,073.6 ns | 26.35 ns | 20.57 ns |  1.00 |         - |          NA |
|           |       |            |          |          |       |           |             |
| **Control**   | **5**     | **7,092.2 ns** |  **9.40 ns** |  **7.34 ns** |  **1.00** |         **-** |          **NA** |
| CompareTo | 5     |   760.7 ns |  4.62 ns |  3.34 ns |  0.11 |         - |          NA |
|           |       |            |          |          |       |           |             |
| **CompareTo** | **6**     |   **758.2 ns** | **12.82 ns** | **10.01 ns** |  **0.11** |         **-** |          **NA** |
| Control   | 6     | 7,050.1 ns | 10.05 ns |  7.26 ns |  1.00 |         - |          NA |
|           |       |            |          |          |       |           |             |
| **Control**   | **7**     | **7,085.6 ns** | **10.55 ns** |  **7.63 ns** |  **1.00** |         **-** |          **NA** |
| CompareTo | 7     |   760.1 ns |  2.31 ns |  1.53 ns |  0.11 |         - |          NA |
|           |       |            |          |          |       |           |             |
| **CompareTo** | **8**     |   **759.6 ns** | **10.14 ns** |  **7.33 ns** |  **0.11** |         **-** |          **NA** |
| Control   | 8     | 7,086.0 ns | 21.50 ns | 16.78 ns |  1.00 |         - |          NA |
|           |       |            |          |          |       |           |             |
| **Control**   | **9**     | **7,050.7 ns** |  **6.65 ns** |  **4.40 ns** |  **1.00** |         **-** |          **NA** |
| CompareTo | 9     |   700.2 ns |  2.29 ns |  1.79 ns |  0.10 |         - |          NA |
|           |       |            |          |          |       |           |             |
| **CompareTo** | **10**    |   **693.3 ns** |  **1.96 ns** |  **1.42 ns** |  **0.10** |         **-** |          **NA** |
| Control   | 10    | 7,045.2 ns | 13.81 ns | 10.78 ns |  1.00 |         - |          NA |
