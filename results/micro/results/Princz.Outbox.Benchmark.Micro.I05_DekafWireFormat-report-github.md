```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method      | Round | Mean     | Error    | StdDev   | Ratio | Allocated | Alloc Ratio |
|------------ |------ |---------:|---------:|---------:|------:|----------:|------------:|
| **Control**     | **1**     | **30.29 ns** | **0.179 ns** | **0.140 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 1     | 38.12 ns | 0.194 ns | 0.140 ns |  1.26 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **2**     | **38.42 ns** | **0.112 ns** | **0.081 ns** |  **1.29** |         **-** |          **NA** |
| Control     | 2     | 29.87 ns | 0.147 ns | 0.115 ns |  1.00 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **Control**     | **3**     | **28.80 ns** | **0.077 ns** | **0.051 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 3     | 39.20 ns | 0.247 ns | 0.179 ns |  1.36 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **4**     | **38.73 ns** | **0.254 ns** | **0.199 ns** |  **1.30** |         **-** |          **NA** |
| Control     | 4     | 29.83 ns | 0.136 ns | 0.107 ns |  1.00 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **Control**     | **5**     | **29.91 ns** | **0.107 ns** | **0.077 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 5     | 38.18 ns | 0.269 ns | 0.210 ns |  1.28 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **6**     | **38.41 ns** | **0.161 ns** | **0.126 ns** |  **1.27** |         **-** |          **NA** |
| Control     | 6     | 30.16 ns | 0.111 ns | 0.087 ns |  1.00 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **Control**     | **7**     | **29.85 ns** | **0.085 ns** | **0.056 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 7     | 38.69 ns | 0.266 ns | 0.208 ns |  1.30 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **8**     | **40.34 ns** | **0.234 ns** | **0.155 ns** |  **1.35** |         **-** |          **NA** |
| Control     | 8     | 29.92 ns | 0.095 ns | 0.069 ns |  1.00 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **Control**     | **9**     | **29.82 ns** | **0.160 ns** | **0.125 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 9     | 38.94 ns | 0.234 ns | 0.169 ns |  1.31 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **10**    | **38.52 ns** | **0.269 ns** | **0.210 ns** |  **1.28** |         **-** |          **NA** |
| Control     | 10    | 29.99 ns | 0.087 ns | 0.063 ns |  1.00 |         - |          NA |
