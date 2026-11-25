```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method                | LockPending | Round | Mean     | Error    | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|---------------------- |------------ |------ |---------:|---------:|---------:|------:|--------:|-------:|----------:|------------:|
| **Control**               | **False**       | **1**     | **251.1 ns** | **18.82 ns** | **12.45 ns** |  **1.00** |    **0.07** |      **-** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 1     | 311.6 ns | 30.65 ns | 22.16 ns |  1.24 |    0.10 |      - |     280 B |        1.00 |
| PromiseLayers         | False       | 1     | 242.6 ns | 29.90 ns | 23.35 ns |  0.97 |    0.10 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 1     | 267.3 ns | 59.87 ns | 46.74 ns |  1.07 |    0.19 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 1     | 291.9 ns | 49.02 ns | 38.27 ns |  1.16 |    0.16 | 0.0009 |     210 B |        0.75 |
|                       |             |       |          |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **False**       | **2**     | **271.5 ns** | **27.67 ns** | **21.61 ns** |  **0.98** |    **0.13** | **0.0012** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 2     | 216.0 ns | 10.79 ns |  7.80 ns |  0.78 |    0.09 |      - |         - |        0.00 |
| PromiseLayers         | False       | 2     | 227.4 ns | 39.38 ns | 30.74 ns |  0.82 |    0.14 |      - |         - |        0.00 |
| ControlAgain          | False       | 2     | 347.0 ns | 20.98 ns | 16.38 ns |  1.25 |    0.14 |      - |     280 B |        1.00 |
| Control               | False       | 2     | 279.9 ns | 42.20 ns | 32.94 ns |  1.01 |    0.16 | 0.0019 |     280 B |        1.00 |
|                       |             |       |          |          |          |       |         |        |           |             |
| **Control**               | **False**       | **3**     | **283.5 ns** | **43.91 ns** | **34.29 ns** |  **1.01** |    **0.16** | **0.0010** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 3     | 280.3 ns | 30.20 ns | 21.84 ns |  1.00 |    0.14 | 0.0013 |     280 B |        1.00 |
| PromiseLayers         | False       | 3     | 205.6 ns | 35.04 ns | 27.36 ns |  0.73 |    0.13 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 3     | 202.7 ns | 21.73 ns | 15.71 ns |  0.72 |    0.10 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 3     | 266.4 ns | 11.97 ns |  9.34 ns |  0.95 |    0.11 | 0.0011 |     210 B |        0.75 |
|                       |             |       |          |          |          |       |         |        |           |             |
| **Control**               | **True**        | **1**     | **337.9 ns** | **64.20 ns** | **50.13 ns** |  **1.02** |    **0.20** | **0.0016** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 1     | 329.9 ns | 69.14 ns | 53.98 ns |  1.00 |    0.21 | 0.0014 |     280 B |        1.00 |
| PromiseLayers         | True        | 1     | 248.6 ns | 54.67 ns | 42.68 ns |  0.75 |    0.16 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 1     | 349.7 ns | 42.14 ns | 32.90 ns |  1.05 |    0.17 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 1     | 320.7 ns | 30.86 ns | 22.31 ns |  0.97 |    0.15 | 0.0009 |     210 B |        0.75 |
|                       |             |       |          |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **True**        | **2**     | **296.7 ns** | **69.17 ns** | **54.01 ns** |  **0.92** |    **0.20** | **0.0010** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 2     | 496.0 ns | 31.61 ns | 24.68 ns |  1.55 |    0.21 |      - |         - |        0.00 |
| PromiseLayers         | True        | 2     | 232.8 ns | 14.50 ns | 10.48 ns |  0.73 |    0.10 |      - |         - |        0.00 |
| ControlAgain          | True        | 2     | 415.8 ns | 30.45 ns | 22.02 ns |  1.30 |    0.18 | 0.0016 |     280 B |        1.00 |
| Control               | True        | 2     | 326.3 ns | 55.66 ns | 43.46 ns |  1.02 |    0.18 | 0.0011 |     280 B |        1.00 |
|                       |             |       |          |          |          |       |         |        |           |             |
| **Control**               | **True**        | **3**     | **403.3 ns** |  **7.70 ns** |  **6.01 ns** |  **1.00** |    **0.02** | **0.0012** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 3     | 302.7 ns | 65.75 ns | 51.33 ns |  0.75 |    0.12 |      - |     280 B |        1.00 |
| PromiseLayers         | True        | 3     | 276.6 ns | 46.94 ns | 36.65 ns |  0.69 |    0.09 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 3     | 329.8 ns | 35.18 ns | 27.46 ns |  0.82 |    0.07 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 3     | 324.8 ns | 36.83 ns | 26.63 ns |  0.81 |    0.06 | 0.0015 |     210 B |        0.75 |
