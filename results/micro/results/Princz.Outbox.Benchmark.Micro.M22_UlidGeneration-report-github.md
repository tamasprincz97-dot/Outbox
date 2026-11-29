```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method             | Round | Mean     | Error    | StdDev   | Ratio | Allocated | Alloc Ratio |
|------------------- |------ |---------:|---------:|---------:|------:|----------:|------------:|
| **Control**            | **1**     | **26.88 μs** | **0.077 μs** | **0.056 μs** |  **1.00** |         **-** |          **NA** |
| MonotonicIncrement | 1     | 28.52 μs | 0.028 μs | 0.019 μs |  1.06 |         - |          NA |
| MonotonicRandom    | 1     | 31.96 μs | 0.064 μs | 0.042 μs |  1.19 |         - |          NA |
|                    |       |          |          |          |       |           |             |
| **MonotonicRandom**    | **2**     | **30.52 μs** | **0.042 μs** | **0.028 μs** |  **1.14** |         **-** |          **NA** |
| MonotonicIncrement | 2     | 28.55 μs | 0.051 μs | 0.037 μs |  1.06 |         - |          NA |
| Control            | 2     | 26.84 μs | 0.045 μs | 0.030 μs |  1.00 |         - |          NA |
|                    |       |          |          |          |       |           |             |
| **Control**            | **3**     | **27.08 μs** | **0.023 μs** | **0.018 μs** |  **1.00** |         **-** |          **NA** |
| MonotonicIncrement | 3     | 28.56 μs | 0.045 μs | 0.035 μs |  1.05 |         - |          NA |
| MonotonicRandom    | 3     | 30.55 μs | 0.067 μs | 0.045 μs |  1.13 |         - |          NA |
|                    |       |          |          |          |       |           |             |
| **MonotonicRandom**    | **4**     | **30.55 μs** | **0.058 μs** | **0.042 μs** |  **1.14** |         **-** |          **NA** |
| MonotonicIncrement | 4     | 26.76 μs | 0.046 μs | 0.033 μs |  1.00 |         - |          NA |
| Control            | 4     | 26.85 μs | 0.040 μs | 0.031 μs |  1.00 |         - |          NA |
|                    |       |          |          |          |       |           |             |
| **Control**            | **5**     | **26.85 μs** | **0.034 μs** | **0.027 μs** |  **1.00** |         **-** |          **NA** |
| MonotonicIncrement | 5     | 26.75 μs | 0.097 μs | 0.070 μs |  1.00 |         - |          NA |
| MonotonicRandom    | 5     | 30.53 μs | 0.038 μs | 0.025 μs |  1.14 |         - |          NA |
|                    |       |          |          |          |       |           |             |
| **MonotonicRandom**    | **6**     | **30.54 μs** | **0.060 μs** | **0.044 μs** |  **1.14** |         **-** |          **NA** |
| MonotonicIncrement | 6     | 28.51 μs | 0.039 μs | 0.030 μs |  1.06 |         - |          NA |
| Control            | 6     | 26.87 μs | 0.049 μs | 0.035 μs |  1.00 |         - |          NA |
|                    |       |          |          |          |       |           |             |
| **Control**            | **7**     | **26.88 μs** | **0.056 μs** | **0.037 μs** |  **1.00** |         **-** |          **NA** |
| MonotonicIncrement | 7     | 28.59 μs | 0.045 μs | 0.032 μs |  1.06 |         - |          NA |
| MonotonicRandom    | 7     | 32.00 μs | 0.050 μs | 0.033 μs |  1.19 |         - |          NA |
|                    |       |          |          |          |       |           |             |
| **MonotonicRandom**    | **8**     | **30.60 μs** | **0.052 μs** | **0.038 μs** |  **1.14** |         **-** |          **NA** |
| MonotonicIncrement | 8     | 26.79 μs | 0.077 μs | 0.060 μs |  1.00 |         - |          NA |
| Control            | 8     | 26.88 μs | 0.053 μs | 0.035 μs |  1.00 |         - |          NA |
|                    |       |          |          |          |       |           |             |
| **Control**            | **9**     | **27.04 μs** | **0.326 μs** | **0.236 μs** |  **1.00** |         **-** |          **NA** |
| MonotonicIncrement | 9     | 26.78 μs | 0.087 μs | 0.063 μs |  0.99 |         - |          NA |
| MonotonicRandom    | 9     | 31.98 μs | 0.048 μs | 0.038 μs |  1.18 |         - |          NA |
|                    |       |          |          |          |       |           |             |
| **MonotonicRandom**    | **10**    | **30.90 μs** | **0.048 μs** | **0.038 μs** |  **1.15** |         **-** |          **NA** |
| MonotonicIncrement | 10    | 26.80 μs | 0.065 μs | 0.047 μs |  1.00 |         - |          NA |
| Control            | 10    | 26.87 μs | 0.053 μs | 0.039 μs |  1.00 |         - |          NA |
