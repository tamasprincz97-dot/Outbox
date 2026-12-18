```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method       | Round | Mean     | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|------------- |------ |---------:|----------:|----------:|------:|--------:|----------:|------------:|
| Control      | 1     | 1.791 μs | 0.0378 μs | 0.0021 μs |  1.00 |    0.00 |         - |          NA |
| ControlAgain | 1     | 1.843 μs | 0.2862 μs | 0.0157 μs |  1.03 |    0.01 |         - |          NA |
| Packed       | 1     | 1.764 μs | 1.5191 μs | 0.0833 μs |  0.99 |    0.04 |         - |          NA |
