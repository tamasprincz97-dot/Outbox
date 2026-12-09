```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Pending | Round | Mean     | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|------------------ |--------- |-------- |------ |---------:|---------:|---------:|-------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **False**   | **1**     | **20.04 ns** | **0.039 ns** | **0.032 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | False   | 1     | 20.35 ns | 0.025 ns | 0.022 ns |      - |      - |         - |
| **ControlGeneric**    | **1**        | **True**    | **1**     | **52.40 ns** | **0.129 ns** | **0.121 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | True    | 1     | 65.93 ns | 0.103 ns | 0.086 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **False**   | **1**     | **14.85 ns** | **0.010 ns** | **0.008 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 16       | False   | 1     | 14.70 ns | 0.020 ns | 0.019 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **True**    | **1**     | **62.57 ns** | **0.188 ns** | **0.167 ns** | **0.0083** |      **-** |     **140 B** |
| SharedPoolGeneric | 16       | True    | 1     | 63.67 ns | 0.192 ns | 0.171 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **False**   | **1**     | **15.19 ns** | **0.019 ns** | **0.018 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 64       | False   | 1     | 14.97 ns | 0.029 ns | 0.027 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **True**    | **1**     | **62.14 ns** | **0.260 ns** | **0.230 ns** | **0.0092** | **0.0002** |     **155 B** |
| SharedPoolGeneric | 64       | True    | 1     | 63.14 ns | 0.133 ns | 0.125 ns |      - |      - |         - |
