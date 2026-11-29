```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method       | Round | Mean     | Error   | StdDev  | Ratio | Allocated | Alloc Ratio |
|------------- |------ |---------:|--------:|--------:|------:|----------:|------------:|
| **Control**      | **1**     | **459.5 ns** | **0.72 ns** | **0.47 ns** |  **1.00** |         **-** |          **NA** |
| ControlAgain | 1     | 460.2 ns | 2.47 ns | 1.93 ns |  1.00 |         - |          NA |
| RefReadonly  | 1     | 452.5 ns | 1.70 ns | 1.33 ns |  0.98 |         - |          NA |
|              |       |          |         |         |       |           |             |
| **RefReadonly**  | **2**     | **451.8 ns** | **0.75 ns** | **0.50 ns** |  **0.98** |         **-** |          **NA** |
| ControlAgain | 2     | 458.3 ns | 0.83 ns | 0.60 ns |  1.00 |         - |          NA |
| Control      | 2     | 460.4 ns | 1.03 ns | 0.74 ns |  1.00 |         - |          NA |
|              |       |          |         |         |       |           |             |
| **Control**      | **3**     | **460.2 ns** | **1.78 ns** | **1.39 ns** |  **1.00** |         **-** |          **NA** |
| ControlAgain | 3     | 458.8 ns | 1.63 ns | 1.27 ns |  1.00 |         - |          NA |
| RefReadonly  | 3     | 454.6 ns | 4.82 ns | 3.76 ns |  0.99 |         - |          NA |
|              |       |          |         |         |       |           |             |
| **RefReadonly**  | **4**     | **452.5 ns** | **1.61 ns** | **1.26 ns** |  **0.98** |         **-** |          **NA** |
| ControlAgain | 4     | 458.4 ns | 1.61 ns | 1.25 ns |  1.00 |         - |          NA |
| Control      | 4     | 460.7 ns | 1.59 ns | 1.24 ns |  1.00 |         - |          NA |
|              |       |          |         |         |       |           |             |
| **Control**      | **5**     | **460.4 ns** | **1.45 ns** | **1.14 ns** |  **1.00** |         **-** |          **NA** |
| ControlAgain | 5     | 458.3 ns | 0.64 ns | 0.42 ns |  1.00 |         - |          NA |
| RefReadonly  | 5     | 453.0 ns | 1.26 ns | 0.91 ns |  0.98 |         - |          NA |
|              |       |          |         |         |       |           |             |
| **RefReadonly**  | **6**     | **452.4 ns** | **1.80 ns** | **1.40 ns** |  **0.98** |         **-** |          **NA** |
| ControlAgain | 6     | 458.8 ns | 1.48 ns | 1.15 ns |  1.00 |         - |          NA |
| Control      | 6     | 460.7 ns | 1.52 ns | 1.10 ns |  1.00 |         - |          NA |
|              |       |          |         |         |       |           |             |
| **Control**      | **7**     | **460.1 ns** | **1.73 ns** | **1.35 ns** |  **1.00** |         **-** |          **NA** |
| ControlAgain | 7     | 457.9 ns | 0.59 ns | 0.39 ns |  1.00 |         - |          NA |
| RefReadonly  | 7     | 452.1 ns | 0.76 ns | 0.55 ns |  0.98 |         - |          NA |
|              |       |          |         |         |       |           |             |
| **RefReadonly**  | **8**     | **452.5 ns** | **1.22 ns** | **0.95 ns** |  **0.98** |         **-** |          **NA** |
| ControlAgain | 8     | 459.1 ns | 1.88 ns | 1.47 ns |  1.00 |         - |          NA |
| Control      | 8     | 460.6 ns | 2.29 ns | 1.78 ns |  1.00 |         - |          NA |
|              |       |          |         |         |       |           |             |
| **Control**      | **9**     | **460.2 ns** | **1.57 ns** | **1.23 ns** |  **1.00** |         **-** |          **NA** |
| ControlAgain | 9     | 459.1 ns | 2.32 ns | 1.81 ns |  1.00 |         - |          NA |
| RefReadonly  | 9     | 453.3 ns | 1.90 ns | 1.48 ns |  0.99 |         - |          NA |
|              |       |          |         |         |       |           |             |
| **RefReadonly**  | **10**    | **452.4 ns** | **1.18 ns** | **0.85 ns** |  **0.98** |         **-** |          **NA** |
| ControlAgain | 10    | 457.9 ns | 0.69 ns | 0.50 ns |  0.99 |         - |          NA |
| Control      | 10    | 460.7 ns | 2.25 ns | 1.76 ns |  1.00 |         - |          NA |
