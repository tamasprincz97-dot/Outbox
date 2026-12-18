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
| Control         | 1     | 109.0 ns | 184.60 ns | 10.12 ns |  1.01 |    0.11 | 0.0550 |     920 B |        1.00 |
| WolverineNative | 1     | 121.5 ns |  32.57 ns |  1.79 ns |  1.12 |    0.09 | 0.0548 |     920 B |        1.00 |
