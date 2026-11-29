```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method         | NowPerId | Round | Mean       | Error    | StdDev   | Ratio | Allocated | Alloc Ratio |
|--------------- |--------- |------ |-----------:|---------:|---------:|------:|----------:|------------:|
| **Control**        | **False**    | **1**     |   **739.0 ns** |  **1.92 ns** |  **1.50 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | False    | 1     |   421.1 ns |  1.63 ns |  1.27 ns |  0.57 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **False**    | **2**     |   **421.3 ns** |  **1.61 ns** |  **1.26 ns** |  **0.57** |         **-** |          **NA** |
| Control        | False    | 2     |   738.7 ns |  1.56 ns |  1.13 ns |  1.00 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **Control**        | **False**    | **3**     |   **737.7 ns** |  **0.51 ns** |  **0.37 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | False    | 3     |   420.5 ns |  1.61 ns |  1.25 ns |  0.57 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **False**    | **4**     |   **421.0 ns** |  **2.12 ns** |  **1.65 ns** |  **0.57** |         **-** |          **NA** |
| Control        | False    | 4     |   738.6 ns |  1.01 ns |  0.79 ns |  1.00 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **Control**        | **False**    | **5**     |   **738.1 ns** |  **1.13 ns** |  **0.88 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | False    | 5     |   421.2 ns |  1.92 ns |  1.50 ns |  0.57 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **False**    | **6**     |   **442.6 ns** |  **0.77 ns** |  **0.55 ns** |  **0.60** |         **-** |          **NA** |
| Control        | False    | 6     |   737.9 ns |  0.70 ns |  0.50 ns |  1.00 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **Control**        | **False**    | **7**     |   **738.5 ns** |  **1.53 ns** |  **1.19 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | False    | 7     |   421.5 ns |  1.06 ns |  0.76 ns |  0.57 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **False**    | **8**     |   **422.6 ns** |  **2.30 ns** |  **1.80 ns** |  **0.57** |         **-** |          **NA** |
| Control        | False    | 8     |   738.8 ns |  1.42 ns |  1.03 ns |  1.00 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **Control**        | **False**    | **9**     |   **740.7 ns** |  **5.33 ns** |  **3.85 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | False    | 9     |   421.7 ns |  1.42 ns |  1.02 ns |  0.57 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **False**    | **10**    |   **444.3 ns** |  **0.80 ns** |  **0.53 ns** |  **0.60** |         **-** |          **NA** |
| Control        | False    | 10    |   738.5 ns |  1.16 ns |  0.84 ns |  1.00 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **Control**        | **True**     | **1**     | **2,485.6 ns** |  **9.24 ns** |  **7.22 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | True     | 1     | 1,476.7 ns | 15.41 ns | 12.03 ns |  0.59 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **True**     | **2**     | **1,470.5 ns** |  **4.92 ns** |  **3.56 ns** |  **0.59** |         **-** |          **NA** |
| Control        | True     | 2     | 2,487.0 ns | 13.21 ns | 10.31 ns |  1.00 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **Control**        | **True**     | **3**     | **2,481.8 ns** |  **4.73 ns** |  **3.42 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | True     | 3     | 1,471.4 ns |  6.28 ns |  4.54 ns |  0.59 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **True**     | **4**     | **1,474.9 ns** | **12.02 ns** |  **8.69 ns** |  **0.59** |         **-** |          **NA** |
| Control        | True     | 4     | 2,484.2 ns |  6.16 ns |  4.81 ns |  1.00 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **Control**        | **True**     | **5**     | **2,480.4 ns** |  **3.99 ns** |  **2.64 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | True     | 5     | 1,485.8 ns | 16.48 ns | 12.87 ns |  0.60 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **True**     | **6**     | **1,479.4 ns** | **13.99 ns** | **10.92 ns** |  **0.60** |         **-** |          **NA** |
| Control        | True     | 6     | 2,483.9 ns |  8.29 ns |  6.48 ns |  1.00 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **Control**        | **True**     | **7**     | **2,484.4 ns** | **13.55 ns** | **10.58 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | True     | 7     | 1,479.5 ns | 16.41 ns | 12.81 ns |  0.60 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **True**     | **8**     | **1,478.8 ns** | **12.86 ns** | **10.04 ns** |  **0.59** |         **-** |          **NA** |
| Control        | True     | 8     | 2,485.9 ns | 10.80 ns |  8.43 ns |  1.00 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **Control**        | **True**     | **9**     | **2,484.1 ns** |  **9.77 ns** |  **7.63 ns** |  **1.00** |         **-** |          **NA** |
| TickArithmetic | True     | 9     | 1,480.1 ns | 14.06 ns | 10.98 ns |  0.60 |         - |          NA |
|                |          |       |            |          |          |       |           |             |
| **TickArithmetic** | **True**     | **10**    | **1,478.8 ns** | **16.20 ns** | **12.65 ns** |  **0.59** |         **-** |          **NA** |
| Control        | True     | 10    | 2,488.8 ns |  9.26 ns |  7.23 ns |  1.00 |         - |          NA |
