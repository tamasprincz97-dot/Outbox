```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method  | Round | Mean       | Error      | StdDev   | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------- |------ |-----------:|-----------:|---------:|------:|--------:|----------:|------------:|
| Control | 1     |   421.7 ns |   239.9 ns | 13.15 ns |  1.00 |    0.04 |         - |          NA |
| Forced  | 1     |   408.9 ns |   163.4 ns |  8.96 ns |  0.97 |    0.03 |         - |          NA |
| Blocked | 1     | 5,442.5 ns | 1,405.5 ns | 77.04 ns | 12.92 |    0.38 |         - |          NA |
