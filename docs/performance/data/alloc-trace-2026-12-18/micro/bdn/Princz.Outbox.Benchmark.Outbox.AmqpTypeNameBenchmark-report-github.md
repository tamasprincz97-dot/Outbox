```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method           | TypeId | Mean      | Error     | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|----------------- |------- |----------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **StringPerMessage** | **1**      | **0.4403 ns** | **1.4168 ns** | **0.0777 ns** |  **1.02** |    **0.24** |      **-** |         **-** |          **NA** |
| CachedPerTypeId  | 1      | 1.1662 ns | 0.1757 ns | 0.0096 ns |  2.71 |    0.46 |      - |         - |          NA |
|                  |        |           |           |           |       |         |        |           |             |
| **StringPerMessage** | **9102**   | **3.9559 ns** | **6.8402 ns** | **0.3749 ns** |  **1.01** |    **0.12** | **0.0019** |      **32 B** |        **1.00** |
| CachedPerTypeId  | 9102   | 1.1590 ns | 0.1667 ns | 0.0091 ns |  0.29 |    0.02 |      - |         - |        0.00 |
