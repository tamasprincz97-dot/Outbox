```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-HSDUAE : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  Affinity=000000010100000000000000  IterationCount=16  
IterationTime=200ms  LaunchCount=1  WarmupCount=8  

```
| Method                 | Round | Mean      | Error    | StdDev   | Ratio | RatioSD | Gen0   | TotalCycles/Op | BranchMispredictions/Op | InstructionRetired/Op | Gen1   | Allocated | Alloc Ratio |
|----------------------- |------ |----------:|---------:|---------:|------:|--------:|-------:|---------------:|------------------------:|----------------------:|-------:|----------:|------------:|
| **Control**                | **1**     |  **56.01 ns** | **0.284 ns** | **0.266 ns** |  **1.00** |    **0.01** |      **-** |            **225** |                       **0** |                   **821** |      **-** |         **-** |          **NA** |
| ControlAgain           | 1     |  54.95 ns | 0.238 ns | 0.234 ns |  0.98 |    0.01 |      - |            220 |                       0 |                   820 |      - |         - |          NA |
| CancelationSourceToBcl | 1     | 409.86 ns | 1.863 ns | 1.830 ns |  7.32 |    0.05 | 0.0041 |          1,630 |                       1 |                 4,315 | 0.0020 |      86 B |          NA |
| ProtoTokenOnly         | 1     | 222.56 ns | 0.331 ns | 0.276 ns |  3.97 |    0.02 |      - |            905 |                       1 |                 2,086 |      - |         - |          NA |
|                        |       |           |          |          |       |         |        |                |                         |                       |        |           |             |
| **ProtoTokenOnly**         | **2**     | **222.25 ns** | **0.616 ns** | **0.546 ns** |  **4.12** |    **0.01** |      **-** |            **902** |                       **1** |                 **2,086** |      **-** |         **-** |          **NA** |
| CancelationSourceToBcl | 2     | 410.96 ns | 1.920 ns | 1.885 ns |  7.61 |    0.04 | 0.0041 |          1,652 |                       1 |                 4,331 | 0.0020 |      86 B |          NA |
| ControlAgain           | 2     |  53.86 ns | 0.050 ns | 0.039 ns |  1.00 |    0.00 |      - |            217 |                       0 |                   821 |      - |         - |          NA |
| Control                | 2     |  53.97 ns | 0.086 ns | 0.076 ns |  1.00 |    0.00 |      - |            215 |                       0 |                   818 |      - |         - |          NA |
|                        |       |           |          |          |       |         |        |                |                         |                       |        |           |             |
| **Control**                | **3**     |  **55.33 ns** | **0.194 ns** | **0.172 ns** |  **1.00** |    **0.00** |      **-** |            **221** |                       **0** |                   **821** |      **-** |         **-** |          **NA** |
| ControlAgain           | 3     |  54.46 ns | 0.168 ns | 0.165 ns |  0.98 |    0.00 |      - |            217 |                       0 |                   819 |      - |         - |          NA |
| CancelationSourceToBcl | 3     | 412.80 ns | 4.553 ns | 4.471 ns |  7.46 |    0.08 | 0.0041 |          1,644 |                       2 |                 4,306 | 0.0021 |      86 B |          NA |
| ProtoTokenOnly         | 3     | 222.94 ns | 0.750 ns | 0.737 ns |  4.03 |    0.02 |      - |            906 |                       1 |                 2,089 |      - |         - |          NA |
