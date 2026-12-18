```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method   | Round | Mean       | Error      | StdDev   | Ratio | Allocated | Alloc Ratio |
|--------- |------ |-----------:|-----------:|---------:|------:|----------:|------------:|
| Control  | 1     | 7,323.1 ns | 1,287.6 ns | 70.58 ns |  1.00 |         - |          NA |
| IdPerRow | 1     |   943.6 ns |   405.6 ns | 22.23 ns |  0.13 |         - |          NA |
| BulkIds  | 1     |   991.4 ns |   709.4 ns | 38.88 ns |  0.14 |         - |          NA |
