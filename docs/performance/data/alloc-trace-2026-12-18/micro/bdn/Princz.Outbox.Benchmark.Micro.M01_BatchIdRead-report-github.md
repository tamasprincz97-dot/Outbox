```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method  | Round | Mean     | Error    | StdDev   | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------- |------ |---------:|---------:|---------:|------:|--------:|----------:|------------:|
| Control | 1     | 911.6 ns | 251.3 ns | 13.77 ns |  1.00 |    0.02 |         - |          NA |
| GetId   | 1     | 705.7 ns | 186.8 ns | 10.24 ns |  0.77 |    0.01 |         - |          NA |
