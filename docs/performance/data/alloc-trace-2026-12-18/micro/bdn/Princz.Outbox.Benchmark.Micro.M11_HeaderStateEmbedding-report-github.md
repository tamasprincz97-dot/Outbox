```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method   | Round | Mean     | Error     | StdDev   | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|--------- |------ |---------:|----------:|---------:|------:|--------:|-------:|-------:|----------:|------------:|
| Control  | 1     | 442.2 ns |  49.34 ns |  2.70 ns |  1.00 |    0.01 | 0.2446 | 0.0038 |      4 KB |        1.00 |
| Embedded | 1     | 277.4 ns | 272.40 ns | 14.93 ns |  0.63 |    0.03 | 0.1526 | 0.0014 |    2.5 KB |        0.62 |
