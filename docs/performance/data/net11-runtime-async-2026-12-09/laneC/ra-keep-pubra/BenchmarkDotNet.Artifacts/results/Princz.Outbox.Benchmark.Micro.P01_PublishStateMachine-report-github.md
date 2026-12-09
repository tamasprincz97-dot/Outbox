```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Pending | Round | Mean     | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|------------------ |--------- |-------- |------ |---------:|---------:|---------:|-------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **False**   | **1**     | **15.31 ns** | **0.034 ns** | **0.032 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | False   | 1     | 15.32 ns | 0.039 ns | 0.037 ns |      - |      - |         - |
| **ControlGeneric**    | **1**        | **True**    | **1**     | **54.06 ns** | **0.195 ns** | **0.182 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | True    | 1     | 65.67 ns | 0.102 ns | 0.086 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **False**   | **1**     | **15.57 ns** | **0.034 ns** | **0.032 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 16       | False   | 1     | 15.38 ns | 0.033 ns | 0.031 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **True**    | **1**     | **61.79 ns** | **0.348 ns** | **0.326 ns** | **0.0083** |      **-** |     **140 B** |
| SharedPoolGeneric | 16       | True    | 1     | 67.69 ns | 0.134 ns | 0.119 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **False**   | **1**     | **15.65 ns** | **0.028 ns** | **0.024 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 64       | False   | 1     | 15.45 ns | 0.037 ns | 0.035 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **True**    | **1**     | **63.59 ns** | **0.780 ns** | **0.651 ns** | **0.0092** | **0.0002** |     **155 B** |
| SharedPoolGeneric | 64       | True    | 1     | 67.52 ns | 0.160 ns | 0.149 ns |      - |      - |         - |
