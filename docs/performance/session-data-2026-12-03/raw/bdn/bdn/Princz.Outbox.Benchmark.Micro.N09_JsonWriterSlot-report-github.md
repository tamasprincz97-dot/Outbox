```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Dry    : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=Dry  IterationCount=1  LaunchCount=1  
RunStrategy=ColdStart  UnrollFactor=1  WarmupCount=1  

```
| Method                | Round | Mean     | Error | Ratio | Allocated | Alloc Ratio |
|---------------------- |------ |---------:|------:|------:|----------:|------------:|
| Control               | 1     | 25.10 ms |    NA |  1.00 |         - |          NA |
| ThreadSlot            | 1     | 24.19 ms |    NA |  0.96 |         - |          NA |
| ControlAlternating    | 1     | 38.30 ms |    NA |  1.53 |         - |          NA |
| ThreadSlotAlternating | 1     | 24.05 ms |    NA |  0.96 |     272 B |          NA |
