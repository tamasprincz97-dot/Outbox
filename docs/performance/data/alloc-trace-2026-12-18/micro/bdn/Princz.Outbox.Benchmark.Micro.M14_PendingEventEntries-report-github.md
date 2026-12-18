```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method       | Round | Mean      | Error      | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------- |------ |----------:|-----------:|---------:|------:|--------:|-------:|----------:|------------:|
| Control      | 1     | 108.73 ns | 110.904 ns | 6.079 ns |  1.00 |    0.07 | 0.0535 |     896 B |        1.00 |
| ValueEntries | 1     |  45.82 ns |   8.582 ns | 0.470 ns |  0.42 |    0.02 |      - |         - |        0.00 |
