```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method           | Round | Mean     | Error    | StdDev  | Ratio | Allocated | Alloc Ratio |
|----------------- |------ |---------:|---------:|--------:|------:|----------:|------------:|
| Control          | 1     | 389.0 ns | 23.01 ns | 1.26 ns |  1.00 |         - |          NA |
| SpanIndexOf      | 1     | 319.6 ns | 33.31 ns | 1.83 ns |  0.82 |         - |          NA |
| CopyThenIndexOf  | 1     | 347.3 ns | 39.42 ns | 2.16 ns |  0.89 |         - |          NA |
| Vector128Compare | 1     | 352.8 ns | 76.50 ns | 4.19 ns |  0.91 |         - |          NA |
