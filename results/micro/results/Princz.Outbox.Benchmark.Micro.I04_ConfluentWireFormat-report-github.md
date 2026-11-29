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
| **Control**     | **1**     | **15.39 ns** | **0.034 ns** | **0.027 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 1     | 17.66 ns | 0.072 ns | 0.052 ns |  1.15 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **2**     | **18.11 ns** | **0.057 ns** | **0.038 ns** |  **1.34** |         **-** |          **NA** |
| Control     | 2     | 13.51 ns | 0.033 ns | 0.022 ns |  1.00 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **Control**     | **3**     | **13.80 ns** | **0.067 ns** | **0.049 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 3     | 17.72 ns | 0.059 ns | 0.039 ns |  1.28 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **4**     | **17.77 ns** | **0.100 ns** | **0.078 ns** |  **1.29** |         **-** |          **NA** |
| Control     | 4     | 13.80 ns | 0.148 ns | 0.115 ns |  1.00 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **Control**     | **5**     | **13.63 ns** | **0.066 ns** | **0.048 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 5     | 17.77 ns | 0.133 ns | 0.104 ns |  1.30 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **6**     | **17.84 ns** | **0.144 ns** | **0.112 ns** |  **1.32** |         **-** |          **NA** |
| Control     | 6     | 13.51 ns | 0.032 ns | 0.021 ns |  1.00 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **Control**     | **7**     | **13.66 ns** | **0.061 ns** | **0.044 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 7     | 17.79 ns | 0.101 ns | 0.079 ns |  1.30 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **8**     | **19.22 ns** | **0.193 ns** | **0.151 ns** |  **1.41** |         **-** |          **NA** |
| Control     | 8     | 13.68 ns | 0.096 ns | 0.075 ns |  1.00 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **Control**     | **9**     | **13.76 ns** | **0.028 ns** | **0.018 ns** |  **1.00** |         **-** |          **NA** |
| MassTransit | 9     | 18.15 ns | 0.162 ns | 0.117 ns |  1.32 |         - |          NA |
|             |       |          |          |          |       |           |             |
| **MassTransit** | **10**    | **17.96 ns** | **0.087 ns** | **0.063 ns** |  **1.32** |         **-** |          **NA** |
| Control     | 10    | 13.59 ns | 0.086 ns | 0.067 ns |  1.00 |         - |          NA |
