```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host]   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  ShortRun : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Job=ShortRun  IterationCount=3  LaunchCount=1  
WarmupCount=3  

```
| Method        | Types | Round | Mean     | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|-------------- |------ |------ |---------:|----------:|----------:|------:|--------:|----------:|------------:|
| **Control**       | **1**     | **1**     | **3.451 ns** | **0.7696 ns** | **0.0422 ns** |  **1.00** |    **0.01** |         **-** |          **NA** |
| ControlAgain  | 1     | 1     | 3.348 ns | 1.5753 ns | 0.0863 ns |  0.97 |    0.02 |         - |          NA |
| Snapshot      | 1     | 1     | 1.411 ns | 1.3156 ns | 0.0721 ns |  0.41 |    0.02 |         - |          NA |
| GenericStatic | 1     | 1     | 1.205 ns | 0.5908 ns | 0.0324 ns |  0.35 |    0.01 |         - |          NA |
|               |       |       |          |           |           |       |         |           |             |
| **Control**       | **4**     | **1**     | **3.125 ns** | **0.6761 ns** | **0.0371 ns** |  **1.00** |    **0.01** |         **-** |          **NA** |
| ControlAgain  | 4     | 1     | 3.153 ns | 2.2079 ns | 0.1210 ns |  1.01 |    0.04 |         - |          NA |
| Snapshot      | 4     | 1     | 1.683 ns | 0.9243 ns | 0.0507 ns |  0.54 |    0.02 |         - |          NA |
| GenericStatic | 4     | 1     | 1.133 ns | 0.1251 ns | 0.0069 ns |  0.36 |    0.00 |         - |          NA |
|               |       |       |          |           |           |       |         |           |             |
| **Control**       | **8**     | **1**     | **2.993 ns** | **0.6541 ns** | **0.0359 ns** |  **1.00** |    **0.01** |         **-** |          **NA** |
| ControlAgain  | 8     | 1     | 2.951 ns | 0.2513 ns | 0.0138 ns |  0.99 |    0.01 |         - |          NA |
| Snapshot      | 8     | 1     | 2.181 ns | 0.2065 ns | 0.0113 ns |  0.73 |    0.01 |         - |          NA |
| GenericStatic | 8     | 1     | 1.114 ns | 0.2385 ns | 0.0131 ns |  0.37 |    0.01 |         - |          NA |
|               |       |       |          |           |           |       |         |           |             |
| **Control**       | **16**    | **1**     | **3.038 ns** | **0.2358 ns** | **0.0129 ns** |  **1.00** |    **0.01** |         **-** |          **NA** |
| ControlAgain  | 16    | 1     | 3.029 ns | 0.8970 ns | 0.0492 ns |  1.00 |    0.01 |         - |          NA |
| Snapshot      | 16    | 1     | 3.798 ns | 1.0844 ns | 0.0594 ns |  1.25 |    0.02 |         - |          NA |
| GenericStatic | 16    | 1     | 1.103 ns | 0.3615 ns | 0.0198 ns |  0.36 |    0.01 |         - |          NA |
