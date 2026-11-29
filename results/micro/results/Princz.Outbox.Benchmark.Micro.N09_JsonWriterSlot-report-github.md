```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method     | Round | Mean     | Error    | StdDev   | Ratio | Allocated | Alloc Ratio |
|----------- |------ |---------:|---------:|---------:|------:|----------:|------------:|
| **Control**    | **1**     | **79.82 ns** | **0.543 ns** | **0.424 ns** |  **1.00** |         **-** |          **NA** |
| ThreadSlot | 1     | 78.62 ns | 0.329 ns | 0.257 ns |  0.98 |         - |          NA |
|            |       |          |          |          |       |           |             |
| **ThreadSlot** | **2**     | **76.79 ns** | **0.529 ns** | **0.413 ns** |  **0.94** |         **-** |          **NA** |
| Control    | 2     | 81.54 ns | 0.478 ns | 0.373 ns |  1.00 |         - |          NA |
|            |       |          |          |          |       |           |             |
| **Control**    | **3**     | **83.43 ns** | **0.286 ns** | **0.207 ns** |  **1.00** |         **-** |          **NA** |
| ThreadSlot | 3     | 78.35 ns | 0.357 ns | 0.258 ns |  0.94 |         - |          NA |
|            |       |          |          |          |       |           |             |
| **ThreadSlot** | **4**     | **80.60 ns** | **0.449 ns** | **0.350 ns** |  **0.97** |         **-** |          **NA** |
| Control    | 4     | 83.11 ns | 0.458 ns | 0.358 ns |  1.00 |         - |          NA |
|            |       |          |          |          |       |           |             |
| **Control**    | **5**     | **86.02 ns** | **0.259 ns** | **0.202 ns** |  **1.00** |         **-** |          **NA** |
| ThreadSlot | 5     | 82.60 ns | 0.499 ns | 0.390 ns |  0.96 |         - |          NA |
|            |       |          |          |          |       |           |             |
| **ThreadSlot** | **6**     | **77.46 ns** | **0.400 ns** | **0.289 ns** |  **0.87** |         **-** |          **NA** |
| Control    | 6     | 88.87 ns | 0.149 ns | 0.108 ns |  1.00 |         - |          NA |
|            |       |          |          |          |       |           |             |
| **Control**    | **7**     | **80.86 ns** | **0.361 ns** | **0.261 ns** |  **1.00** |         **-** |          **NA** |
| ThreadSlot | 7     | 92.50 ns | 0.362 ns | 0.262 ns |  1.14 |         - |          NA |
|            |       |          |          |          |       |           |             |
| **ThreadSlot** | **8**     | **76.30 ns** | **0.503 ns** | **0.393 ns** |  **0.97** |         **-** |          **NA** |
| Control    | 8     | 78.53 ns | 0.369 ns | 0.288 ns |  1.00 |         - |          NA |
|            |       |          |          |          |       |           |             |
| **Control**    | **9**     | **85.71 ns** | **0.385 ns** | **0.301 ns** |  **1.00** |         **-** |          **NA** |
| ThreadSlot | 9     | 77.82 ns | 0.532 ns | 0.415 ns |  0.91 |         - |          NA |
|            |       |          |          |          |       |           |             |
| **ThreadSlot** | **10**    | **76.93 ns** | **0.196 ns** | **0.141 ns** |  **0.98** |         **-** |          **NA** |
| Control    | 10    | 78.82 ns | 0.267 ns | 0.177 ns |  1.00 |         - |          NA |
