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
| Control         | 1     | 73.92 ns | 137.11 ns | 7.515 ns |  1.01 |    0.12 | 0.0196 |     328 B |        1.00 |
| WolverineNative | 1     | 95.47 ns |  21.23 ns | 1.164 ns |  1.30 |    0.11 | 0.0196 |     328 B |        1.00 |
