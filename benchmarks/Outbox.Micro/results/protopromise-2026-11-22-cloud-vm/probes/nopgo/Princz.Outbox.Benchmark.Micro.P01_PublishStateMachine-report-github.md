```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-IGYXJZ : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  EnvironmentVariables=DOTNET_TieredPGO=0  IterationCount=12  
IterationTime=250ms  LaunchCount=3  WarmupCount=6  

```
| Method  | InFlight | Pending | Round | Mean      | Error     | StdDev    | Median    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|-------- |--------- |-------- |------ |----------:|----------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **Control** | **1**        | **False**   | **1**     |  **60.47 ns** |  **5.014 ns** |  **8.377 ns** |  **61.24 ns** |  **1.02** |    **0.21** |      **-** |         **-** |          **NA** |
|         |          |         |       |           |           |           |           |       |         |        |           |             |
| **Control** | **1**        | **True**    | **1**     | **150.04 ns** | **18.819 ns** | **29.298 ns** | **169.11 ns** |  **1.04** |    **0.31** |      **-** |         **-** |          **NA** |
|         |          |         |       |           |           |           |           |       |         |        |           |             |
| **Control** | **16**       | **False**   | **1**     |  **47.45 ns** |  **4.434 ns** |  **7.409 ns** |  **46.20 ns** |  **1.02** |    **0.23** |      **-** |         **-** |          **NA** |
|         |          |         |       |           |           |           |           |       |         |        |           |             |
| **Control** | **16**       | **True**    | **1**     | **162.10 ns** | **19.175 ns** | **30.964 ns** | **149.96 ns** |  **1.03** |    **0.27** | **0.0006** |     **133 B** |        **1.00** |
|         |          |         |       |           |           |           |           |       |         |        |           |             |
| **Control** | **64**       | **False**   | **1**     |  **53.53 ns** |  **3.829 ns** |  **5.961 ns** |  **51.93 ns** |  **1.01** |    **0.16** |      **-** |         **-** |          **NA** |
|         |          |         |       |           |           |           |           |       |         |        |           |             |
| **Control** | **64**       | **True**    | **1**     | **167.47 ns** | **16.598 ns** | **27.732 ns** | **165.79 ns** |  **1.03** |    **0.24** | **0.0008** |     **147 B** |        **1.00** |
