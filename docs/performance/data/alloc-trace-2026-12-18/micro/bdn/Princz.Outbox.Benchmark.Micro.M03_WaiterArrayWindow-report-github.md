```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method        | Round | Mean     | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------------- |------ |---------:|----------:|----------:|------:|--------:|----------:|------------:|
| Control       | 1     | 1.988 μs | 0.3338 μs | 0.0183 μs |  1.00 |    0.01 |         - |          NA |
| WindowSized   | 1     | 1.902 μs | 0.7371 μs | 0.0404 μs |  0.96 |    0.02 |         - |          NA |
| WindowMasked  | 1     | 2.706 μs | 7.2497 μs | 0.3974 μs |  1.36 |    0.17 |         - |          NA |
| ClearLiveOnly | 1     | 1.995 μs | 2.0855 μs | 0.1143 μs |  1.00 |    0.05 |         - |          NA |
