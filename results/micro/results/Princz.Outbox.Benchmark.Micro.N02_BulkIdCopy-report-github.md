```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method   | Round | Mean     | Error    | StdDev   | Ratio | Allocated | Alloc Ratio |
|--------- |------ |---------:|---------:|---------:|------:|----------:|------------:|
| **Control**  | **1**     | **42.55 ns** | **0.051 ns** | **0.040 ns** |  **1.00** |         **-** |          **NA** |
| BulkCopy | 1     | 17.97 ns | 0.109 ns | 0.085 ns |  0.42 |         - |          NA |
|          |       |          |          |          |       |           |             |
| **BulkCopy** | **2**     | **17.97 ns** | **0.059 ns** | **0.046 ns** |  **0.42** |         **-** |          **NA** |
| Control  | 2     | 42.82 ns | 0.158 ns | 0.124 ns |  1.00 |         - |          NA |
|          |       |          |          |          |       |           |             |
| **Control**  | **3**     | **42.78 ns** | **0.167 ns** | **0.131 ns** |  **1.00** |         **-** |          **NA** |
| BulkCopy | 3     | 17.98 ns | 0.107 ns | 0.083 ns |  0.42 |         - |          NA |
|          |       |          |          |          |       |           |             |
| **BulkCopy** | **4**     | **17.95 ns** | **0.067 ns** | **0.048 ns** |  **0.42** |         **-** |          **NA** |
| Control  | 4     | 42.73 ns | 0.121 ns | 0.087 ns |  1.00 |         - |          NA |
|          |       |          |          |          |       |           |             |
| **Control**  | **5**     | **42.71 ns** | **0.161 ns** | **0.126 ns** |  **1.00** |         **-** |          **NA** |
| BulkCopy | 5     | 17.95 ns | 0.088 ns | 0.068 ns |  0.42 |         - |          NA |
|          |       |          |          |          |       |           |             |
| **BulkCopy** | **6**     | **17.96 ns** | **0.071 ns** | **0.051 ns** |  **0.42** |         **-** |          **NA** |
| Control  | 6     | 42.65 ns | 0.095 ns | 0.074 ns |  1.00 |         - |          NA |
|          |       |          |          |          |       |           |             |
| **Control**  | **7**     | **42.73 ns** | **0.153 ns** | **0.120 ns** |  **1.00** |         **-** |          **NA** |
| BulkCopy | 7     | 17.96 ns | 0.070 ns | 0.055 ns |  0.42 |         - |          NA |
|          |       |          |          |          |       |           |             |
| **BulkCopy** | **8**     | **17.97 ns** | **0.062 ns** | **0.045 ns** |  **0.42** |         **-** |          **NA** |
| Control  | 8     | 42.70 ns | 0.164 ns | 0.128 ns |  1.00 |         - |          NA |
|          |       |          |          |          |       |           |             |
| **Control**  | **9**     | **42.71 ns** | **0.154 ns** | **0.120 ns** |  **1.00** |         **-** |          **NA** |
| BulkCopy | 9     | 17.97 ns | 0.057 ns | 0.041 ns |  0.42 |         - |          NA |
|          |       |          |          |          |       |           |             |
| **BulkCopy** | **10**    | **17.94 ns** | **0.045 ns** | **0.033 ns** |  **0.41** |         **-** |          **NA** |
| Control  | 10    | 43.50 ns | 0.181 ns | 0.131 ns |  1.00 |         - |          NA |
