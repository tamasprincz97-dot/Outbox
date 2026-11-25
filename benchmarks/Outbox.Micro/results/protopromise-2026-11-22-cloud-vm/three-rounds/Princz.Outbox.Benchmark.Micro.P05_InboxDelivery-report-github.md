```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method                | Deliveries | Round | Mean     | Error     | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|---------------------- |----------- |------ |---------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **Control**               | **1**          | **1**     | **626.1 ns** |  **96.21 ns** |  **75.11 ns** |  **1.01** |    **0.17** |      **-** |     **144 B** |        **1.00** |
| ControlAgain          | 1          | 1     | 535.0 ns |  97.28 ns |  75.95 ns |  0.87 |    0.16 |      - |     144 B |        1.00 |
| PromiseAsValueTask    | 1          | 1     | 545.7 ns |  16.42 ns |  11.88 ns |  0.88 |    0.10 |      - |     144 B |        1.00 |
| PromiseFlowingContext | 1          | 1     | 528.1 ns | 137.80 ns | 107.58 ns |  0.85 |    0.20 |      - |     144 B |        1.00 |
|                       |            |       |          |           |           |       |         |        |           |             |
| **PromiseFlowingContext** | **1**          | **2**     | **443.4 ns** |  **82.55 ns** |  **64.45 ns** |  **0.96** |    **0.35** |      **-** |     **144 B** |        **1.00** |
| PromiseAsValueTask    | 1          | 2     | 457.3 ns | 118.02 ns |  92.14 ns |  0.99 |    0.38 |      - |     144 B |        1.00 |
| ControlAgain          | 1          | 2     | 522.8 ns |  51.70 ns |  40.36 ns |  1.13 |    0.38 |      - |     144 B |        1.00 |
| Control               | 1          | 2     | 515.2 ns | 224.90 ns | 175.59 ns |  1.12 |    0.53 |      - |     144 B |        1.00 |
|                       |            |       |          |           |           |       |         |        |           |             |
| **Control**               | **1**          | **3**     | **460.9 ns** |  **14.25 ns** |  **11.12 ns** |  **1.00** |    **0.03** |      **-** |     **144 B** |        **1.00** |
| ControlAgain          | 1          | 3     | 452.6 ns |  85.15 ns |  66.48 ns |  0.98 |    0.14 |      - |     144 B |        1.00 |
| PromiseAsValueTask    | 1          | 3     | 415.0 ns |  68.10 ns |  49.24 ns |  0.90 |    0.10 |      - |     144 B |        1.00 |
| PromiseFlowingContext | 1          | 3     | 422.6 ns | 134.05 ns | 104.66 ns |  0.92 |    0.22 |      - |     144 B |        1.00 |
|                       |            |       |          |           |           |       |         |        |           |             |
| **Control**               | **16**         | **1**     | **413.0 ns** |  **90.99 ns** |  **71.04 ns** |  **1.03** |    **0.23** | **0.0027** |     **410 B** |        **1.00** |
| ControlAgain          | 16         | 1     | 403.3 ns |  89.36 ns |  64.61 ns |  1.00 |    0.22 | 0.0027 |     410 B |        1.00 |
| PromiseAsValueTask    | 16         | 1     | 473.9 ns | 109.92 ns |  85.82 ns |  1.18 |    0.28 |      - |     144 B |        0.35 |
| PromiseFlowingContext | 16         | 1     | 503.0 ns | 104.31 ns |  81.44 ns |  1.25 |    0.28 |      - |     144 B |        0.35 |
|                       |            |       |          |           |           |       |         |        |           |             |
| **PromiseFlowingContext** | **16**         | **2**     | **585.9 ns** | **254.79 ns** | **198.93 ns** |  **1.25** |    **0.47** |      **-** |     **144 B** |        **0.35** |
| PromiseAsValueTask    | 16         | 2     | 448.2 ns | 134.30 ns | 104.85 ns |  0.96 |    0.27 |      - |     144 B |        0.35 |
| ControlAgain          | 16         | 2     | 438.4 ns | 117.79 ns |  91.97 ns |  0.94 |    0.25 | 0.0015 |     410 B |        1.00 |
| Control               | 16         | 2     | 483.1 ns | 119.61 ns |  93.38 ns |  1.03 |    0.26 | 0.0020 |     410 B |        1.00 |
|                       |            |       |          |           |           |       |         |        |           |             |
| **Control**               | **16**         | **3**     | **436.2 ns** |  **82.46 ns** |  **64.38 ns** |  **1.02** |    **0.20** | **0.0023** |     **410 B** |        **1.00** |
| ControlAgain          | 16         | 3     | 389.3 ns |  11.14 ns |   7.37 ns |  0.91 |    0.12 | 0.0018 |     410 B |        1.00 |
| PromiseAsValueTask    | 16         | 3     | 431.1 ns |  99.19 ns |  77.44 ns |  1.01 |    0.22 |      - |     144 B |        0.35 |
| PromiseFlowingContext | 16         | 3     | 496.9 ns | 114.53 ns |  89.42 ns |  1.16 |    0.25 |      - |     144 B |        0.35 |
