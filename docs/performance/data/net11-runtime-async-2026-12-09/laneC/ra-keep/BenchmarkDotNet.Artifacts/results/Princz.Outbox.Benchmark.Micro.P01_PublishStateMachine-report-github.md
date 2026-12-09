```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Pending | Round | Mean     | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|------------------ |--------- |-------- |------ |---------:|---------:|---------:|-------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **False**   | **1**     | **15.39 ns** | **0.029 ns** | **0.026 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | False   | 1     | 15.39 ns | 0.026 ns | 0.024 ns |      - |      - |         - |
| **ControlGeneric**    | **1**        | **True**    | **1**     | **54.13 ns** | **0.091 ns** | **0.085 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | True    | 1     | 66.01 ns | 0.123 ns | 0.115 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **False**   | **1**     | **15.63 ns** | **0.026 ns** | **0.024 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 16       | False   | 1     | 15.47 ns | 0.025 ns | 0.022 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **True**    | **1**     | **61.53 ns** | **0.212 ns** | **0.165 ns** | **0.0083** |      **-** |     **140 B** |
| SharedPoolGeneric | 16       | True    | 1     | 67.62 ns | 0.144 ns | 0.128 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **False**   | **1**     | **15.74 ns** | **0.024 ns** | **0.022 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 64       | False   | 1     | 15.52 ns | 0.041 ns | 0.038 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **True**    | **1**     | **63.38 ns** | **0.271 ns** | **0.241 ns** | **0.0092** | **0.0002** |     **155 B** |
| SharedPoolGeneric | 64       | True    | 1     | 66.94 ns | 0.113 ns | 0.095 ns |      - |      - |         - |
