```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-HSDUAE : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  Affinity=000000010100000000000000  IterationCount=16  
IterationTime=200ms  LaunchCount=1  WarmupCount=8  

```
| Method                | LockPending | Round | Mean     | Error   | StdDev  | Ratio | RatioSD | Gen0   | TotalCycles/Op | InstructionRetired/Op | BranchMispredictions/Op | Allocated | Alloc Ratio |
|---------------------- |------------ |------ |---------:|--------:|--------:|------:|--------:|-------:|---------------:|----------------------:|------------------------:|----------:|------------:|
| **Control**               | **False**       | **1**     | **149.4 ns** | **4.41 ns** | **4.33 ns** |  **1.00** |    **0.04** | **0.0166** |            **592** |                 **2,168** |                       **1** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 1     | 150.9 ns | 0.99 ns | 0.97 ns |  1.01 |    0.03 | 0.0166 |            596 |                 2,233 |                       1 |     280 B |        1.00 |
| PromiseLayers         | False       | 1     | 149.6 ns | 0.27 ns | 0.22 ns |  1.00 |    0.03 |      - |            605 |                 1,709 |                       1 |         - |        0.00 |
| PromiseFlowingContext | False       | 1     | 165.7 ns | 0.15 ns | 0.14 ns |  1.11 |    0.03 |      - |            668 |                 2,045 |                       1 |         - |        0.00 |
| PromiseInnerLayer     | False       | 1     | 144.8 ns | 0.74 ns | 0.73 ns |  0.97 |    0.03 | 0.0122 |            576 |                 1,912 |                       1 |     210 B |        0.75 |
|                       |             |       |          |         |         |       |         |        |                |                       |                         |           |             |
| **PromiseInnerLayer**     | **False**       | **2**     | **149.6 ns** | **0.51 ns** | **0.48 ns** |  **1.05** |    **0.01** | **0.0119** |            **597** |                 **1,940** |                       **1** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 2     | 174.1 ns | 0.26 ns | 0.22 ns |  1.22 |    0.01 |      - |            703 |                 2,043 |                       1 |         - |        0.00 |
| PromiseLayers         | False       | 2     | 148.5 ns | 0.58 ns | 0.57 ns |  1.04 |    0.01 |      - |            599 |                 1,707 |                       1 |         - |        0.00 |
| ControlAgain          | False       | 2     | 152.1 ns | 0.92 ns | 0.91 ns |  1.06 |    0.01 | 0.0160 |            601 |                 2,231 |                       1 |     280 B |        1.00 |
| Control               | False       | 2     | 143.0 ns | 1.20 ns | 1.17 ns |  1.00 |    0.01 | 0.0163 |            565 |                 2,236 |                       1 |     280 B |        1.00 |
|                       |             |       |          |         |         |       |         |        |                |                       |                         |           |             |
| **Control**               | **False**       | **3**     | **152.2 ns** | **1.17 ns** | **1.15 ns** |  **1.00** |    **0.01** | **0.0166** |            **602** |                 **2,226** |                       **1** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 3     | 159.1 ns | 5.35 ns | 5.26 ns |  1.05 |    0.03 | 0.0163 |            632 |                 2,261 |                       1 |     280 B |        1.00 |
| PromiseLayers         | False       | 3     | 150.3 ns | 0.29 ns | 0.27 ns |  0.99 |    0.01 |      - |            626 |                 1,712 |                       1 |         - |        0.00 |
| PromiseFlowingContext | False       | 3     | 159.4 ns | 0.73 ns | 0.72 ns |  1.05 |    0.01 |      - |            640 |                 2,033 |                       1 |         - |        0.00 |
| PromiseInnerLayer     | False       | 3     | 148.5 ns | 0.59 ns | 0.58 ns |  0.98 |    0.01 | 0.0125 |            593 |                 1,924 |                       1 |     210 B |        0.75 |
|                       |             |       |          |         |         |       |         |        |                |                       |                         |           |             |
| **Control**               | **True**        | **1**     | **178.5 ns** | **0.66 ns** | **0.65 ns** |  **1.00** |    **0.01** | **0.0159** |            **705** |                 **2,629** |                       **1** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 1     | 178.3 ns | 1.42 ns | 1.39 ns |  1.00 |    0.01 | 0.0159 |            707 |                 2,632 |                       1 |     280 B |        1.00 |
| PromiseLayers         | True        | 1     | 175.5 ns | 0.22 ns | 0.21 ns |  0.98 |    0.00 |      - |            708 |                 1,946 |                       1 |         - |        0.00 |
| PromiseFlowingContext | True        | 1     | 197.2 ns | 0.84 ns | 0.83 ns |  1.11 |    0.01 |      - |            792 |                 2,414 |                       1 |         - |        0.00 |
| PromiseInnerLayer     | True        | 1     | 170.8 ns | 0.99 ns | 0.97 ns |  0.96 |    0.01 | 0.0120 |            688 |                 2,186 |                       1 |     210 B |        0.75 |
|                       |             |       |          |         |         |       |         |        |                |                       |                         |           |             |
| **PromiseInnerLayer**     | **True**        | **2**     | **184.0 ns** | **0.67 ns** | **0.66 ns** |  **0.92** |    **0.04** | **0.0118** |            **738** |                 **2,147** |                       **1** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 2     | 193.8 ns | 0.47 ns | 0.42 ns |  0.97 |    0.04 |      - |            816 |                 2,470 |                       1 |         - |        0.00 |
| PromiseLayers         | True        | 2     | 174.3 ns | 0.31 ns | 0.29 ns |  0.87 |    0.03 |      - |            704 |                 1,961 |                       1 |         - |        0.00 |
| ControlAgain          | True        | 2     | 176.1 ns | 0.82 ns | 0.77 ns |  0.88 |    0.03 | 0.0166 |            698 |                 2,632 |                       1 |     280 B |        1.00 |
| Control               | True        | 2     | 200.1 ns | 7.79 ns | 7.65 ns |  1.00 |    0.05 | 0.0163 |            795 |                 2,635 |                       2 |     280 B |        1.00 |
|                       |             |       |          |         |         |       |         |        |                |                       |                         |           |             |
| **Control**               | **True**        | **3**     | **176.1 ns** | **0.64 ns** | **0.60 ns** |  **1.00** |    **0.00** | **0.0166** |            **699** |                 **2,630** |                       **1** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 3     | 174.9 ns | 0.76 ns | 0.71 ns |  0.99 |    0.01 | 0.0163 |            694 |                 2,631 |                       1 |     280 B |        1.00 |
| PromiseLayers         | True        | 3     | 176.3 ns | 0.34 ns | 0.31 ns |  1.00 |    0.00 |      - |            735 |                 1,985 |                       1 |         - |        0.00 |
| PromiseFlowingContext | True        | 3     | 204.5 ns | 0.27 ns | 0.23 ns |  1.16 |    0.00 |      - |            830 |                 2,439 |                       1 |         - |        0.00 |
| PromiseInnerLayer     | True        | 3     | 170.6 ns | 0.97 ns | 0.95 ns |  0.97 |    0.01 | 0.0119 |            680 |                 2,233 |                       1 |     210 B |        0.75 |
