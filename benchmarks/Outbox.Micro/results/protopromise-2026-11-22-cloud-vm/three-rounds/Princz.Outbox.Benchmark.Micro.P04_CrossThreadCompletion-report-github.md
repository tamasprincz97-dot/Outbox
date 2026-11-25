```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method                | InFlight | Round | Mean       | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|---------------------- |--------- |------ |-----------:|----------:|----------:|------:|--------:|----------:|------------:|
| **Control**               | **1**        | **1**     | **1,381.0 ns** | **128.97 ns** | **100.69 ns** |  **1.00** |    **0.10** |         **-** |          **NA** |
| ControlAgain          | 1        | 1     | 1,492.4 ns | 100.75 ns |  78.66 ns |  1.09 |    0.09 |         - |          NA |
| PlainTask             | 1        | 1     | 1,367.1 ns |  77.10 ns |  51.00 ns |  0.99 |    0.08 |     152 B |          NA |
| AsyncPromise          | 1        | 1     | 1,197.4 ns | 107.51 ns |  83.94 ns |  0.87 |    0.08 |         - |          NA |
| PromiseFlowingContext | 1        | 1     | 1,680.2 ns | 158.85 ns | 124.02 ns |  1.22 |    0.12 |         - |          NA |
| PromiseAsValueTask    | 1        | 1     | 1,580.2 ns | 164.35 ns | 128.31 ns |  1.15 |    0.12 |         - |          NA |
|                       |          |       |            |           |           |       |         |           |             |
| **PromiseAsValueTask**    | **1**        | **2**     | **1,651.6 ns** |  **83.19 ns** |  **64.95 ns** |  **1.18** |    **0.05** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | 2     | 1,813.1 ns |  80.06 ns |  62.51 ns |  1.30 |    0.05 |         - |          NA |
| AsyncPromise          | 1        | 2     | 1,418.1 ns | 263.10 ns | 205.41 ns |  1.02 |    0.14 |         - |          NA |
| PlainTask             | 1        | 2     | 1,288.5 ns | 553.07 ns | 431.80 ns |  0.92 |    0.30 |     152 B |          NA |
| ControlAgain          | 1        | 2     | 1,375.7 ns | 440.72 ns | 344.09 ns |  0.99 |    0.24 |         - |          NA |
| Control               | 1        | 2     | 1,397.4 ns |  48.94 ns |  38.21 ns |  1.00 |    0.04 |         - |          NA |
|                       |          |       |            |           |           |       |         |           |             |
| **Control**               | **1**        | **3**     | **1,368.4 ns** |  **40.79 ns** |  **31.85 ns** |  **1.00** |    **0.03** |         **-** |          **NA** |
| ControlAgain          | 1        | 3     | 1,398.5 ns |  89.58 ns |  64.77 ns |  1.02 |    0.05 |         - |          NA |
| PlainTask             | 1        | 3     | 1,656.8 ns |  99.25 ns |  77.48 ns |  1.21 |    0.06 |     152 B |          NA |
| AsyncPromise          | 1        | 3     | 1,190.9 ns | 181.79 ns | 141.93 ns |  0.87 |    0.10 |         - |          NA |
| PromiseFlowingContext | 1        | 3     | 1,745.4 ns | 241.62 ns | 188.64 ns |  1.28 |    0.14 |         - |          NA |
| PromiseAsValueTask    | 1        | 3     | 1,619.4 ns | 139.67 ns | 109.05 ns |  1.18 |    0.08 |         - |          NA |
|                       |          |       |            |           |           |       |         |           |             |
| **Control**               | **16**       | **1**     |   **382.9 ns** | **148.27 ns** | **115.76 ns** |  **1.18** |    **0.73** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | 1     |   494.8 ns |  35.19 ns |  27.48 ns |  1.52 |    0.81 |     133 B |        1.00 |
| PlainTask             | 16       | 1     |   381.4 ns |  25.37 ns |  16.78 ns |  1.17 |    0.62 |     152 B |        1.14 |
| AsyncPromise          | 16       | 1     |   337.9 ns |  37.58 ns |  29.34 ns |  1.04 |    0.56 |         - |        0.00 |
| PromiseFlowingContext | 16       | 1     |   355.2 ns |  29.72 ns |  23.21 ns |  1.09 |    0.58 |         - |        0.00 |
| PromiseAsValueTask    | 16       | 1     |   442.1 ns |  31.02 ns |  24.22 ns |  1.36 |    0.73 |         - |        0.00 |
|                       |          |       |            |           |           |       |         |           |             |
| **PromiseAsValueTask**    | **16**       | **2**     |   **453.2 ns** |  **30.03 ns** |  **23.45 ns** |  **1.02** |    **0.06** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | 2     |   389.9 ns |  39.70 ns |  31.00 ns |  0.88 |    0.07 |         - |        0.00 |
| AsyncPromise          | 16       | 2     |   355.9 ns |  26.82 ns |  20.94 ns |  0.80 |    0.05 |         - |        0.00 |
| PlainTask             | 16       | 2     |   389.8 ns |  26.99 ns |  19.52 ns |  0.88 |    0.05 |     152 B |        1.14 |
| ControlAgain          | 16       | 2     |   464.3 ns |  28.36 ns |  22.14 ns |  1.04 |    0.06 |     133 B |        1.00 |
| Control               | 16       | 2     |   445.0 ns |  19.14 ns |  14.94 ns |  1.00 |    0.05 |     133 B |        1.00 |
|                       |          |       |            |           |           |       |         |           |             |
| **Control**               | **16**       | **3**     |   **442.7 ns** |  **29.06 ns** |  **21.01 ns** |  **1.00** |    **0.06** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | 3     |   294.4 ns | 178.94 ns | 139.70 ns |  0.67 |    0.31 |     133 B |        1.00 |
| PlainTask             | 16       | 3     |   390.5 ns |  37.49 ns |  29.27 ns |  0.88 |    0.08 |     152 B |        1.14 |
| AsyncPromise          | 16       | 3     |   367.7 ns |  20.68 ns |  16.15 ns |  0.83 |    0.05 |         - |        0.00 |
| PromiseFlowingContext | 16       | 3     |   435.4 ns |  24.46 ns |  19.10 ns |  0.99 |    0.06 |         - |        0.00 |
| PromiseAsValueTask    | 16       | 3     |   611.0 ns |  38.09 ns |  29.74 ns |  1.38 |    0.09 |         - |        0.00 |
