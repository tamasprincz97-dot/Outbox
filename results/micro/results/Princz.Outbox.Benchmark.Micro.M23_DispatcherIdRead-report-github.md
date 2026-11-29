```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method   | Round | Mean        | Error    | StdDev   | Ratio | Allocated | Alloc Ratio |
|--------- |------ |------------:|---------:|---------:|------:|----------:|------------:|
| **Control**  | **1**     |  **7,967.2 ns** | **25.67 ns** | **20.04 ns** |  **1.00** |         **-** |          **NA** |
| IdPerRow | 1     |    820.9 ns |  3.01 ns |  2.35 ns |  0.10 |         - |          NA |
| BulkIds  | 1     |    889.4 ns |  4.88 ns |  3.53 ns |  0.11 |         - |          NA |
|          |       |             |          |          |       |           |             |
| **BulkIds**  | **2**     |    **890.2 ns** |  **5.16 ns** |  **3.41 ns** |  **0.06** |         **-** |          **NA** |
| IdPerRow | 2     |    815.6 ns |  1.91 ns |  1.38 ns |  0.05 |         - |          NA |
| Control  | 2     | 15,538.0 ns | 37.43 ns | 29.22 ns |  1.00 |         - |          NA |
|          |       |             |          |          |       |           |             |
| **Control**  | **3**     |  **6,923.3 ns** | **11.66 ns** |  **7.71 ns** |  **1.00** |         **-** |          **NA** |
| IdPerRow | 3     |    913.3 ns |  2.44 ns |  1.61 ns |  0.13 |         - |          NA |
| BulkIds  | 3     |    891.5 ns |  4.55 ns |  3.29 ns |  0.13 |         - |          NA |
|          |       |             |          |          |       |           |             |
| **BulkIds**  | **4**     |    **894.1 ns** |  **6.26 ns** |  **4.89 ns** |  **0.13** |         **-** |          **NA** |
| IdPerRow | 4     |    814.2 ns |  2.66 ns |  1.93 ns |  0.12 |         - |          NA |
| Control  | 4     |  6,919.3 ns | 11.98 ns |  8.66 ns |  1.00 |         - |          NA |
|          |       |             |          |          |       |           |             |
| **Control**  | **5**     |  **7,924.0 ns** | **18.76 ns** | **13.57 ns** |  **1.00** |         **-** |          **NA** |
| IdPerRow | 5     |    815.2 ns |  2.00 ns |  1.45 ns |  0.10 |         - |          NA |
| BulkIds  | 5     |    894.7 ns | 11.17 ns |  8.08 ns |  0.11 |         - |          NA |
|          |       |             |          |          |       |           |             |
| **BulkIds**  | **6**     |    **893.5 ns** |  **8.06 ns** |  **5.82 ns** |  **0.13** |         **-** |          **NA** |
| IdPerRow | 6     |    813.0 ns |  2.28 ns |  1.65 ns |  0.12 |         - |          NA |
| Control  | 6     |  6,774.6 ns | 34.27 ns | 26.76 ns |  1.00 |         - |          NA |
|          |       |             |          |          |       |           |             |
| **Control**  | **7**     |  **7,918.1 ns** | **12.66 ns** |  **9.16 ns** |  **1.00** |         **-** |          **NA** |
| IdPerRow | 7     |    818.5 ns |  3.63 ns |  2.84 ns |  0.10 |         - |          NA |
| BulkIds  | 7     |    891.8 ns |  4.83 ns |  3.49 ns |  0.11 |         - |          NA |
|          |       |             |          |          |       |           |             |
| **BulkIds**  | **8**     |    **892.4 ns** |  **7.69 ns** |  **6.00 ns** |  **0.13** |         **-** |          **NA** |
| IdPerRow | 8     |    911.5 ns |  2.41 ns |  1.74 ns |  0.13 |         - |          NA |
| Control  | 8     |  6,922.3 ns | 17.90 ns | 13.97 ns |  1.00 |         - |          NA |
|          |       |             |          |          |       |           |             |
| **Control**  | **9**     |  **6,914.1 ns** | **10.40 ns** |  **8.12 ns** |  **1.00** |         **-** |          **NA** |
| IdPerRow | 9     |    812.8 ns |  1.99 ns |  1.44 ns |  0.12 |         - |          NA |
| BulkIds  | 9     |    891.7 ns |  4.64 ns |  3.63 ns |  0.13 |         - |          NA |
|          |       |             |          |          |       |           |             |
| **BulkIds**  | **10**    |    **899.1 ns** |  **7.95 ns** |  **6.21 ns** |  **0.11** |         **-** |          **NA** |
| IdPerRow | 10    |    804.8 ns |  3.66 ns |  2.65 ns |  0.10 |         - |          NA |
| Control  | 10    |  7,920.9 ns | 16.86 ns | 12.19 ns |  1.00 |         - |          NA |
