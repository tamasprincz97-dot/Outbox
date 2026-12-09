```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Round | Mean      | Error    | StdDev    | Median    | Gen0   | Allocated |
|------------------ |--------- |------ |----------:|---------:|----------:|----------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **1**     | **271.41 ns** | **9.105 ns** | **26.847 ns** | **261.29 ns** |      **-** |         **-** |
| SharedPoolGeneric | 1        | 1     | 336.57 ns | 7.955 ns | 23.456 ns | 338.20 ns |      - |         - |
| **ControlGeneric**    | **16**       | **1**     |  **90.28 ns** | **0.456 ns** |  **0.427 ns** |  **90.15 ns** | **0.0083** |     **140 B** |
| SharedPoolGeneric | 16       | 1     |  94.90 ns | 0.200 ns |  0.187 ns |  94.93 ns |      - |         - |
