```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Dry    : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=Dry  IterationCount=1  LaunchCount=1  
RunStrategy=ColdStart  UnrollFactor=1  WarmupCount=1  

```
| Method    | Tasks | Hold  | Round | Mean      | Error | Ratio | Allocated | Alloc Ratio |
|---------- |------ |------ |------ |----------:|------:|------:|----------:|------------:|
| **Control**   | **1**     | **Sync**  | **1**     |  **3.319 ms** |    **NA** |  **1.00** |      **64 B** |        **1.00** |
| Semaphore | 1     | Sync  | 1     |  1.429 ms |    NA |  0.43 |      64 B |        1.00 |
| Own       | 1     | Sync  | 1     |  2.154 ms |    NA |  0.65 |      64 B |        1.00 |
|           |       |       |       |           |       |       |           |             |
| **Control**   | **1**     | **Yield** | **1**     | **10.352 ms** |    **NA** |  **1.00** |     **232 B** |        **1.00** |
| Semaphore | 1     | Yield | 1     |  8.112 ms |    NA |  0.78 |     224 B |        0.97 |
| Own       | 1     | Yield | 1     |  5.228 ms |    NA |  0.51 |     264 B |        1.14 |
|           |       |       |       |           |       |       |           |             |
| **Control**   | **1**     | **Try**   | **1**     |  **2.910 ms** |    **NA** |  **1.00** |      **64 B** |        **1.00** |
| Semaphore | 1     | Try   | 1     |  1.565 ms |    NA |  0.54 |     400 B |        6.25 |
| Own       | 1     | Try   | 1     |  1.323 ms |    NA |  0.45 |      64 B |        1.00 |
|           |       |       |       |           |       |       |           |             |
| **Control**   | **4**     | **Sync**  | **1**     |  **3.569 ms** |    **NA** |  **1.00** |     **136 B** |        **1.00** |
| Semaphore | 4     | Sync  | 1     |  1.617 ms |    NA |  0.45 |     136 B |        1.00 |
| Own       | 4     | Sync  | 1     |  2.005 ms |    NA |  0.56 |     136 B |        1.00 |
|           |       |       |       |           |       |       |           |             |
| **Control**   | **4**     | **Yield** | **1**     | **15.146 ms** |    **NA** |  **1.00** |     **680 B** |        **1.00** |
| Semaphore | 4     | Yield | 1     | 11.933 ms |    NA |  0.79 |  388520 B |      571.35 |
| Own       | 4     | Yield | 1     |  6.601 ms |    NA |  0.44 |     744 B |        1.09 |
|           |       |       |       |           |       |       |           |             |
| **Control**   | **4**     | **Try**   | **1**     |  **2.821 ms** |    **NA** |  **1.00** |     **136 B** |        **1.00** |
| Semaphore | 4     | Try   | 1     |  1.599 ms |    NA |  0.57 |     136 B |        1.00 |
| Own       | 4     | Try   | 1     |  1.846 ms |    NA |  0.65 |     136 B |        1.00 |
|           |       |       |       |           |       |       |           |             |
| **Control**   | **8**     | **Sync**  | **1**     |  **3.430 ms** |    **NA** |  **1.00** |     **136 B** |        **1.00** |
| Semaphore | 8     | Sync  | 1     |  1.618 ms |    NA |  0.47 |     136 B |        1.00 |
| Own       | 8     | Sync  | 1     |  1.942 ms |    NA |  0.57 |     136 B |        1.00 |
|           |       |       |       |           |       |       |           |             |
| **Control**   | **8**     | **Yield** | **1**     | **21.460 ms** |    **NA** |  **1.00** |    **5040 B** |        **1.00** |
| Semaphore | 8     | Yield | 1     |  9.706 ms |    NA |  0.45 |  386944 B |       76.77 |
| Own       | 8     | Yield | 1     |  7.099 ms |    NA |  0.33 |    3456 B |        0.69 |
|           |       |       |       |           |       |       |           |             |
| **Control**   | **8**     | **Try**   | **1**     |  **2.557 ms** |    **NA** |  **1.00** |     **136 B** |        **1.00** |
| Semaphore | 8     | Try   | 1     |  2.230 ms |    NA |  0.87 |     136 B |        1.00 |
| Own       | 8     | Try   | 1     |  1.621 ms |    NA |  0.63 |     136 B |        1.00 |
