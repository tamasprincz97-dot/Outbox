```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method              | Round | Mean     | Error    | StdDev  | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|-------------------- |------ |---------:|---------:|--------:|------:|--------:|-------:|----------:|------------:|
| Control             | 1     | 222.0 ns | 99.07 ns | 5.43 ns |  1.00 |    0.03 | 0.0486 |     816 B |        1.00 |
| ValuesWithWriteBack | 1     | 366.1 ns | 82.50 ns | 4.52 ns |  1.65 |    0.04 | 0.0482 |     808 B |        0.99 |
