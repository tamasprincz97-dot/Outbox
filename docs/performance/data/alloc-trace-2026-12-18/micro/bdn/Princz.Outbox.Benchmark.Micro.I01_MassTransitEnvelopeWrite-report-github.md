```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method   | Bytes | Round | Mean      | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|--------- |------ |------ |----------:|----------:|----------:|------:|--------:|----------:|------------:|
| **Control**  | **256**   | **1**     |  **9.600 μs** |  **5.477 μs** | **0.3002 μs** |  **1.00** |    **0.04** |         **-** |          **NA** |
| Envelope | 256   | 1     | 28.136 μs |  3.406 μs | 0.1867 μs |  2.93 |    0.08 |         - |          NA |
|          |       |       |           |           |           |       |         |           |             |
| **Control**  | **4096**  | **1**     | **31.639 μs** | **13.463 μs** | **0.7380 μs** |  **1.00** |    **0.03** |         **-** |          **NA** |
| Envelope | 4096  | 1     | 57.182 μs |  4.335 μs | 0.2376 μs |  1.81 |    0.04 |         - |          NA |
