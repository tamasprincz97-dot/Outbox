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
| **Control**     | **1**     | **3,988.9 ns** |  **4.54 ns** |  **3.00 ns** |  **1.00** |         **-** |          **NA** |
| InlineArray | 1     |   324.8 ns |  1.25 ns |  0.98 ns |  0.08 |         - |          NA |
| DirectRead  | 1     |   333.1 ns |  3.50 ns |  2.73 ns |  0.08 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **DirectRead**  | **2**     |   **352.8 ns** |  **2.25 ns** |  **1.62 ns** |  **0.09** |         **-** |          **NA** |
| InlineArray | 2     |   311.5 ns |  1.26 ns |  0.98 ns |  0.08 |         - |          NA |
| Control     | 2     | 4,003.9 ns | 18.54 ns | 13.40 ns |  1.00 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **Control**     | **3**     | **3,992.5 ns** |  **5.80 ns** |  **4.19 ns** |  **1.00** |         **-** |          **NA** |
| InlineArray | 3     |   311.1 ns |  1.51 ns |  1.18 ns |  0.08 |         - |          NA |
| DirectRead  | 3     |   353.7 ns |  2.32 ns |  1.81 ns |  0.09 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **DirectRead**  | **4**     |   **325.6 ns** |  **5.12 ns** |  **3.99 ns** |  **0.08** |         **-** |          **NA** |
| InlineArray | 4     |   440.3 ns |  1.14 ns |  0.89 ns |  0.11 |         - |          NA |
| Control     | 4     | 3,998.2 ns |  9.43 ns |  7.36 ns |  1.00 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **Control**     | **5**     | **3,994.7 ns** |  **4.74 ns** |  **3.70 ns** |  **1.00** |         **-** |          **NA** |
| InlineArray | 5     |   311.6 ns |  1.61 ns |  1.25 ns |  0.08 |         - |          NA |
| DirectRead  | 5     |   323.7 ns |  2.89 ns |  2.26 ns |  0.08 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **DirectRead**  | **6**     |   **323.8 ns** |  **3.41 ns** |  **2.66 ns** |  **0.08** |         **-** |          **NA** |
| InlineArray | 6     |   322.3 ns |  1.64 ns |  1.28 ns |  0.08 |         - |          NA |
| Control     | 6     | 3,990.6 ns |  5.38 ns |  4.20 ns |  1.00 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **Control**     | **7**     | **3,995.1 ns** |  **8.44 ns** |  **6.10 ns** |  **1.00** |         **-** |          **NA** |
| InlineArray | 7     |   311.5 ns |  1.36 ns |  1.06 ns |  0.08 |         - |          NA |
| DirectRead  | 7     |   323.7 ns |  4.71 ns |  3.68 ns |  0.08 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **DirectRead**  | **8**     |   **331.5 ns** |  **3.80 ns** |  **2.97 ns** |  **0.08** |         **-** |          **NA** |
| InlineArray | 8     |   439.6 ns |  0.91 ns |  0.71 ns |  0.11 |         - |          NA |
| Control     | 8     | 3,993.4 ns |  5.44 ns |  3.93 ns |  1.00 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **Control**     | **9**     | **3,995.3 ns** |  **7.69 ns** |  **5.56 ns** |  **1.00** |         **-** |          **NA** |
| InlineArray | 9     |   325.1 ns |  1.68 ns |  1.31 ns |  0.08 |         - |          NA |
| DirectRead  | 9     |   353.1 ns |  1.63 ns |  1.18 ns |  0.09 |         - |          NA |
|             |       |            |          |          |       |           |             |
| **DirectRead**  | **10**    |   **353.4 ns** |  **1.45 ns** |  **1.13 ns** |  **0.09** |         **-** |          **NA** |
| InlineArray | 10    |   438.5 ns |  1.25 ns |  0.98 ns |  0.11 |         - |          NA |
| Control     | 10    | 3,992.1 ns |  7.44 ns |  4.92 ns |  1.00 |         - |          NA |
