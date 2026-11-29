```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method        | Round | Mean     | Error   | StdDev  | Ratio | Allocated | Alloc Ratio |
|-------------- |------ |---------:|--------:|--------:|------:|----------:|------------:|
| **Control**       | **1**     | **627.6 ns** | **5.90 ns** | **4.60 ns** |  **1.00** |         **-** |          **NA** |
| InlineHolders | 1     | 528.1 ns | 0.98 ns | 0.77 ns |  0.84 |         - |          NA |
|               |       |          |         |         |       |           |             |
| **InlineHolders** | **2**     | **526.6 ns** | **3.27 ns** | **2.55 ns** |  **0.83** |         **-** |          **NA** |
| Control       | 2     | 631.0 ns | 1.64 ns | 1.18 ns |  1.00 |         - |          NA |
|               |       |          |         |         |       |           |             |
| **Control**       | **3**     | **628.1 ns** | **3.27 ns** | **2.55 ns** |  **1.00** |         **-** |          **NA** |
| InlineHolders | 3     | 527.3 ns | 1.13 ns | 0.88 ns |  0.84 |         - |          NA |
|               |       |          |         |         |       |           |             |
| **InlineHolders** | **4**     | **527.7 ns** | **2.90 ns** | **2.27 ns** |  **0.84** |         **-** |          **NA** |
| Control       | 4     | 629.4 ns | 2.61 ns | 2.04 ns |  1.00 |         - |          NA |
|               |       |          |         |         |       |           |             |
| **Control**       | **5**     | **629.2 ns** | **3.99 ns** | **3.12 ns** |  **1.00** |         **-** |          **NA** |
| InlineHolders | 5     | 524.5 ns | 2.57 ns | 2.01 ns |  0.83 |         - |          NA |
|               |       |          |         |         |       |           |             |
| **InlineHolders** | **6**     | **530.8 ns** | **3.38 ns** | **2.64 ns** |  **0.82** |         **-** |          **NA** |
| Control       | 6     | 645.3 ns | 2.66 ns | 2.08 ns |  1.00 |         - |          NA |
|               |       |          |         |         |       |           |             |
| **Control**       | **7**     | **628.8 ns** | **5.67 ns** | **4.42 ns** |  **1.00** |         **-** |          **NA** |
| InlineHolders | 7     | 525.4 ns | 2.23 ns | 1.74 ns |  0.84 |         - |          NA |
|               |       |          |         |         |       |           |             |
| **InlineHolders** | **8**     | **527.6 ns** | **2.31 ns** | **1.80 ns** |  **0.84** |         **-** |          **NA** |
| Control       | 8     | 627.1 ns | 4.92 ns | 3.84 ns |  1.00 |         - |          NA |
|               |       |          |         |         |       |           |             |
| **Control**       | **9**     | **628.1 ns** | **2.10 ns** | **1.64 ns** |  **1.00** |         **-** |          **NA** |
| InlineHolders | 9     | 526.2 ns | 2.96 ns | 2.31 ns |  0.84 |         - |          NA |
|               |       |          |         |         |       |           |             |
| **InlineHolders** | **10**    | **527.4 ns** | **2.09 ns** | **1.51 ns** |  **0.84** |         **-** |          **NA** |
| Control       | 10    | 630.5 ns | 6.66 ns | 5.20 ns |  1.00 |         - |          NA |
