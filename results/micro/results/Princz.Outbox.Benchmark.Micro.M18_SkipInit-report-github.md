```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method   | Round | Mean     | Error   | StdDev  | Ratio | Allocated | Alloc Ratio |
|--------- |------ |---------:|--------:|--------:|------:|----------:|------------:|
| **Control**  | **1**     | **439.6 ns** | **1.36 ns** | **0.98 ns** |  **1.00** |         **-** |          **NA** |
| SkipInit | 1     | 373.9 ns | 1.20 ns | 0.94 ns |  0.85 |         - |          NA |
|          |       |          |         |         |       |           |             |
| **SkipInit** | **2**     | **373.7 ns** | **0.46 ns** | **0.33 ns** |  **1.00** |         **-** |          **NA** |
| Control  | 2     | 375.2 ns | 1.04 ns | 0.81 ns |  1.00 |         - |          NA |
|          |       |          |         |         |       |           |             |
| **Control**  | **3**     | **375.8 ns** | **1.54 ns** | **1.20 ns** |  **1.00** |         **-** |          **NA** |
| SkipInit | 3     | 373.9 ns | 0.79 ns | 0.57 ns |  1.00 |         - |          NA |
|          |       |          |         |         |       |           |             |
| **SkipInit** | **4**     | **373.8 ns** | **1.10 ns** | **0.86 ns** |  **1.00** |         **-** |          **NA** |
| Control  | 4     | 374.8 ns | 0.62 ns | 0.45 ns |  1.00 |         - |          NA |
|          |       |          |         |         |       |           |             |
| **Control**  | **5**     | **374.8 ns** | **0.35 ns** | **0.27 ns** |  **1.00** |         **-** |          **NA** |
| SkipInit | 5     | 373.4 ns | 0.62 ns | 0.41 ns |  1.00 |         - |          NA |
|          |       |          |         |         |       |           |             |
| **SkipInit** | **6**     | **373.8 ns** | **0.82 ns** | **0.54 ns** |  **0.85** |         **-** |          **NA** |
| Control  | 6     | 441.3 ns | 1.32 ns | 1.03 ns |  1.00 |         - |          NA |
|          |       |          |         |         |       |           |             |
| **Control**  | **7**     | **374.9 ns** | **1.57 ns** | **1.13 ns** |  **1.00** |         **-** |          **NA** |
| SkipInit | 7     | 374.0 ns | 0.99 ns | 0.77 ns |  1.00 |         - |          NA |
|          |       |          |         |         |       |           |             |
| **SkipInit** | **8**     | **374.7 ns** | **1.38 ns** | **1.07 ns** |  **1.00** |         **-** |          **NA** |
| Control  | 8     | 375.0 ns | 0.82 ns | 0.60 ns |  1.00 |         - |          NA |
|          |       |          |         |         |       |           |             |
| **Control**  | **9**     | **440.8 ns** | **1.01 ns** | **0.79 ns** |  **1.00** |         **-** |          **NA** |
| SkipInit | 9     | 374.5 ns | 1.38 ns | 1.08 ns |  0.85 |         - |          NA |
|          |       |          |         |         |       |           |             |
| **SkipInit** | **10**    | **374.4 ns** | **1.46 ns** | **1.14 ns** |  **1.00** |         **-** |          **NA** |
| Control  | 10    | 375.3 ns | 1.44 ns | 1.13 ns |  1.00 |         - |          NA |
