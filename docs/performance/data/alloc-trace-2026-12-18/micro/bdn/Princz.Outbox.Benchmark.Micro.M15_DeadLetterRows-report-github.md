```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method    | Round | Mean      | Error    | StdDev    | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|---------- |------ |----------:|---------:|----------:|------:|--------:|-------:|-------:|----------:|------------:|
| Control   | 1     | 12.934 μs | 4.224 μs | 0.2315 μs |  1.00 |    0.02 | 7.8430 | 2.6093 | 128.21 KB |        1.00 |
| ValueRows | 1     |  9.823 μs | 7.681 μs | 0.4210 μs |  0.76 |    0.03 | 8.3313 | 2.0752 | 136.09 KB |        1.06 |
| Presized  | 1     |  9.306 μs | 1.077 μs | 0.0590 μs |  0.72 |    0.01 | 7.7057 | 2.5482 |  126.1 KB |        0.98 |
