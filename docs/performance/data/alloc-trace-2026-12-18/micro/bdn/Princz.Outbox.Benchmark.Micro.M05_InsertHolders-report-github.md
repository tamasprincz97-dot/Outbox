```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method        | Round | Mean     | Error    | StdDev  | Ratio | Allocated | Alloc Ratio |
|-------------- |------ |---------:|---------:|--------:|------:|----------:|------------:|
| Control       | 1     | 708.9 ns | 85.02 ns | 4.66 ns |  1.00 |         - |          NA |
| InlineHolders | 1     | 583.3 ns | 52.59 ns | 2.88 ns |  0.82 |         - |          NA |
