```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Round | Mean      | Error     | StdDev    | Gen0   | Allocated |
|------------------ |--------- |------ |----------:|----------:|----------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **1**     | **289.09 ns** | **10.170 ns** | **29.987 ns** |      **-** |         **-** |
| SharedPoolGeneric | 1        | 1     | 282.77 ns |  5.596 ns | 12.744 ns |      - |         - |
| **ControlGeneric**    | **16**       | **1**     |  **89.90 ns** |  **0.346 ns** |  **0.307 ns** | **0.0083** |     **140 B** |
| SharedPoolGeneric | 16       | 1     |  96.92 ns |  0.274 ns |  0.256 ns |      - |         - |
