```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method  | Round | Mean      | Error     | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|-------- |------ |----------:|----------:|---------:|------:|--------:|-------:|----------:|------------:|
| Control | 1     |  42.36 ns | 19.735 ns | 1.082 ns |  1.00 |    0.03 | 0.0114 |     192 B |        1.00 |
| WhenAny | 1     | 181.88 ns | 28.170 ns | 1.544 ns |  4.30 |    0.10 | 0.0238 |     400 B |        2.08 |
| NoToken | 1     |  11.49 ns |  2.407 ns | 0.132 ns |  0.27 |    0.01 | 0.0053 |      88 B |        0.46 |
