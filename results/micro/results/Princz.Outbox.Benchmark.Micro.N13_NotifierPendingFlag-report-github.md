```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method      | Round | Mean       | Error    | StdDev   | Ratio | Allocated | Alloc Ratio |
|------------ |------ |-----------:|---------:|---------:|------:|----------:|------------:|
| **Control**     | **1**     | **8,994.5 ns** | **16.31 ns** | **12.73 ns** |  **1.00** |         **-** |          **NA** |
| PendingFlag | 1     |   191.4 ns |  0.81 ns |  0.54 ns |  0.02 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **PendingFlag** | **2**     |   **191.0 ns** |  **1.19 ns** |  **0.93 ns** |  **0.02** |         **-** |          **NA** |
| Control     | 2     | 9,061.4 ns | 16.54 ns | 11.96 ns |  1.00 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **Control**     | **3**     | **9,058.2 ns** | **22.22 ns** | **17.35 ns** |  **1.00** |         **-** |          **NA** |
| PendingFlag | 3     |   190.9 ns |  1.30 ns |  0.86 ns |  0.02 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **PendingFlag** | **4**     |   **191.2 ns** |  **1.39 ns** |  **1.00 ns** |  **0.02** |         **-** |          **NA** |
| Control     | 4     | 9,055.3 ns | 16.42 ns | 11.87 ns |  1.00 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **Control**     | **5**     | **9,019.7 ns** | **30.77 ns** | **22.25 ns** |  **1.00** |         **-** |          **NA** |
| PendingFlag | 5     |   190.7 ns |  1.36 ns |  0.98 ns |  0.02 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **PendingFlag** | **6**     |   **191.0 ns** |  **1.47 ns** |  **0.97 ns** |  **0.02** |         **-** |          **NA** |
| Control     | 6     | 9,054.4 ns | 17.94 ns | 11.87 ns |  1.00 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **Control**     | **7**     | **8,989.5 ns** | **30.50 ns** | **22.06 ns** |  **1.00** |         **-** |          **NA** |
| PendingFlag | 7     |   191.0 ns |  1.16 ns |  0.84 ns |  0.02 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **PendingFlag** | **8**     |   **192.2 ns** |  **2.96 ns** |  **1.96 ns** |  **0.02** |         **-** |          **NA** |
| Control     | 8     | 9,040.8 ns | 17.00 ns | 12.29 ns |  1.00 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **Control**     | **9**     | **8,999.5 ns** | **25.19 ns** | **19.67 ns** |  **1.00** |         **-** |          **NA** |
| PendingFlag | 9     |   191.2 ns |  0.80 ns |  0.63 ns |  0.02 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **PendingFlag** | **10**    |   **190.9 ns** |  **0.84 ns** |  **0.61 ns** |  **0.02** |         **-** |          **NA** |
| Control     | 10    | 9,039.6 ns | 13.82 ns |  9.99 ns |  1.00 |         - |          NA |
