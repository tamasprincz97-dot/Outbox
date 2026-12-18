```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method   | Round | Mean     | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|--------- |------ |---------:|----------:|----------:|------:|--------:|----------:|------------:|
| Control  | 1     | 7.608 μs | 9.3948 μs | 0.5150 μs |  1.00 |    0.08 |         - |          NA |
| Selector | 1     | 7.565 μs | 0.6814 μs | 0.0374 μs |  1.00 |    0.06 |         - |          NA |
