```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method  | Round | Mean     | Error   | StdDev  | Ratio | Allocated | Alloc Ratio |
|-------- |------ |---------:|--------:|--------:|------:|----------:|------------:|
| **Control** | **1**     | **373.2 ns** | **1.74 ns** | **1.36 ns** |  **1.00** |         **-** |          **NA** |
| Hoisted | 1     | 207.7 ns | 1.82 ns | 1.42 ns |  0.56 |         - |          NA |
|         |       |          |         |         |       |           |             |
| **Hoisted** | **2**     | **207.2 ns** | **1.27 ns** | **0.92 ns** |  **0.56** |         **-** |          **NA** |
| Control | 2     | 372.6 ns | 1.10 ns | 0.80 ns |  1.00 |         - |          NA |
|         |       |          |         |         |       |           |             |
| **Control** | **3**     | **372.9 ns** | **1.68 ns** | **1.31 ns** |  **1.00** |         **-** |          **NA** |
| Hoisted | 3     | 207.5 ns | 1.50 ns | 1.17 ns |  0.56 |         - |          NA |
|         |       |          |         |         |       |           |             |
| **Hoisted** | **4**     | **207.7 ns** | **1.56 ns** | **1.22 ns** |  **0.56** |         **-** |          **NA** |
| Control | 4     | 372.9 ns | 1.76 ns | 1.27 ns |  1.00 |         - |          NA |
|         |       |          |         |         |       |           |             |
| **Control** | **5**     | **372.7 ns** | **1.04 ns** | **0.82 ns** |  **1.00** |         **-** |          **NA** |
| Hoisted | 5     | 207.8 ns | 1.64 ns | 1.28 ns |  0.56 |         - |          NA |
|         |       |          |         |         |       |           |             |
| **Hoisted** | **6**     | **207.5 ns** | **1.80 ns** | **1.40 ns** |  **0.56** |         **-** |          **NA** |
| Control | 6     | 372.4 ns | 0.64 ns | 0.42 ns |  1.00 |         - |          NA |
|         |       |          |         |         |       |           |             |
| **Control** | **7**     | **372.4 ns** | **0.47 ns** | **0.31 ns** |  **1.00** |         **-** |          **NA** |
| Hoisted | 7     | 208.0 ns | 1.98 ns | 1.54 ns |  0.56 |         - |          NA |
|         |       |          |         |         |       |           |             |
| **Hoisted** | **8**     | **207.9 ns** | **1.98 ns** | **1.55 ns** |  **0.56** |         **-** |          **NA** |
| Control | 8     | 372.7 ns | 0.61 ns | 0.41 ns |  1.00 |         - |          NA |
|         |       |          |         |         |       |           |             |
| **Control** | **9**     | **373.3 ns** | **1.19 ns** | **0.93 ns** |  **1.00** |         **-** |          **NA** |
| Hoisted | 9     | 209.0 ns | 1.94 ns | 1.52 ns |  0.56 |         - |          NA |
|         |       |          |         |         |       |           |             |
| **Hoisted** | **10**    | **206.8 ns** | **0.71 ns** | **0.51 ns** |  **0.55** |         **-** |          **NA** |
| Control | 10    | 373.2 ns | 1.21 ns | 0.95 ns |  1.00 |         - |          NA |
