```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Round | Mean      | Error    | StdDev    | Gen0   | Allocated |
|------------------ |--------- |------ |----------:|---------:|----------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **1**     | **300.42 ns** | **7.272 ns** | **21.443 ns** |      **-** |         **-** |
| SharedPoolGeneric | 1        | 1     | 354.00 ns | 6.835 ns |  6.712 ns |      - |         - |
| **ControlGeneric**    | **16**       | **1**     |  **89.66 ns** | **0.336 ns** |  **0.298 ns** | **0.0083** |     **140 B** |
| SharedPoolGeneric | 16       | 1     |  98.39 ns | 0.392 ns |  0.348 ns |      - |         - |
