```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method    | Count | Round | Mean      | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|---------- |------ |------ |----------:|----------:|----------:|------:|--------:|----------:|------------:|
| **Control**   | **1**     | **1**     |  **8.407 ns** |  **1.386 ns** | **0.0760 ns** |  **1.00** |    **0.01** |         **-** |          **NA** |
| ClearUsed | 1     | 1     |  4.887 ns |  2.598 ns | 0.1424 ns |  0.58 |    0.02 |         - |          NA |
|           |       |       |           |           |           |       |         |           |             |
| **Control**   | **100**   | **1**     | **75.669 ns** | **12.802 ns** | **0.7017 ns** |  **1.00** |    **0.01** |         **-** |          **NA** |
| ClearUsed | 100   | 1     | 68.480 ns | 10.328 ns | 0.5661 ns |  0.91 |    0.01 |         - |          NA |
