```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method  | Round | Mean     | Error     | StdDev    | Ratio | Allocated | Alloc Ratio |
|-------- |------ |---------:|----------:|----------:|------:|----------:|------------:|
| Control | 1     | 1.266 μs | 0.1720 μs | 0.0094 μs |  1.00 |         - |          NA |
| Packed  | 1     | 1.170 μs | 0.0871 μs | 0.0048 μs |  0.92 |         - |          NA |
