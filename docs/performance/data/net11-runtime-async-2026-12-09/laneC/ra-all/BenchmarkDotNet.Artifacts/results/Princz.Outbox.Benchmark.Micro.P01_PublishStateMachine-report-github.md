```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Pending | Round | Mean     | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|------------------ |--------- |-------- |------ |---------:|---------:|---------:|-------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **False**   | **1**     | **15.60 ns** | **0.017 ns** | **0.015 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 1        | False   | 1     | 15.62 ns | 0.063 ns | 0.059 ns |      - |      - |         - |
| **ControlGeneric**    | **1**        | **True**    | **1**     | **74.79 ns** | **0.449 ns** | **0.398 ns** | **0.0162** |      **-** |     **272 B** |
| SharedPoolGeneric | 1        | True    | 1     | 74.34 ns | 0.251 ns | 0.209 ns | 0.0162 |      - |     272 B |
| **ControlGeneric**    | **16**       | **False**   | **1**     | **15.87 ns** | **0.029 ns** | **0.027 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 16       | False   | 1     | 15.90 ns | 0.030 ns | 0.028 ns |      - |      - |         - |
| **ControlGeneric**    | **16**       | **True**    | **1**     | **78.60 ns** | **0.327 ns** | **0.273 ns** | **0.0203** | **0.0002** |     **340 B** |
| SharedPoolGeneric | 16       | True    | 1     | 79.73 ns | 0.526 ns | 0.466 ns | 0.0203 | 0.0002 |     340 B |
| **ControlGeneric**    | **64**       | **False**   | **1**     | **16.02 ns** | **0.021 ns** | **0.019 ns** |      **-** |      **-** |         **-** |
| SharedPoolGeneric | 64       | False   | 1     | 16.02 ns | 0.127 ns | 0.119 ns |      - |      - |         - |
| **ControlGeneric**    | **64**       | **True**    | **1**     | **80.71 ns** | **0.337 ns** | **0.282 ns** | **0.0204** | **0.0011** |     **343 B** |
| SharedPoolGeneric | 64       | True    | 1     | 78.69 ns | 0.406 ns | 0.360 ns | 0.0204 | 0.0011 |     343 B |
