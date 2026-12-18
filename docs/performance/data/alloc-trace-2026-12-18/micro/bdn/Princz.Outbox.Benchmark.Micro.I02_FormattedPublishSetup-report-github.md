```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method          | Round | Mean     | Error     | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|---------------- |------ |---------:|----------:|---------:|------:|--------:|-------:|----------:|------------:|
| Control         | 1     | 28.69 μs | 17.558 μs | 0.962 μs |  1.00 |    0.04 | 5.8594 |     96 KB |        1.00 |
| WolverineNative | 1     | 31.88 μs |  3.016 μs | 0.165 μs |  1.11 |    0.03 | 5.8594 |     96 KB |        1.00 |
