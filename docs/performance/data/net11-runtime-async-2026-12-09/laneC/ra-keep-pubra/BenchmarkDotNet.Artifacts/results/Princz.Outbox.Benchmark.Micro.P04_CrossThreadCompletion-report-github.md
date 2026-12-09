```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Round | Mean      | Error    | StdDev   | Gen0   | Allocated |
|------------------ |--------- |------ |----------:|---------:|---------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **1**     | **302.86 ns** | **5.865 ns** | **5.760 ns** |      **-** |         **-** |
| SharedPoolGeneric | 1        | 1     | 291.83 ns | 3.214 ns | 2.509 ns |      - |         - |
| **ControlGeneric**    | **16**       | **1**     |  **87.35 ns** | **0.374 ns** | **0.350 ns** | **0.0083** |     **140 B** |
| SharedPoolGeneric | 16       | 1     |  96.94 ns | 0.444 ns | 0.394 ns |      - |         - |
