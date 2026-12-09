```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Pending | Round | Mean     | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|------------------ |--------- |-------- |------ |---------:|---------:|---------:|-------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **False**   | **1**     | **20.08 ns** | **0.045 ns** | **0.040 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | False   | 1     | 19.92 ns | 0.022 ns | 0.020 ns |      - |      - |         - |
| **ControlGeneric**    | **1**        | **True**    | **1**     | **56.72 ns** | **0.100 ns** | **0.093 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | True    | 1     | 66.94 ns | 0.058 ns | 0.052 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **False**   | **1**     | **16.08 ns** | **0.043 ns** | **0.040 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 16       | False   | 1     | 16.41 ns | 0.022 ns | 0.020 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **True**    | **1**     | **64.48 ns** | **0.095 ns** | **0.084 ns** | **0.0083** |      **-** |     **140 B** |
| SharedPoolGeneric | 16       | True    | 1     | 68.55 ns | 0.084 ns | 0.078 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **False**   | **1**     | **16.43 ns** | **0.025 ns** | **0.021 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 64       | False   | 1     | 16.20 ns | 0.034 ns | 0.032 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **True**    | **1**     | **67.19 ns** | **0.191 ns** | **0.169 ns** | **0.0092** | **0.0002** |     **155 B** |
| SharedPoolGeneric | 64       | True    | 1     | 67.12 ns | 0.087 ns | 0.073 ns |      - |      - |         - |
