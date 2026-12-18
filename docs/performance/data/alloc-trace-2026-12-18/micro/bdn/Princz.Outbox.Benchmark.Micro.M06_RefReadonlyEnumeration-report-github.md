```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method       | Round | Mean     | Error     | StdDev   | Ratio | RatioSD | Allocated | Alloc Ratio |
|------------- |------ |---------:|----------:|---------:|------:|--------:|----------:|------------:|
| Control      | 1     | 463.1 ns |   5.88 ns |  0.32 ns |  1.00 |    0.00 |         - |          NA |
| ControlAgain | 1     | 488.5 ns | 117.91 ns |  6.46 ns |  1.05 |    0.01 |         - |          NA |
| RefReadonly  | 1     | 483.2 ns | 542.46 ns | 29.73 ns |  1.04 |    0.06 |         - |          NA |
