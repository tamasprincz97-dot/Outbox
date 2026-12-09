```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Pending | Round | Mean     | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|------------------ |--------- |-------- |------ |---------:|---------:|---------:|-------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **False**   | **1**     | **19.72 ns** | **0.022 ns** | **0.021 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | False   | 1     | 19.13 ns | 0.016 ns | 0.015 ns |      - |      - |         - |
| **ControlGeneric**    | **1**        | **True**    | **1**     | **50.74 ns** | **0.159 ns** | **0.149 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | True    | 1     | 66.40 ns | 0.153 ns | 0.143 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **False**   | **1**     | **14.75 ns** | **0.042 ns** | **0.035 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 16       | False   | 1     | 14.80 ns | 0.041 ns | 0.039 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **True**    | **1**     | **61.78 ns** | **0.153 ns** | **0.128 ns** | **0.0083** |      **-** |     **140 B** |
| SharedPoolGeneric | 16       | True    | 1     | 63.94 ns | 0.282 ns | 0.264 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **False**   | **1**     | **15.07 ns** | **0.029 ns** | **0.027 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 64       | False   | 1     | 14.93 ns | 0.022 ns | 0.018 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **True**    | **1**     | **61.77 ns** | **0.240 ns** | **0.187 ns** | **0.0092** | **0.0002** |     **155 B** |
| SharedPoolGeneric | 64       | True    | 1     | 62.70 ns | 0.209 ns | 0.196 ns |      - |      - |         - |
