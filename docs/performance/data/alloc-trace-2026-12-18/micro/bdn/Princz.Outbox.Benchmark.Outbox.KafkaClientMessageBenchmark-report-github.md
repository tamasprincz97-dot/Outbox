```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method        | PayloadBytes | Traced | Mean      | Error     | StdDev   | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------------- |------------- |------- |----------:|----------:|---------:|------:|--------:|----------:|------------:|
| **ConfluentFill** | **512**          | **False**  |  **10.43 ns** |  **0.197 ns** | **0.011 ns** |  **1.00** |    **0.00** |         **-** |          **NA** |
| DekafFill     | 512          | False  |  17.19 ns |  0.990 ns | 0.054 ns |  1.65 |    0.00 |         - |          NA |
|               |              |        |           |           |          |       |         |           |             |
| **ConfluentFill** | **512**          | **True**   |  **16.13 ns** |  **5.686 ns** | **0.312 ns** |  **1.00** |    **0.02** |         **-** |          **NA** |
| DekafFill     | 512          | True   |  25.97 ns |  3.628 ns | 0.199 ns |  1.61 |    0.03 |         - |          NA |
|               |              |        |           |           |          |       |         |           |             |
| **ConfluentFill** | **8192**         | **False**  |  **42.75 ns** |  **3.643 ns** | **0.200 ns** |  **1.00** |    **0.01** |         **-** |          **NA** |
| DekafFill     | 8192         | False  |  18.27 ns |  1.352 ns | 0.074 ns |  0.43 |    0.00 |         - |          NA |
|               |              |        |           |           |          |       |         |           |             |
| **ConfluentFill** | **8192**         | **True**   |  **48.48 ns** |  **0.885 ns** | **0.049 ns** |  **1.00** |    **0.00** |         **-** |          **NA** |
| DekafFill     | 8192         | True   |  26.97 ns |  3.802 ns | 0.208 ns |  0.56 |    0.00 |         - |          NA |
|               |              |        |           |           |          |       |         |           |             |
| **ConfluentFill** | **65536**        | **False**  | **538.41 ns** |  **2.480 ns** | **0.136 ns** |  **1.00** |    **0.00** |         **-** |          **NA** |
| DekafFill     | 65536        | False  |  18.01 ns |  0.727 ns | 0.040 ns |  0.03 |    0.00 |         - |          NA |
|               |              |        |           |           |          |       |         |           |             |
| **ConfluentFill** | **65536**        | **True**   | **548.46 ns** | **11.294 ns** | **0.619 ns** |  **1.00** |    **0.00** |         **-** |          **NA** |
| DekafFill     | 65536        | True   |  25.69 ns |  5.013 ns | 0.275 ns |  0.05 |    0.00 |         - |          NA |
