```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method           | Round | Mean     | Error   | StdDev  | Ratio | Allocated | Alloc Ratio |
|----------------- |------ |---------:|--------:|--------:|------:|----------:|------------:|
| **Control**          | **1**     | **398.6 ns** | **2.42 ns** | **1.89 ns** |  **1.00** |         **-** |          **NA** |
| SpanIndexOf      | 1     | 258.5 ns | 1.82 ns | 1.20 ns |  0.65 |         - |          NA |
| CopyThenIndexOf  | 1     | 283.3 ns | 4.56 ns | 3.56 ns |  0.71 |         - |          NA |
| Vector128Compare | 1     | 341.9 ns | 3.07 ns | 2.40 ns |  0.86 |         - |          NA |
|                  |       |          |         |         |       |           |             |
| **Vector128Compare** | **2**     | **341.1 ns** | **3.34 ns** | **2.61 ns** |  **0.86** |         **-** |          **NA** |
| CopyThenIndexOf  | 2     | 285.9 ns | 6.49 ns | 5.06 ns |  0.72 |         - |          NA |
| SpanIndexOf      | 2     | 263.0 ns | 5.18 ns | 4.04 ns |  0.66 |         - |          NA |
| Control          | 2     | 398.0 ns | 1.34 ns | 0.89 ns |  1.00 |         - |          NA |
|                  |       |          |         |         |       |           |             |
| **Control**          | **3**     | **398.1 ns** | **0.92 ns** | **0.61 ns** |  **1.00** |         **-** |          **NA** |
| SpanIndexOf      | 3     | 262.3 ns | 4.55 ns | 3.55 ns |  0.66 |         - |          NA |
| CopyThenIndexOf  | 3     | 284.6 ns | 5.31 ns | 4.14 ns |  0.71 |         - |          NA |
| Vector128Compare | 3     | 341.4 ns | 3.21 ns | 2.50 ns |  0.86 |         - |          NA |
|                  |       |          |         |         |       |           |             |
| **Vector128Compare** | **4**     | **342.0 ns** | **3.39 ns** | **2.64 ns** |  **0.86** |         **-** |          **NA** |
| CopyThenIndexOf  | 4     | 284.6 ns | 4.92 ns | 3.84 ns |  0.71 |         - |          NA |
| SpanIndexOf      | 4     | 263.5 ns | 3.07 ns | 2.22 ns |  0.66 |         - |          NA |
| Control          | 4     | 398.8 ns | 1.72 ns | 1.34 ns |  1.00 |         - |          NA |
|                  |       |          |         |         |       |           |             |
| **Control**          | **5**     | **399.2 ns** | **1.73 ns** | **1.25 ns** |  **1.00** |         **-** |          **NA** |
| SpanIndexOf      | 5     | 260.8 ns | 4.81 ns | 3.76 ns |  0.65 |         - |          NA |
| CopyThenIndexOf  | 5     | 286.0 ns | 5.32 ns | 4.15 ns |  0.72 |         - |          NA |
| Vector128Compare | 5     | 339.2 ns | 2.30 ns | 1.52 ns |  0.85 |         - |          NA |
|                  |       |          |         |         |       |           |             |
| **Vector128Compare** | **6**     | **341.5 ns** | **2.74 ns** | **2.14 ns** |  **0.86** |         **-** |          **NA** |
| CopyThenIndexOf  | 6     | 281.6 ns | 4.06 ns | 2.94 ns |  0.71 |         - |          NA |
| SpanIndexOf      | 6     | 261.1 ns | 4.35 ns | 3.40 ns |  0.66 |         - |          NA |
| Control          | 6     | 398.2 ns | 0.99 ns | 0.77 ns |  1.00 |         - |          NA |
|                  |       |          |         |         |       |           |             |
| **Control**          | **7**     | **398.4 ns** | **1.76 ns** | **1.37 ns** |  **1.00** |         **-** |          **NA** |
| SpanIndexOf      | 7     | 260.8 ns | 4.59 ns | 3.58 ns |  0.65 |         - |          NA |
| CopyThenIndexOf  | 7     | 283.7 ns | 5.00 ns | 3.90 ns |  0.71 |         - |          NA |
| Vector128Compare | 7     | 342.2 ns | 3.05 ns | 2.38 ns |  0.86 |         - |          NA |
|                  |       |          |         |         |       |           |             |
| **Vector128Compare** | **8**     | **341.9 ns** | **4.26 ns** | **3.32 ns** |  **0.86** |         **-** |          **NA** |
| CopyThenIndexOf  | 8     | 286.7 ns | 4.60 ns | 3.59 ns |  0.72 |         - |          NA |
| SpanIndexOf      | 8     | 263.0 ns | 4.84 ns | 3.78 ns |  0.66 |         - |          NA |
| Control          | 8     | 399.2 ns | 1.54 ns | 1.12 ns |  1.00 |         - |          NA |
|                  |       |          |         |         |       |           |             |
| **Control**          | **9**     | **399.7 ns** | **2.43 ns** | **1.90 ns** |  **1.00** |         **-** |          **NA** |
| SpanIndexOf      | 9     | 258.0 ns | 1.12 ns | 0.74 ns |  0.65 |         - |          NA |
| CopyThenIndexOf  | 9     | 283.8 ns | 4.66 ns | 3.64 ns |  0.71 |         - |          NA |
| Vector128Compare | 9     | 338.4 ns | 3.36 ns | 2.63 ns |  0.85 |         - |          NA |
|                  |       |          |         |         |       |           |             |
| **Vector128Compare** | **10**    | **339.4 ns** | **2.95 ns** | **2.14 ns** |  **0.85** |         **-** |          **NA** |
| CopyThenIndexOf  | 10    | 284.2 ns | 4.96 ns | 3.87 ns |  0.71 |         - |          NA |
| SpanIndexOf      | 10    | 260.5 ns | 5.06 ns | 3.95 ns |  0.65 |         - |          NA |
| Control          | 10    | 398.8 ns | 1.54 ns | 1.02 ns |  1.00 |         - |          NA |
